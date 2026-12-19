using System;
using System.Collections.Generic;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Continuous game state that is not caused by a single input: fuel and oil levels, wear,
    /// temperatures, battery charge, food freshness, engine running, fluids, counters ...
    /// All of it lives in PlayMaker FSM variables (and stable FSM states).
    ///
    /// Authority follows ownership: FSMs on a car / item are written by that object's owner
    /// (the driver simulates the engine), installed parts follow the object they are installed on,
    /// everything else in the world is written by the host. The authority sends changed values;
    /// everyone else overwrites their local copy. A joining client gets the host's full state.
    /// </summary>
    sealed class FsmVarSync
    {
        readonly Session s;
        readonly ObjectSync objs;
        readonly FsmSync fsms;

        // per-machine or handled elsewhere (time/weather mirrors, AI traffic & NPCs)
        static readonly HashSet<string> SkipRoots = new HashSet<string>
        {
            "PLAYER", "GUI", "Systems", "MSCCoop", "HUMANS", "SUN", "Clouds"
        };

        sealed class Tracked
        {
            public PlayMakerFSM Pm;
            public FsmFloat[] F; public FsmInt[] I; public FsmBool[] B; public FsmString[] S;
            public float[] LF; public int[] LI; public bool[] LB; public string[] LS;
            public string SeenState; public float StateSince; public string SentState;
            public float NextCheck;
            public uint Key; public float KeyAt = -100;  // address hash, refreshed (anchors change)
            public float LastChange;                     // authority: last time a value changed
            public int Mismatch;                         // receiver: consecutive digest mismatches
            public bool PerMachine;                      // depends on the local player (distance, LOD, raycast ...)
            public bool NoForce;                         // states build joints: values sync, states follow by themselves
            public HashSet<string> LocalStates;          // player-relative states of a partly per-machine FSM
            public bool Unanalyzed;                      // actions not loadable yet: per machine until analysed
        }

        /// <summary>Player-relative parts of an FSM: states with distance / raycast / trigger / camera actions
        /// and the variables those actions write. The rest of the FSM (story stage, door open, counters) is shared.</summary>
        public sealed class LocalParts
        {
            public int Kind; public bool Analyzed;
            public readonly HashSet<string> States = new HashSet<string>();
            public readonly HashSet<string> Vars = new HashSet<string>();
        }
        static readonly Dictionary<int, LocalParts> partsCache = new Dictionary<int, LocalParts>();

        public static LocalParts PartsOf(PlayMakerFSM pm)
        {
            LocalParts p;
            int id = pm.GetInstanceID();
            if (partsCache.TryGetValue(id, out p) && (p.Kind != 2 || p.Analyzed)) return p;
            // an FSM that never ran has no action instances: reading them throws (slow in Mono), so wait until it ran
            if (p != null && !pm.Fsm.Initialized) return p;
            p = new LocalParts { Kind = PerMachineKind(pm) };
            if (p.Kind == 2 && pm.Fsm.Initialized)
            {
                try
                {
                    foreach (var st in pm.FsmStates)
                    {
                        if (!IsPlayerRelativeState(st)) continue;
                        p.States.Add(st.Name);
                        foreach (var a in st.Actions)
                        {
                            if (a == null || !IsPlayerRelativeAction(a.GetType().Name)) continue;
                            foreach (var f in a.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
                                AddVarNames(f.GetValue(a), p.Vars);
                        }
                    }
                    p.Analyzed = true;
                }
                catch (Exception) { p.Vars.Clear(); p.States.Clear(); } // never initialised: try again later
            }
            partsCache[id] = p;
            return p;
        }

        static void AddVarNames(object v, HashSet<string> into)
        {
            var nv = v as NamedVariable;
            if (nv != null) { if (nv.UseVariable && !string.IsNullOrEmpty(nv.Name)) into.Add(nv.Name); return; }
            var arr = v as Array;
            if (arr != null) foreach (var e in arr) { var n = e as NamedVariable; if (n != null && n.UseVariable && !string.IsNullOrEmpty(n.Name)) into.Add(n.Name); }
        }

        static T[] Without<T>(T[] all, HashSet<string> names) where T : NamedVariable
        {
            if (names.Count == 0) return all;
            var l = new List<T>();
            foreach (var x in all) if (!names.Contains(x.Name)) l.Add(x);
            return l.ToArray();
        }

        /// <summary>
        /// FSMs whose state follows the LOCAL player (draw distance / LOD, "player near", raycasts,
        /// trigger zones) must stay per machine: forcing the host's values would hide objects next to
        /// the client or switch things on far away from it.
        /// </summary>
        public static bool IsPerMachine(PlayMakerFSM pm) { return PerMachineKind(pm) != 0; }

        /// <summary>0: shared. 1: per machine by name (LOD, distance, raycast) or a local hinged door.
        /// 2: some state uses a player-relative action (distance, raycast, trigger, collision, camera).</summary>
        public static int PerMachineKind(PlayMakerFSM pm)
        {
            string fn = pm.FsmName;
            if (FsmSync.IsLocalDoor(pm.Fsm)) return 1;
            if (fn.IndexOf("LOD", StringComparison.Ordinal) >= 0 || fn.IndexOf("Distance", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fn.IndexOf("Raycast", StringComparison.OrdinalIgnoreCase) >= 0) return 1;
            foreach (var st in pm.FsmStates)
                if (IsPlayerRelativeState(st)) return 2;
            return 0;
        }

        public static bool IsPlayerRelativeState(FsmState st)
        {
            foreach (var n in ActionTypeNames(st)) if (IsPlayerRelativeAction(n)) return true;
            return false;
        }

        /// <summary>
        /// FSMs whose transitions add / remove joints (motor hoist hook, engine on the hoist ...): jumping
        /// straight into one of their states skips the transitions that built the joint, so such an FSM
        /// is never forced into a state. Its variables are still synced and it follows them by itself.
        /// </summary>
        public static bool BuildsJoints(PlayMakerFSM pm)
        {
            foreach (var st in pm.FsmStates)
                foreach (var n in ActionTypeNames(st))
                    if (n.EndsWith("AddComponent") || n.EndsWith("DestroyComponent") || n.EndsWith("SetJointConnectedBody")) return true;
            return false;
        }

        static bool IsPlayerRelativeAction(string n)
        {
            return n.IndexOf("Distance", StringComparison.Ordinal) >= 0 || n.IndexOf("Raycast", StringComparison.Ordinal) >= 0 ||
                   n.EndsWith("TriggerEvent") || n.EndsWith("CollisionEvent") || n.EndsWith("GetMainCamera");
        }

        // Action type names straight from the serialized ActionData: no action objects are created
        // (instantiating the actions of ~6,600 FSMs at once stalls the game for seconds).
        static FieldInfo actionNamesField;
        static bool actionNamesSearched;
        static readonly string[] NoNames = new string[0];

        internal static IEnumerable<string> ActionTypeNames(FsmState st)
        {
            object data = st.ActionData;
            if (data == null) return NoNames;
            if (!actionNamesSearched)
            {
                actionNamesSearched = true;
                foreach (var f in data.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    if (f.FieldType == typeof(List<string>) && f.Name.IndexOf("actionName", StringComparison.OrdinalIgnoreCase) >= 0) { actionNamesField = f; break; }
                if (actionNamesField == null) Log.Warn("PlayMaker ActionData.actionNames not found: per-machine FSM detection by name only");
            }
            var names = actionNamesField != null ? actionNamesField.GetValue(data) as List<string> : null;
            return (IEnumerable<string>)names ?? NoNames;
        }
        public int PerMachineFsms;
        float lastRekey = -100;

        // ---- desync detection: the authority streams (address hash, value hash) of its settled
        // FSMs in rotating slices; receivers compare with their own copy and request a resend of
        // FSMs that differ twice in a row. Heals anything that drifted: lost/threshold-suppressed
        // updates, local simulation running ahead, values changed by local-only game logic.
        const float DigestInterval = 0.5f;
        const int DigestSliceMin = 300;   // full rotation in <= 10 slices (~5 s)
        const float SettledFor = 3f;
        int digestCursor;
        float nextDigest;
        readonly Dictionary<uint, Tracked> byKey = new Dictionary<uint, Tracked>();
        public int DigestMismatches, ResyncRequested, ResyncServed;
        public readonly List<string> MissingSamples = new List<string>();

        readonly List<Tracked> list = new List<Tracked>();
        readonly Dictionary<int, Tracked> byPm = new Dictionary<int, Tracked>();
        int cursor;
        float nextRebuild, nextFlush;
        readonly NetWriter outBuf = new NetWriter(16 * 1024);
        int outCount;
        readonly NetWriter rec = new NetWriter(4 * 1024);

        public int VarsTracked, ValuesSent, ValuesApplied, StatesApplied, Rejected, Missing;
        public long BytesSent;

        const float MinInterval = 0.4f;   // per FSM
        const float StableFor = 0.75f;    // a state must last this long before we sync it
        const int FlushBytes = 8 * 1024;

        public FsmVarSync(Session session, ObjectSync objectSync, FsmSync fsmSync) { s = session; objs = objectSync; fsms = fsmSync; }

        public void Reset() { partsCache.Clear(); list.Clear(); byPm.Clear(); byKey.Clear(); cursor = 0; digestCursor = 0; outBuf.Reset(); outCount = 0; nextRebuild = 0; MissingSamples.Clear(); }

        // ------------------------------------------------------------ index

        bool Skip(PlayMakerFSM pm)
        {
            if (pm == null || pm.gameObject == null || pm.hideFlags != HideFlags.None) return true;
            string root = pm.transform.root.name;
            if (root == "PLAYER") return fsms.IsPerPlayer(pm.transform); // a held item is still world state
            return SkipRoots.Contains(root) || root.StartsWith("CoopPlayer");
        }

        void Rebuild()
        {
            var seen = new HashSet<int>();
            foreach (var pm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
            {
                if (Skip(pm) || pm.transform.root.gameObject.hideFlags != HideFlags.None) continue;
                int key = pm.GetInstanceID();
                seen.Add(key);
                Tracked old;
                if (byPm.TryGetValue(key, out old))
                {
                    if (!old.Unanalyzed || !PartsOf(pm).Analyzed) continue;
                    list.Remove(old); byPm.Remove(key); // its actions are loaded now: track its shared part
                }
                var v = pm.FsmVariables;
                var parts = PartsOf(pm);
                var t = new Tracked
                {
                    Pm = pm, F = v.FloatVariables, I = v.IntVariables, B = v.BoolVariables, S = SharedStrings(v.StringVariables),
                    SeenState = pm.ActiveStateName, StateSince = Time.realtimeSinceStartup, SentState = pm.ActiveStateName
                };
                t.NoForce = BuildsJoints(pm);
                t.PerMachine = parts.Kind == 1 || (parts.Kind == 2 && !parts.Analyzed);
                t.Unanalyzed = parts.Kind == 2 && !parts.Analyzed;
                if (parts.Kind == 2 && parts.Analyzed)
                {
                    t.LocalStates = parts.States;
                    t.F = Without(t.F, parts.Vars); t.I = Without(t.I, parts.Vars); t.B = Without(t.B, parts.Vars); t.S = Without(t.S, parts.Vars);
                }
                t.LF = new float[t.F.Length]; t.LI = new int[t.I.Length]; t.LB = new bool[t.B.Length];
                for (int i = 0; i < t.F.Length; i++) t.LF[i] = t.F[i].Value;
                for (int i = 0; i < t.I.Length; i++) t.LI[i] = t.I[i].Value;
                for (int i = 0; i < t.B.Length; i++) t.LB[i] = t.B[i].Value;
                t.LS = new string[t.S.Length];
                for (int i = 0; i < t.S.Length; i++) t.LS[i] = t.S[i].Value;
                list.Add(t);
                byPm[key] = t;
            }
            // forget destroyed FSMs
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i].Pm == null || !seen.Contains(list[i].Pm.GetInstanceID()))
                {
                    if (list[i].Pm != null) byPm.Remove(list[i].Pm.GetInstanceID());
                    list.RemoveAt(i);
                }
            VarsTracked = 0; PerMachineFsms = 0;
            foreach (var t in list) { if (t.PerMachine) PerMachineFsms++; else VarsTracked += t.F.Length + t.I.Length + t.B.Length + t.S.Length; }
            // addresses change (new objects, parts installed/removed): key everything again lazily
            byKey.Clear();
            foreach (var t in list) t.KeyAt = -100;
        }

        /// <summary>Who may write this FSM's state: owner of the object it sits on (or is installed on), else host.</summary>
        ulong Authority(PlayMakerFSM pm)
        {
            for (var tr = pm.transform; tr != null; tr = tr.parent)
            {
                var o = objs.Find(tr.gameObject);
                if (o != null && !o.Attached) return o.Owner;
            }
            return s.HostId.m_SteamID;
        }

        // ------------------------------------------------------------ send

        public void Update()
        {
            if (!s.Active) return;
            float now = Time.realtimeSinceStartup;
            if (now >= nextRebuild)
            {
                nextRebuild = now + 10f;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Rebuild();
                if (sw.ElapsedMilliseconds > 200) Log.Warn("FSM var rebuild took " + sw.ElapsedMilliseconds + " ms");
            }
            if (list.Count == 0) return;

            int slice = Mathf.Max(1, list.Count / 25);
            for (int k = 0; k < slice; k++)
            {
                if (cursor >= list.Count) cursor = 0;
                var t = list[cursor++];
                if (t.Pm == null || t.PerMachine || now < t.NextCheck) continue;
                TrackState(t, now);
                if (Authority(t.Pm) != s.LocalId) continue;
                try { if (Collect(t, now, false)) t.NextCheck = now + MinInterval; }
                catch (Exception e) { t.NextCheck = now + 30f; Log.Dbg("fsm var collect " + t.Pm.FsmName + ": " + e.Message); }
                if (outBuf.Length >= FlushBytes) Flush(null, null);
            }
            if (now >= nextFlush) { nextFlush = now + 0.1f; Flush(null, null); }
            if (now >= nextDigest) { nextDigest = now + DigestInterval; SendDigestSlice(now); }
        }

        uint KeyOf(Tracked t, float now)
        {
            if (now - t.KeyAt > 10f)
            {
                uint k = fsms.AddressHash(t.Pm.Fsm);
                if (k != t.Key) { if (t.Key != 0) byKey.Remove(t.Key); t.Key = k; }
                byKey[k] = t;
                t.KeyAt = now;
            }
            return t.Key;
        }

        static uint ValueHash(Tracked t)
        {
            unchecked
            {
                uint h = 2166136261u;
                foreach (var f in t.F)
                {
                    float v = f.Value;
                    int q = float.IsNaN(v) ? 0 : Mathf.Abs(v) < 1e6f ? Mathf.RoundToInt(v * 20f) : Mathf.RoundToInt(v / 1000f);
                    h = (h ^ (uint)q) * 16777619u;
                }
                foreach (var i in t.I) h = (h ^ (uint)i.Value) * 16777619u;
                foreach (var b in t.B) h = (h ^ (b.Value ? 1u : 2u)) * 16777619u;
                foreach (var x in t.S) { string v = x.Value ?? ""; if (IsMachinePath(v)) continue; foreach (char c in v) h = (h ^ c) * 16777619u; h = (h ^ 0xFFu) * 16777619u; }
                return h;
            }
        }

        void SendDigestSlice(float now)
        {
            if (list.Count == 0) return;
            var w = s.Begin(Msg.FsmDigest);
            w.U64(s.LocalId);
            int countPos = w.Length; w.U16(0);
            int n = 0, scanned = 0;
            int sliceSize = Mathf.Max(DigestSliceMin, list.Count / 10 + 1);
            while (n < sliceSize && scanned < sliceSize * 4 && scanned < list.Count && w.Length < 60 * 1024)
            {
                if (digestCursor >= list.Count) digestCursor = 0;
                var t = list[digestCursor++]; scanned++;
                if (t.Pm == null || t.PerMachine || t.F.Length + t.I.Length + t.B.Length + t.S.Length == 0) continue;
                if (now - t.LastChange < SettledFor) continue;           // still moving: deltas cover it
                if (Authority(t.Pm) != s.LocalId) continue;
                w.U32(KeyOf(t, now)); w.U32(ValueHash(t));
                n++;
            }
            if (n == 0) return;
            w.Buffer[countPos] = (byte)n; w.Buffer[countPos + 1] = (byte)(n >> 8);
            if (s.IsHost) s.Broadcast(w, true); else s.SendToHost(w, true);
        }

        void RekeyAll(float now)
        {
            lastRekey = now;
            foreach (var t in list) if (t.Pm != null) { t.KeyAt = -100; KeyOf(t, now); }
        }

        public void OnFsmDigest(Peer from, NetReader r)
        {
            ulong author = r.U64();
            int n = r.U16();
            float now = Time.realtimeSinceStartup;
            if (s.IsHost && author != from.Id.m_SteamID) return; // a client may only speak for itself
            var keys = new uint[n]; var hashes = new uint[n];
            for (int i = 0; i < n; i++) { keys[i] = r.U32(); hashes[i] = r.U32(); }
            if (s.IsHost && s.Peers.Count > 1)
            {
                // other clients follow this client's FSMs too: pass its digest on
                var fw = s.Begin(Msg.FsmDigest);
                fw.U64(author); fw.U16((ushort)n);
                for (int i = 0; i < n; i++) { fw.U32(keys[i]); fw.U32(hashes[i]); }
                s.Broadcast(fw, true, from);
            }
            if (byKey.Count < list.Count / 2) RekeyAll(now);
            int misses = 0;
            List<uint> want = null;
            for (int i = 0; i < n; i++)
            {
                uint key = keys[i], vh = hashes[i];
                Tracked t;
                if (!byKey.TryGetValue(key, out t) || t.Pm == null) { misses++; continue; }
                if (t.PerMachine || Authority(t.Pm) != author) continue; // only the authority's view counts
                if (ValueHash(t) == vh) { t.Mismatch = 0; continue; }
                DigestMismatches++;
                if (++t.Mismatch < 2) continue;
                t.Mismatch = 0;
                (want ?? (want = new List<uint>())).Add(key);
            }
            // FSMs that appeared (spawns, clones) or got a new address (parts moved between objects)
            if (misses > 0 && now - lastRekey > 5f) RekeyAll(now);
            if (want == null) return;
            ResyncRequested += want.Count;
            var w = s.Begin(Msg.FsmResyncReq);
            w.U64(author);
            w.U16((ushort)want.Count);
            foreach (var k in want) w.U32(k);
            if (s.IsHost) { Peer ap; if (s.Peers.TryGetValue(author, out ap)) s.Send(ap, w, true); }
            else s.SendToHost(w, true); // the host serves it, or forwards it to the owning client
        }

        public void OnFsmResyncReq(Peer from, NetReader r)
        {
            ulong target = r.U64();
            int n = r.U16();
            var keys = new uint[n];
            for (int i = 0; i < n; i++) keys[i] = r.U32();
            float now = Time.realtimeSinceStartup;
            if (s.IsHost && target != s.LocalId)
            {
                Peer tp;
                if (!s.Peers.TryGetValue(target, out tp)) return;
                var fw = s.Begin(Msg.FsmResyncReq);
                fw.U64(target); fw.U16((ushort)n);
                foreach (var k in keys) fw.U32(k);
                s.Send(tp, fw, true);
                return;
            }
            Flush(null, null);
            foreach (var key in keys)
            {
                Tracked t;
                if (!byKey.TryGetValue(key, out t) || t.Pm == null || t.PerMachine || Authority(t.Pm) != s.LocalId) continue;
                if (Collect(t, now, true)) ResyncServed++;
                if (outBuf.Length >= FlushBytes) Flush(s.IsHost ? from : null, null);
            }
            Flush(s.IsHost ? from : null, null); // a client's answer goes through the host relay to everyone
        }

        static void TrackState(Tracked t, float now)
        {
            string st = t.Pm.ActiveStateName;
            if (st != t.SeenState) { t.SeenState = st; t.StateSince = now; }
        }

        static bool FloatChanged(float a, float b)
        {
            float d = a - b; if (d < 0) d = -d;
            float m = b < 0 ? -b : b;
            return d > 0.0005f && d > m * 0.002f;
        }

        /// <summary>Append a record for this FSM (changed values only, or everything when full). Returns true if written.</summary>
        bool Collect(Tracked t, float now, bool full)
        {
            rec.Reset();
            int n = 0;
            for (int i = 0; i < t.F.Length; i++)
            {
                float v = t.F[i].Value;
                if (!full && !FloatChanged(v, t.LF[i])) continue;
                rec.Str(t.F[i].Name); rec.U8(0); rec.F32(v); if (!full) t.LF[i] = v; n++;
            }
            for (int i = 0; i < t.I.Length; i++)
            {
                int v = t.I[i].Value;
                if (!full && v == t.LI[i]) continue;
                rec.Str(t.I[i].Name); rec.U8(1); rec.U32((uint)v); if (!full) t.LI[i] = v; n++;
            }
            for (int i = 0; i < t.B.Length; i++)
            {
                bool v = t.B[i].Value;
                if (!full && v == t.LB[i]) continue;
                rec.Str(t.B[i].Name); rec.U8(2); rec.Bool(v); if (!full) t.LB[i] = v; n++;
            }
            for (int i = 0; i < t.S.Length; i++)
            {
                string v = t.S[i].Value ?? "";
                if (!full && v == t.LS[i]) continue;
                if (!full) t.LS[i] = v;
                if (IsMachinePath(v)) continue; // install folder / file URL: differs per machine by nature
                rec.Str(t.S[i].Name); rec.U8(3); rec.Str(v); n++;
            }
            string state = "";
            string cur = t.Pm.ActiveStateName;
            bool live = t.Pm.enabled && t.Pm.gameObject.activeInHierarchy;
            bool stable = live && now - t.StateSince >= StableFor && !string.IsNullOrEmpty(cur) && !FsmSync.IsInputState(t.Pm.Fsm.ActiveState) &&
                          (t.LocalStates == null || !t.LocalStates.Contains(cur));
            if (stable && (full || cur != t.SentState)) { state = cur; if (!full) t.SentState = cur; }
            if (n == 0 && state.Length == 0) return false;
            if (!full) t.LastChange = now;

            fsms.WriteAddress(outBuf, t.Pm.Fsm);
            outBuf.Str(state);
            outBuf.U16((ushort)n);
            outBuf.Bytes(rec.Buffer, 0, rec.Length);
            outCount++;
            ValuesSent += n;
            return true;
        }

        void Flush(Peer only, Peer except)
        {
            if (outCount == 0) return;
            var w = s.Begin(Msg.FsmVars);
            w.U16((ushort)outCount);
            w.Bytes(outBuf.Buffer, 0, outBuf.Length);
            BytesSent += w.Length;
            if (only != null) s.Send(only, w, true);
            else if (s.IsHost) s.Broadcast(w, true, except);
            else s.SendToHost(w, true);
            outBuf.Reset(); outCount = 0;
        }

        /// <summary>Host: everything we are authoritative for, to a client that just joined.</summary>
        public void SendFull(Peer p)
        {
            Flush(null, null);
            Rebuild();
            float now = Time.realtimeSinceStartup;
            int records = 0;
            foreach (var t in list)
            {
                if (t.Pm == null || t.PerMachine || Authority(t.Pm) != s.LocalId) continue;
                TrackState(t, now);
                try { if (Collect(t, now, true)) records++; }
                catch (Exception e) { Log.Dbg("full sync skip " + t.Pm.FsmName + ": " + e.Message); }
                if (outBuf.Length >= FlushBytes) Flush(p, null);
            }
            Flush(p, null);
            Log.Info("FSM state full sync to " + p.Name + ": " + records + " FSMs, " + VarsTracked + " vars tracked");
        }

        // ------------------------------------------------------------ receive

        public void OnFsmVars(Peer from, NetReader r)
        {
            int count = r.U16();
            bool relay = s.IsHost;
            if (relay) Flush(null, null); // our own pending changes must reach everyone, the sender included
            for (int k = 0; k < count; k++)
            {
                string where;
                var pm = fsms.ReadAddress(r, out where);
                if (pm == null && MissingSamples.Count < 12 && !MissingSamples.Contains(where)) MissingSamples.Add(where);
                string state = r.Str();
                int n = r.U16();
                bool accept = pm != null && !Skip(pm);
                if (pm == null) Missing++;
                else if (accept && s.IsHost && Authority(pm) != from.Id.m_SteamID) { accept = false; Rejected++; }
                // ownership just moved to us: records the previous authority sent before the hand-off are stale
                else if (accept && !s.IsHost && Authority(pm) == s.LocalId) { accept = false; Rejected++; }

                Tracked t = null;
                if (accept) byPm.TryGetValue(pm.GetInstanceID(), out t);
                if (accept && (t != null ? t.PerMachine : IsPerMachine(pm))) accept = false;
                var localParts = accept ? PartsOf(pm) : null;
                var localVars = localParts != null ? localParts.Vars : null;
                var localStates = t != null ? t.LocalStates : localParts != null ? localParts.States : null;
                var vars = accept ? pm.FsmVariables : null;
                if (accept && relay) { fsms.WriteAddress(outBuf, pm.Fsm); outBuf.Str(state); outBuf.U16((ushort)n); }

                for (int i = 0; i < n; i++)
                {
                    string name = r.Str(); byte type = r.U8();
                    switch (type)
                    {
                        case 0:
                        {
                            float v = r.F32();
                            if (!accept) break;
                            var fv = vars.FindFsmFloat(name);
                            if (fv != null && (localVars == null || !localVars.Contains(name))) { fv.Value = v; ValuesApplied++; Remember(t, name, 0, v, 0, false); }
                            if (relay) { outBuf.Str(name); outBuf.U8(0); outBuf.F32(v); }
                            break;
                        }
                        case 1:
                        {
                            int v = (int)r.U32();
                            if (!accept) break;
                            var iv = vars.FindFsmInt(name);
                            if (iv != null && (localVars == null || !localVars.Contains(name))) { iv.Value = v; ValuesApplied++; Remember(t, name, 1, 0, v, false); }
                            if (relay) { outBuf.Str(name); outBuf.U8(1); outBuf.U32((uint)v); }
                            break;
                        }
                        case 2:
                        {
                            bool v = r.Bool();
                            if (!accept) break;
                            var bv = vars.FindFsmBool(name);
                            if (bv != null && (localVars == null || !localVars.Contains(name))) { bv.Value = v; ValuesApplied++; Remember(t, name, 2, 0, 0, v); }
                            if (relay) { outBuf.Str(name); outBuf.U8(2); outBuf.Bool(v); }
                            break;
                        }
                        case 3:
                        {
                            string v = r.Str();
                            if (!accept) break;
                            var sv = vars.FindFsmString(name);
                            if (sv != null && !IsMachinePath(sv.Value) && (localVars == null || !localVars.Contains(name))) { sv.Value = v; ValuesApplied++; RememberStr(t, name, v); }
                            if (relay) { outBuf.Str(name); outBuf.U8(3); outBuf.Str(v); }
                            break;
                        }
                        default: throw new InvalidOperationException("bad fsm var type " + type);
                    }
                }
                if (accept && relay) outCount++;

                if (accept && state.Length > 0 && !(t != null ? t.NoForce : BuildsJoints(pm)) && pm.ActiveStateName != state && pm.enabled && pm.gameObject.activeInHierarchy &&
                    (localStates == null || !localStates.Contains(state)) &&
                    !FsmSync.IsInputState(pm.Fsm.ActiveState) && !FsmSync.IsInputState(pm.Fsm.GetState(state)))
                {
                    bool forced;
                    WorldVarSync.BeginRemote();
                    try { forced = FsmSync.ForceState(pm.Fsm, state); }
                    finally { WorldVarSync.EndRemote(); }
                    if (forced)
                    {
                        StatesApplied++;
                        if (t != null) { t.SeenState = state; t.SentState = state; t.StateSince = Time.realtimeSinceStartup; }
                    }
                }
            }
            if (relay) Flush(null, from);
        }

        static void RememberStr(Tracked t, string name, string v)
        {
            if (t == null) return;
            for (int k = 0; k < t.S.Length; k++) if (t.S[k].Name == name) { t.LS[k] = v; return; }
        }

        /// <summary>Absolute paths / file URLs (texture folders, image addresses) are per machine.</summary>
        public static bool IsMachinePath(string v)
        {
            return v != null && v.Length > 2 && (v.IndexOf(":\\", StringComparison.Ordinal) >= 0 || v.IndexOf(":/", StringComparison.Ordinal) >= 0 ||
                   v.StartsWith("/") || v.IndexOf("Couldn't", StringComparison.Ordinal) >= 0);
        }

        static FsmString[] SharedStrings(FsmString[] all)
        {
            var l = new List<FsmString>();
            foreach (var x in all)
            {
                string n = x.Name ?? "";
                if (n.IndexOf("Folder", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Path", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Address", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Url", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                l.Add(x);
            }
            return l.ToArray();
        }

        static void Remember(Tracked t, string name, int type, float f, int i, bool b)
        {
            if (t == null) return;
            if (type == 0) { for (int k = 0; k < t.F.Length; k++) if (t.F[k].Name == name) { t.LF[k] = f; return; } }
            else if (type == 1) { for (int k = 0; k < t.I.Length; k++) if (t.I[k].Name == name) { t.LI[k] = i; return; } }
            else { for (int k = 0; k < t.B.Length; k++) if (t.B[k].Name == name) { t.LB[k] = b; return; } }
        }
    }
}
