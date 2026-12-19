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

        public int Sent, Applied, Fallbacks, Missing, Dropped, AlreadyThere;
        /// <summary>Received events per FSM address key (same format as AddressKey).</summary>
        public readonly Dictionary<string, int> ReceivedByKey = new Dictionary<string, int>();
        public static int TransitionsSeen;
        public static bool HookInstalled;
        public static string HookError = "";

        // roots whose FSMs are per-player (camera, hands, HUD, menus) and must never be replicated
        /// <summary>FSMs whose effect another system syncs (e.g. the motor hoist pump): never replicate their transitions.</summary>
        public static readonly HashSet<Fsm> NoReplicate = new HashSet<Fsm>();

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
            try
            {
                // states of FSMs that were never active are not initialised; their Actions getter throws
                var actions = st.Actions;
                if (actions != null)
                    foreach (var a in actions)
                        if (a != null && InputActions.Contains(a.GetType().Name)) { v = true; break; }
            }
            catch (Exception) { return false; } // not initialised yet: decide again later, don't cache
            inputStateCache[st] = v;
            return v;
        }

        /// <summary>
        /// Hinged car doors (Satsuma door "Use": Open bool + joint lock). The door body is simulated per
        /// machine, so replaying the other side's open/close/lock states or forcing its "Open" value
        /// leaves the local FSM out of step with the local joint and the door stays locked for good.
        /// </summary>
        public static bool IsLocalDoor(Fsm fsm)
        {
            var v = fsm.Variables;
            if (v == null || v.FloatVariables == null) return false;
            foreach (var f in v.FloatVariables)
                if (f != null && (f.Name == "OpenLockJointTorque" || f.Name == "LockStrenght")) return true;
            return false;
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
            if (ForceInputEdge) return true;
            if (Time.frameCount != edgeFrame)
            {
                edgeFrame = Time.frameCount;
                edge = Input.anyKeyDown || Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1) ||
                       Input.GetMouseButtonUp(2) || Input.mouseScrollDelta.y != 0f;
            }
            return edge;
        }

        static readonly Dictionary<FsmState, bool> clickStateCache = new Dictionary<FsmState, bool>();

        /// <summary>A state that waits for a button / key press (not just the mouse hovering).</summary>
        public static bool IsClickState(FsmState st)
        {
            if (st == null) return false;
            bool v;
            if (clickStateCache.TryGetValue(st, out v)) return v;
            try
            {
                v = false;
                foreach (var a in st.Actions)
                {
                    if (a == null) continue;
                    string n = a.GetType().Name;
                    if (n.StartsWith("GetMouseButton") || n.StartsWith("GetButton") || n.StartsWith("GetKey") || n.StartsWith("CInputGet")) { v = true; break; }
                }
            }
            catch (Exception) { return false; }
            clickStateCache[st] = v;
            return v;
        }

        /// <summary>Devtest: pretend a key/mouse press happened this frame (drives the real send filter).</summary>
        public static bool ForceInputEdge;

        /// <summary>Was this transition caused by the local player's input?</summary>
        public static bool CausedByLocalInput(Fsm fsm, FsmTransition t)
        {
            if (t == null) return false;
            if (CausedByLocalBody(fsm, t)) return true;
            if (!InputEdgeThisFrame()) return false;
            // GetMouseButtonDown & co. often finish their state instead of sending a named event:
            // FINISHED out of a click state on a press frame is the click itself (doors, levers ...)
            if (t.EventName == "FINISHED") return IsClickState(fsm.ActiveState);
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

        /// <summary>
        /// Trigger zones entered / left by the local player's own body (walking into a building,
        /// shop counter, job area ...). Remote avatars have no colliders, so these never fire on the
        /// other machines and must be replicated. Vehicles are not included: their copies move on
        /// every machine and fire the triggers there by themselves.
        /// </summary>
        static bool CausedByLocalBody(Fsm fsm, FsmTransition t)
        {
            string ev = t.EventName;
            if (ev != "TRIGGER ENTER" && ev != "TRIGGER EXIT") return false;
            var col = fsm.TriggerCollider;
            return col != null && col.transform.root.name == "PLAYER";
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

        // scene roots by name, including inactive ones (GameObject.Find only sees active objects;
        // shop stock, item templates and pooled objects sit inactive at the root)
        static readonly Dictionary<string, Transform> roots = new Dictionary<string, Transform>();
        static float rootsBuiltAt = -10;

        static Transform FindRoot(string name)
        {
            Transform t;
            if (roots.TryGetValue(name, out t) && t != null) return t;
            var go = GameObject.Find("/" + name);
            if (go != null) return roots[name] = go.transform;
            if (Time.realtimeSinceStartup - rootsBuiltAt < 2f) return null;
            rootsBuiltAt = Time.realtimeSinceStartup;
            roots.Clear();
            foreach (var tr in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (tr == null || tr.parent != null || tr.hideFlags != HideFlags.None || tr.gameObject.hideFlags != HideFlags.None) continue;
                if (!roots.ContainsKey(tr.name)) roots[tr.name] = tr;
            }
            return roots.TryGetValue(name, out t) ? t : null;
        }

        public static Transform FindRootPath(string path)
        {
            int slash = path.IndexOf('/');
            string root = slash < 0 ? path : path.Substring(0, slash);
            var rootTr = FindRoot(root);
            if (rootTr == null) return null;
            return slash < 0 ? rootTr : FindChildPath(rootTr, path.Substring(slash + 1));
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

        /// <summary>
        /// Per-player hierarchy (camera, hands, HUD) - except synced objects the player is holding:
        /// the game parents a held item under PLAYER's hand, and opening / using it there (gift
        /// package, envelope, food ...) is a world interaction like any other.
        /// </summary>
        public bool IsPerPlayer(Transform tr)
        {
            if (!ExcludedRoots.Contains(tr.root.name)) return false;
            for (var t = tr; t != null; t = t.parent) if (objs.Find(t.gameObject) != null) return false;
            return true;
        }

        void OnLocalTransition(Fsm fsm, FsmTransition t)
        {
            if (!Ready) return;
            if (fsm.GameObject == null || IsPerPlayer(fsm.GameObject.transform)) return;
            if (IsLocalDoor(fsm) || NoReplicate.Contains(fsm)) return;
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

        // ------------------------------------------------------------ helpers for other sync systems

        public void WriteAddress(NetWriter w, Fsm fsm)
        {
            var a = AddressOf(fsm);
            w.U32(a.ObjId); w.Str(a.Path); w.Str(a.FsmName); w.U8(a.Index);
        }

        public PlayMakerFSM ReadAddress(NetReader r)
        {
            string desc;
            return ReadAddress(r, out desc);
        }

        /// <summary>Same as ReadAddress; also returns a readable form of the address (for diagnostics).</summary>
        public PlayMakerFSM ReadAddress(NetReader r, out string desc)
        {
            var a = new Address { ObjId = r.U32(), Path = r.Str(), FsmName = r.Str(), Index = r.U8() };
            desc = a.ObjId + ":" + a.Path + " <" + a.FsmName + ">#" + a.Index;
            return Resolve(a);
        }

        /// <summary>Stable 32-bit id of an FSM's network address (identical on every machine).</summary>
        public uint AddressHash(Fsm fsm)
        {
            var a = AddressOf(fsm);
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ a.ObjId) * 16777619u;
                foreach (char c in a.Path) h = (h ^ c) * 16777619u;
                h = (h ^ '|') * 16777619u;
                foreach (char c in a.FsmName) h = (h ^ c) * 16777619u;
                h = (h ^ a.Index) * 16777619u;
                return h;
            }
        }

        /// <summary>Jump to a state without replicating it (used by state sync).</summary>
        public static bool ForceState(Fsm fsm, string state)
        {
            var target = fsm.GetState(state);
            if (target == null || switchState == null) return false;
            applying++;
            try { switchState.Invoke(fsm, new object[] { target }); }
            finally { applying--; }
            return true;
        }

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

        /// <summary>Jump an FSM straight into a state locally and on every peer (receivers use the fallback path).</summary>
        public void TestSwitch(PlayMakerFSM pm, string toState)
        {
            var target = pm.Fsm.GetState(toState);
            if (target == null) throw new ArgumentException("no state " + toState + " in " + pm.FsmName);
            var a = AddressOf(pm.Fsm);
            var w = s.Begin(Msg.FsmEvent);
            w.U32(a.ObjId); w.Str(a.Path); w.Str(a.FsmName); w.U8(a.Index);
            w.Str("\u0001"); w.Str(""); w.Str(toState);
            if (s.IsHost) s.Broadcast(w, true); else s.SendToHost(w, true);
            Sent++;
            applying++;
            try { switchState.Invoke(pm.Fsm, new object[] { target }); }
            finally { applying--; }
        }

        /// <summary>
        /// Replicate "the player clicked while the FSM was in <paramref name="fromState"/>" and apply it
        /// here through the same path a receiver uses (event if we are in that state, else jump).
        /// </summary>
        public void TestFireAs(PlayMakerFSM pm, string fromState, string evName, string toState)
        {
            var a = AddressOf(pm.Fsm);
            var w = s.Begin(Msg.FsmEvent);
            w.U32(a.ObjId); w.Str(a.Path); w.Str(a.FsmName); w.U8(a.Index);
            w.Str(fromState); w.Str(evName); w.Str(toState);
            if (s.IsHost) s.Broadcast(w, true); else s.SendToHost(w, true);
            Sent++;
            Apply(pm.Fsm, fromState, evName, toState);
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

            string rk = a.ObjId + "\t" + a.Path + "\t" + a.FsmName + "\t" + a.Index;
            int rc; ReceivedByKey.TryGetValue(rk, out rc); ReceivedByKey[rk] = rc + 1;
            var pm = Resolve(a);
            if (pm == null)
            {
                Missing++;
                Log.Dbg("FSM< missing " + a.ObjId + ":" + a.Path + " <" + a.FsmName + ">");
                return;
            }
            if (IsLocalDoor(pm.Fsm)) return; // peers on an older build may still send these
            WorldVarSync.BeginRemote();
            try { Apply(pm.Fsm, fromState, evName, toState); }
            finally { WorldVarSync.EndRemote(); }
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
                // Already there (both machines saw the same cause): don't run the state twice.
                if (fsm.ActiveStateName == toState) { AlreadyThere++; return; }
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

        public void Reset() { resolveCache.Clear(); rate.Clear(); inputStateCache.Clear(); clickStateCache.Clear(); ReceivedByKey.Clear(); Ready = false; }
    }
}
