using System;
using System.Collections.Generic;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Host-authoritative world variables: all shared PlayMaker globals (money, day, ...) plus
    /// "mirror" FSMs that run on a clock instead of player input (time of day, weather).
    /// Only changed values are sent; a joining client gets everything.
    /// </summary>
    sealed class WorldVarSync
    {
        readonly Session s;
        float nextSend;
        readonly Dictionary<string, string> lastSent = new Dictionary<string, string>();
        public int GlobalsApplied, MirrorsApplied;

        // per-player globals: stats, hand/UI state, camera, current vehicle ...
        static readonly string[] ExcludedPrefixes = { "Player", "GUI" };
        static readonly HashSet<string> ForceShared = new HashSet<string> { "PlayerMoney" };

        sealed class Mirror
        {
            public string Object, Fsm, RefreshState, Parent; public bool SyncState, SyncRotation;
            public PlayMakerFSM Pm;
        }
        readonly List<Mirror> mirrors = new List<Mirror>
        {
            new Mirror { Object = "SUN", Fsm = "Color", RefreshState = "State 1" },
            new Mirror { Object = "Clouds", Fsm = "Weather", SyncState = true },
            // the sun pivot turns by itself from the save's time: a client that joins later would run
            // behind forever, and every clock (wall clocks, car clock, TimeRotation* globals) reads it
            new Mirror { Object = "Pivot", Parent = "SUN", Fsm = "Rotation", SyncRotation = true },
            // hour states and minutes of the clock (the per-frame minutes are too noisy for FSM var sync)
            new Mirror { Object = "SUN", Fsm = "Clock", SyncState = true },
        };
        static MethodInfo switchState = typeof(Fsm).GetMethod("SwitchState", BindingFlags.Instance | BindingFlags.NonPublic);

        public WorldVarSync(Session session) { s = session; instance = this; }

        // ------------------------------------------------------------ money
        // Money is host-authoritative, but most money changes come from interactions one player does
        // locally (envelope / gift money, bills, shop). The client sends each local change as a delta,
        // the host adds it and broadcasts the result. Changes made by REPLAYED remote interactions are
        // not local: the client absorbs them, the host undoes them (the originator's delta carries them).

        static WorldVarSync instance;
        FsmFloat money;
        float moneyKnown, holdMoneyUntil;
        bool moneyTracking;
        static int remoteDepth;
        static float remoteBefore;
        public int MoneyDeltasSent, MoneyDeltasApplied;

        FsmFloat Money()
        {
            if (money == null) money = PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerMoney");
            return money;
        }

        /// <summary>Client: send money changes made on this machine since the last check.</summary>
        public void TrackMoney()
        {
            if (!s.IsClient) return;
            var m = Money();
            if (m == null) return;
            if (!moneyTracking) { moneyTracking = true; moneyKnown = m.Value; return; }
            float d = m.Value - moneyKnown;
            if (Mathf.Abs(d) < 0.001f) return;
            moneyKnown = m.Value;
            var w = s.Begin(Msg.MoneyDelta); w.F32(d);
            s.SendToHost(w, true);
            MoneyDeltasSent++;
            holdMoneyUntil = Time.realtimeSinceStartup + 2f; // the host's next values don't include it yet
            Log.Dbg("money delta sent " + d);
        }

        public void OnMoneyDelta(Peer from, NetReader r)
        {
            float d = r.F32();
            var m = Money();
            if (m == null || float.IsNaN(d) || float.IsInfinity(d)) return;
            m.Value += d;
            MoneyDeltasApplied++;
            Log.Dbg("money delta from " + from.Name + ": " + d + " -> " + m.Value);
        }

        /// <summary>Around replaying another machine's interaction (FSM event / forced state).</summary>
        public static void BeginRemote()
        {
            if (remoteDepth++ > 0 || instance == null) return;
            var m = instance.Money();
            remoteBefore = m != null ? m.Value : 0f;
        }

        public static void EndRemote()
        {
            if (--remoteDepth > 0 || instance == null || !instance.s.Active) return;
            var m = instance.Money();
            if (m == null) return;
            float d = m.Value - remoteBefore;
            if (Mathf.Abs(d) < 0.001f) return;
            if (instance.s.IsHost) m.Value = remoteBefore;           // the client's own delta carries it
            else if (instance.moneyTracking) instance.moneyKnown += d; // the host's money already has it
        }

        void ResetMoney() { money = null; moneyTracking = false; holdMoneyUntil = 0; remoteDepth = 0; }

        public static bool IsShared(string name)
        {
            if (ForceShared.Contains(name)) return true;
            foreach (var p in ExcludedPrefixes) if (name.StartsWith(p, StringComparison.Ordinal)) return false;
            return true;
        }

        public void OnWorldLoaded()
        {
            lastSent.Clear();
            ResetMoney();
            foreach (var m in mirrors) m.Pm = null;
            foreach (var pm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
            {
                if (pm == null || pm.hideFlags != HideFlags.None) continue;
                foreach (var m in mirrors)
                    if (m.Pm == null && pm.FsmName == m.Fsm && pm.gameObject.name == m.Object &&
                        (m.Parent == null || (pm.transform.parent != null && pm.transform.parent.name == m.Parent))) m.Pm = pm;
            }
            foreach (var m in mirrors) Log.Info("Mirror " + m.Object + "/" + m.Fsm + ": " + (m.Pm != null ? "found" : "NOT FOUND"));
        }

        public int MirrorsFound { get { int n = 0; foreach (var m in mirrors) if (m.Pm != null) n++; return n; } }

        // ------------------------------------------------------------ host

        float nextFull;

        public void Update()
        {
            if (!s.IsHost) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextSend) return;
            nextSend = now + 1f;
            // Every few seconds send everything: a client-side change (local time skip while
            // sleeping, money spent by a local-only action ...) never survives against the host.
            bool full = now >= nextFull;
            if (full) nextFull = now + 2f;
            Send(null, full);
        }

        public void SendFull(Peer p) { Send(p, true); }

        void Send(Peer only, bool full)
        {
            var w = s.Begin(Msg.WorldVars);
            int countPos = w.Length;
            w.U16(0);
            int count = 0;
            var g = PlayMakerGlobals.Instance.Variables;
            foreach (var v in g.FloatVariables) if (IsShared(v.Name)) count += Put(w, full, "g", v.Name, 0, v.Value.ToString("R"), () => { w.F32(v.Value); });
            foreach (var v in g.IntVariables) if (IsShared(v.Name)) count += Put(w, full, "g", v.Name, 1, v.Value.ToString(), () => { w.U32((uint)v.Value); });
            foreach (var v in g.BoolVariables) if (IsShared(v.Name)) count += Put(w, full, "g", v.Name, 2, v.Value ? "1" : "0", () => { w.Bool(v.Value); });
            foreach (var v in g.StringVariables) if (IsShared(v.Name)) count += Put(w, full, "g", v.Name, 3, v.Value ?? "", () => { w.Str(v.Value); });

            for (int i = 0; i < mirrors.Count; i++)
            {
                var m = mirrors[i];
                if (m.Pm == null) continue;
                string scope = "m" + i;
                var vars = m.Pm.FsmVariables;
                foreach (var v in vars.FloatVariables) count += Put(w, full, scope, v.Name, 0, v.Value.ToString("R"), () => { w.F32(v.Value); });
                foreach (var v in vars.IntVariables) count += Put(w, full, scope, v.Name, 1, v.Value.ToString(), () => { w.U32((uint)v.Value); });
                foreach (var v in vars.BoolVariables) count += Put(w, full, scope, v.Name, 2, v.Value ? "1" : "0", () => { w.Bool(v.Value); });
                if (m.SyncState) count += Put(w, full, scope, "", 4, m.Pm.ActiveStateName, () => { w.Str(m.Pm.ActiveStateName); });
                if (m.SyncRotation)
                {
                    var q = m.Pm.transform.localRotation;
                    count += Put(w, full, scope, "", 5, q.ToString("F4"), () => { w.F32(q.x); w.F32(q.y); w.F32(q.z); w.F32(q.w); });
                }
            }
            if (count == 0) return;
            // patch count
            var buf = w.Buffer;
            buf[countPos] = (byte)count; buf[countPos + 1] = (byte)(count >> 8);
            if (only != null) s.Send(only, w, true); else s.Broadcast(w, true);
        }

        int Put(NetWriter w, bool full, string scope, string name, byte type, string repr, Action writeValue)
        {
            string key = scope + "/" + name;
            string prev;
            if (!full && lastSent.TryGetValue(key, out prev) && prev == repr) return 0;
            if (!full) lastSent[key] = repr; // a private full sync must not hide values from later deltas
            w.Str(scope); w.Str(name); w.U8(type);
            writeValue();
            return 1;
        }

        // ------------------------------------------------------------ client

        public void OnWorldVars(NetReader r)
        {
            int n = r.U16();
            var g = PlayMakerGlobals.Instance.Variables;
            var refresh = new HashSet<Mirror>();
            for (int i = 0; i < n; i++)
            {
                string scope = r.Str(); string name = r.Str(); byte type = r.U8();
                FsmVariables vars = null; Mirror m = null;
                if (scope == "g") vars = g;
                else
                {
                    int idx;
                    if (scope.Length > 1 && int.TryParse(scope.Substring(1), out idx) && idx < mirrors.Count)
                    {
                        m = mirrors[idx];
                        if (m.Pm != null) vars = m.Pm.FsmVariables;
                    }
                }
                switch (type)
                {
                    case 0:
                    {
                        float val = r.F32(); var v = vars != null ? vars.FindFsmFloat(name) : null;
                        if (v != null && v == Money())
                        {
                            if (moneyTracking) TrackMoney(); // a local change not sent yet must not be overwritten
                            if (Time.realtimeSinceStartup < holdMoneyUntil) break;
                            moneyKnown = val;
                        }
                        if (v != null && v.Value != val) v.Value = val;
                        break;
                    }
                    case 1: { int val = (int)r.U32(); var v = vars != null ? vars.FindFsmInt(name) : null; if (v != null && v.Value != val) { v.Value = val; Mark(m, refresh); } break; }
                    case 2: { bool val = r.Bool(); var v = vars != null ? vars.FindFsmBool(name) : null; if (v != null && v.Value != val) v.Value = val; break; }
                    case 3: { string val = r.Str(); var v = vars != null ? vars.FindFsmString(name) : null; if (v != null && v.Value != val) v.Value = val; break; }
                    case 4:
                    {
                        string state = r.Str();
                        if (m != null && m.Pm != null && m.Pm.ActiveStateName != state)
                        {
                            var st = m.Pm.Fsm.GetState(state);
                            if (st != null) { switchState.Invoke(m.Pm.Fsm, new object[] { st }); MirrorsApplied++; }
                        }
                        break;
                    }
                    case 5:
                    {
                        var q = new Quaternion(r.F32(), r.F32(), r.F32(), r.F32());
                        if (m != null && m.Pm != null) { m.Pm.transform.localRotation = q; MirrorsApplied++; }
                        break;
                    }
                    default: throw new InvalidOperationException("bad var type " + type);
                }
                if (m == null && scope == "g") GlobalsApplied++;
            }
            foreach (var m in refresh)
            {
                if (m.RefreshState == null || m.Pm == null) continue;
                var st = m.Pm.Fsm.GetState(m.RefreshState);
                if (st != null) { switchState.Invoke(m.Pm.Fsm, new object[] { st }); MirrorsApplied++; }
            }
        }

        static void Mark(Mirror m, HashSet<Mirror> refresh) { if (m != null) refresh.Add(m); }
    }
}
