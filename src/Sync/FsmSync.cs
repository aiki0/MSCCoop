using System;
using System.Collections.Generic;
using System.Reflection;
using Harmony;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Generic game-logic sync. Almost every interaction in MSC (bolts, installing parts, doors,
    /// ignition, lights, shop, food, phone ...) is a PlayMaker state transition caused by the
    /// player's input. We hook Fsm.DoTransition, replicate transitions that the LOCAL player caused,
    /// and replay them on the other machines. Everything that follows automatically from those
    /// transitions (FINISHED chains, spawns, money) then happens on every machine by itself.
    /// </summary>
    sealed class FsmSync
    {
        static FsmSync instance;
        [ThreadStatic] static int applying;

        readonly Session s;
        readonly ObjectSync objs;

        public int Sent, Applied, Fallbacks, Missing, Dropped;
        public static int TransitionsSeen;
        public static bool HookInstalled;
        public static string HookError = "";

        // roots whose FSMs are per-player (camera, hands, HUD, menus) and must never be replicated
        public static readonly HashSet<string> ExcludedRoots = new HashSet<string> { "PLAYER", "GUI", "Systems", "MSCCoop" };

        static readonly HashSet<string> InputActions = new HashSet<string>
        {
            "GetButtonDown", "GetButtonUp", "GetButton", "GetKeyDown", "GetKeyUp", "GetKey",
            "GetMouseButtonDown", "GetMouseButtonUp", "GetMouseButton", "MousePickEvent", "MousePick",
            "AxisEvent", "AnyKey", "GetAxis", "CInputGetButton", "CInputGetKey", "CInputGetButtonStates",
            "CInputGetKeyStates", "CInputGetAxis", "CInputGetAxisRaw", "GUIButton", "GUILayoutButton"
        };

        static readonly Dictionary<FsmState, bool> inputStateCache = new Dictionary<FsmState, bool>();
        readonly Dictionary<string, PlayMakerFSM> resolveCache = new Dictionary<string, PlayMakerFSM>();
        readonly Dictionary<Fsm, float[]> rate = new Dictionary<Fsm, float[]>();
        static MethodInfo switchState;

        public FsmSync(Session session, ObjectSync objectSync)
        {
            s = session; objs = objectSync; instance = this;
        }

        // ============================================================ hook

        public static void Install()
        {
            if (HookInstalled) return;
            try
            {
                switchState = typeof(Fsm).GetMethod("SwitchState", BindingFlags.Instance | BindingFlags.NonPublic);
                var original = typeof(Fsm).GetMethod("DoTransition", BindingFlags.Instance | BindingFlags.NonPublic);
                var prefix = typeof(FsmSync).GetMethod("DoTransitionPrefix", BindingFlags.Static | BindingFlags.NonPublic);
                HarmonyInstance.Create("msccoop.fsm").Patch(original, new HarmonyMethod(prefix), null, null);
                HookInstalled = true;
                Log.Info("FSM transition hook installed");
            }
            catch (Exception e)
            {
                HookError = e.Message;
                Log.Error("FSM hook failed: " + e);
            }
        }

        static void DoTransitionPrefix(Fsm __instance, FsmTransition transition)
        {
            TransitionsSeen++;
            if (applying > 0 || instance == null) return;
            try { instance.OnLocalTransition(__instance, transition); }
            catch (Exception e) { Log.Dbg("transition hook: " + e.Message); }
        }

        public static bool IsInputState(FsmState st)
        {
            if (st == null) return false;
            bool v;
            if (inputStateCache.TryGetValue(st, out v)) return v;
            v = false;
            var actions = st.Actions;
            if (actions != null)
                foreach (var a in actions)
                    if (a != null && InputActions.Contains(a.GetType().Name)) { v = true; break; }
            inputStateCache[st] = v;
            return v;
        }

        static string RootName(Fsm fsm)
        {
            var go = fsm.GameObject;
            return go != null ? go.transform.root.name : "";
        }

        static int edgeFrame = -1;
        static bool edge;

        /// <summary>
        /// Did the player press/release a key or mouse button or scroll THIS frame? Timer-driven
        /// transitions in states that also poll input (food spoiling, NPC loops) happen without one,
        /// so they must not be replicated - every machine runs those clocks itself.
        /// </summary>
        public static bool InputEdgeThisFrame()
        {
            if (Time.frameCount != edgeFrame)
            {
                edgeFrame = Time.frameCount;
                edge = Input.anyKeyDown || Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1) ||
                       Input.GetMouseButtonUp(2) || Input.mouseScrollDelta.y != 0f;
            }
            return edge;
        }

        /// <summary>Was this transition caused by the local player's input?</summary>
        public static bool CausedByLocalInput(Fsm fsm, FsmTransition t)
        {
            if (t == null || t.EventName == "FINISHED") return false;
            if (!InputEdgeThisFrame()) return false;
            if (IsInputState(fsm.ActiveState)) return true;
            var ed = Fsm.EventData;
            if (ed != null && ed.SentByFsm != null && ed.SentByFsm != fsm)
            {
                if (IsInputState(ed.SentByState)) return true;
                var g = ed.SentByFsm.GameObject;
                if (g != null && g.transform.root.name == "PLAYER") return true;
            }
            return false;
        }

        // ============================================================ addressing

        struct Address { public uint ObjId; public string Path; public string FsmName; public byte Index; }

        Address AddressOf(Fsm fsm)
        {
            var go = fsm.GameObject;
            var a = new Address { FsmName = fsm.Name };
            // anchor on the nearest synced object: its id survives re-parenting and duplicate names
            for (var t = go.transform; t != null; t = t.parent)
            {
                var o = objs.Find(t.gameObject);
                if (o != null) { a.ObjId = o.Id; a.Path = RelPath(go.transform, t); break; }
            }
            if (a.ObjId == 0) a.Path = ObjectSync.PathOf(go.transform);
            byte idx = 0;
            foreach (var c in go.GetComponents<PlayMakerFSM>())
            {
                if (c.Fsm == fsm) break;
                if (c.FsmName == fsm.Name) idx++;
            }
            a.Index = idx;
            return a;
        }

        static string RelPath(Transform t, Transform anchor)
        {
            if (t == anchor) return "";
            var full = ObjectSync.PathOf(t);
            var anchorPath = ObjectSync.PathOf(anchor);
            return full.Length > anchorPath.Length ? full.Substring(anchorPath.Length + 1) : "";
        }

        static Transform FindChildPath(Transform start, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return start;
            var cur = start;
            foreach (var seg in rel.Split('/'))
            {
                string name = seg; int want = 0;
                int hash = seg.LastIndexOf('#');
                if (hash > 0) { name = seg.Substring(0, hash); int.TryParse(seg.Substring(hash + 1), out want); }
                Transform found = null; int seen = 0;
                for (int i = 0; i < cur.childCount; i++)
                {
                    var c = cur.GetChild(i);
                    if (c.name != name) continue;
                    if (seen++ == want) { found = c; break; }
                }
                if (found == null) return null;
                cur = found;
            }
            return cur;
        }

        static Transform FindRootPath(string path)
        {
            int slash = path.IndexOf('/');
            string root = slash < 0 ? path : path.Substring(0, slash);
            var rootGo = GameObject.Find("/" + root);
            if (rootGo == null) return null;
            return slash < 0 ? rootGo.transform : FindChildPath(rootGo.transform, path.Substring(slash + 1));
        }

        PlayMakerFSM Resolve(Address a)
        {
            string key = a.ObjId + ":" + a.Path + "|" + a.FsmName + "|" + a.Index;
            PlayMakerFSM cached;
            if (resolveCache.TryGetValue(key, out cached) && cached != null) return cached;

            Transform t = null;
            if (a.ObjId != 0)
            {
                NetObj o;
                if (objs.ById.TryGetValue(a.ObjId, out o) && o.Alive) t = FindChildPath(o.Tr, a.Path);
            }
            else t = FindRootPath(a.Path);
            if (t == null) return null;

            byte idx = 0;
            foreach (var c in t.GetComponents<PlayMakerFSM>())
            {
                if (c.FsmName != a.FsmName) continue;
                if (idx++ == a.Index) { resolveCache[key] = c; return c; }
            }
            return null;
        }

        // ============================================================ send

        bool RateOk(Fsm fsm)
        {
            float[] r;
            if (!rate.TryGetValue(fsm, out r)) rate[fsm] = r = new float[2];
            float now = Time.realtimeSinceStartup;
            if (now - r[0] > 1f) { r[0] = now; r[1] = 0; }
            return ++r[1] <= 30;
        }

        void OnLocalTransition(Fsm fsm, FsmTransition t)
        {
            if (!Ready) return;
            if (fsm.GameObject == null || ExcludedRoots.Contains(RootName(fsm))) return;
            if (!CausedByLocalInput(fsm, t)) return;
            if (fsm.GetState(t.ToState) == null) return;
            if (!RateOk(fsm)) { Dropped++; return; }

            var a = AddressOf(fsm);
            var w = s.Begin(Msg.FsmEvent);
            w.U32(a.ObjId); w.Str(a.Path); w.Str(a.FsmName); w.U8(a.Index);
            w.Str(fsm.ActiveStateName); w.Str(t.EventName); w.Str(t.ToState);
            if (s.IsHost) s.Broadcast(w, true); else s.SendToHost(w, true);
            Sent++;
            if (Sent <= 200) Log.Dbg("FSM> " + a.ObjId + ":" + a.Path + " <" + a.FsmName + "> " + fsm.ActiveStateName + " --" + t.EventName + "--> " + t.ToState);
        }

        public bool Ready;

        // ------------------------------------------------------------ test helpers

        public string AddressKey(PlayMakerFSM pm)
        {
            var a = AddressOf(pm.Fsm);
            return a.ObjId + "\t" + a.Path + "\t" + a.FsmName + "\t" + a.Index;
        }

        public PlayMakerFSM ResolveKey(string objId, string path, string fsmName, string index)
        {
            return Resolve(new Address { ObjId = uint.Parse(objId), Path = path, FsmName = fsmName, Index = byte.Parse(index) });
        }

        /// <summary>Fire a transition as if the local player caused it (replicates + runs locally).</summary>
        public void TestFire(PlayMakerFSM pm, FsmTransition t)
        {
            var a = AddressOf(pm.Fsm);
            var w = s.Begin(Msg.FsmEvent);
            w.U32(a.ObjId); w.Str(a.Path); w.Str(a.FsmName); w.U8(a.Index);
            w.Str(pm.Fsm.ActiveStateName); w.Str(t.EventName); w.Str(t.ToState);
            if (s.IsHost) s.Broadcast(w, true); else s.SendToHost(w, true);
            Sent++;
            applying++;
            try { pm.Fsm.Event(t.FsmEvent); }
            finally { applying--; }
        }

        // ============================================================ receive

        public void OnFsmEvent(Peer from, NetReader r)
        {
            var a = new Address { ObjId = r.U32(), Path = r.Str(), FsmName = r.Str(), Index = r.U8() };
            string fromState = r.Str(), evName = r.Str(), toState = r.Str();

            if (s.IsHost)
            {
                var w = s.Begin(Msg.FsmEvent);
                w.U32(a.ObjId); w.Str(a.Path); w.Str(a.FsmName); w.U8(a.Index);
                w.Str(fromState); w.Str(evName); w.Str(toState);
                s.Broadcast(w, true, from);
            }

            var pm = Resolve(a);
            if (pm == null)
            {
                Missing++;
                Log.Dbg("FSM< missing " + a.ObjId + ":" + a.Path + " <" + a.FsmName + ">");
                return;
            }
            Apply(pm.Fsm, fromState, evName, toState);
        }

        void Apply(Fsm fsm, string fromState, string evName, string toState)
        {
            applying++;
            try
            {
                if (fsm.ActiveStateName == fromState)
                {
                    FsmEvent ev = null;
                    foreach (var e in fsm.Events) if (e != null && e.Name == evName) { ev = e; break; }
                    if (ev != null) { fsm.Event(ev); Applied++; return; }
                }
                // Our copy is in another state (missed/raced event): jump to where the sender went.
                var target = fsm.GetState(toState);
                if (target != null && switchState != null)
                {
                    switchState.Invoke(fsm, new object[] { target });
                    Fallbacks++;
                    Log.Dbg("FSM< fallback " + fsm.GameObjectName + " <" + fsm.Name + "> " + fsm.ActiveStateName + " => " + toState);
                }
            }
            finally { applying--; }
        }

        public void Reset() { resolveCache.Clear(); rate.Clear(); inputStateCache.Clear(); Ready = false; }
    }
}
