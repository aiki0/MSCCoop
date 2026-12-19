using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HutongGames.PlayMaker;
using MSCCoop.Sync;
using UnityEngine;

namespace MSCCoop.Dev
{
    /// <summary>
    /// Devtest: "click" every interaction FSM in the world through the same path a real click takes
    /// (FSM in its click state, input edge this frame, press event -> DoTransition hook -> replication).
    /// Each machine takes one half (by a stable hash), so both directions are exercised. Destructive
    /// interactions (death, sleep, saving, quitting, menus, entering cars) are skipped.
    /// </summary>
    sealed class InteractionSweep
    {
        sealed class Cand { public PlayMakerFSM Pm; public string From; public FsmEvent Ev; public string To; public string Path; }

        readonly CoopRuntime rt;
        readonly List<Cand> queue = new List<Cand>();
        readonly StringBuilder log = new StringBuilder();
        int next;
        static readonly HashSet<string> PartFsms = new HashSet<string> { "Removal", "Assembly", "Screw", "BoltCheck" };
        public int Candidates, Fired, Replicated, Replayed, Skipped;
        public readonly Dictionary<string, int> ByRoot = new Dictionary<string, int>();
        public bool Done { get { return next >= queue.Count; } }

        static readonly string[] BadNames =
        {
            "death", "die ", "dead", "kill", "suicide", "sleep", "quit", "save", "menu", "pause", "teleport",
            "drive", "seat", "passenger", "ragdoll", "exit game"
        };
        static readonly string[] BadActions = { "Save", "Quit", "LoadLevel", "Restart", "Application", "PlayerPrefs" };

        InteractionSweep(CoopRuntime runtime) { rt = runtime; }

        static bool IsClickName(string n)
        {
            return n.StartsWith("GetMouseButton") || n.StartsWith("GetButton") || n.StartsWith("GetKey") || n.StartsWith("CInputGet");
        }

        static uint Hash(string s)
        {
            unchecked { uint h = 2166136261u; foreach (char c in s) h = (h ^ c) * 16777619u; return h; }
        }

        /// <param name="parity">0 or 1: which half of the world this machine clicks.</param>
        public static InteractionSweep Build(CoopRuntime rt, int parity)
        {
            var sw = new InteractionSweep(rt);
            foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                if (pm == null || !pm.enabled || !pm.gameObject.activeInHierarchy) continue;
                string root = pm.transform.root.name;
                if (FsmSync.ExcludedRoots.Contains(root) || root.StartsWith("CoopPlayer")) continue;
                string path = ObjectSync.PathOf(pm.transform);
                string lower = (path + " " + pm.FsmName).ToLowerInvariant();

                bool hasClick = false, bad = false;
                foreach (var st in pm.FsmStates)
                    foreach (var n in FsmVarSync.ActionTypeNames(st))
                    {
                        if (IsClickName(n.Substring(n.LastIndexOf('.') + 1))) hasClick = true;
                        foreach (var b in BadActions) if (n.IndexOf(b, StringComparison.Ordinal) >= 0) bad = true;
                    }
                if (!hasClick) continue;
                foreach (var b in BadNames) if (lower.Contains(b)) bad = true;
                if (bad) { sw.Skipped++; continue; }
                if ((Hash(path + "|" + pm.FsmName) & 1) != parity) continue;

                var c = FindClick(pm);
                if (c == null) continue;
                c.Pm = pm; c.Path = path;
                sw.queue.Add(c);
            }
            sw.Candidates = sw.queue.Count;
            return sw;
        }

        /// <summary>Nearest state (from the current one) that waits for a press, and the press event it reacts to.</summary>
        static Cand FindClick(PlayMakerFSM pm)
        {
            var fsm = pm.Fsm;
            var st = fsm.ActiveState;
            if (st == null) return null;
            var queue = new List<FsmState> { st };
            for (int qi = 0; qi < queue.Count && qi < 16; qi++)
            {
                var s = queue[qi];
                var cand = ClickIn(fsm, s);
                if (cand != null) return cand;
                foreach (var t in s.Transitions)
                {
                    var to = t != null ? fsm.GetState(t.ToState) : null;
                    if (to != null && !queue.Contains(to)) queue.Add(to);
                }
            }
            return null;
        }

        static Cand ClickIn(Fsm fsm, FsmState s)
        {
            bool click = false;
            var events = new List<string>();
            try
            {
                foreach (var a in s.Actions)
                {
                    if (a == null || !IsClickName(a.GetType().Name)) continue;
                    click = true;
                    foreach (var f in a.GetType().GetFields())
                        if (f.FieldType == typeof(FsmEvent)) { var ev = f.GetValue(a) as FsmEvent; if (ev != null) events.Add(ev.Name); }
                }
            }
            catch (Exception) { return null; }
            if (!click) return null;
            FsmTransition pick = null;
            foreach (var t in s.Transitions)
                if (t != null && t.FsmEvent != null && events.Contains(t.EventName) && t.ToState != s.Name && fsm.GetState(t.ToState) != null &&
                    t.EventName.IndexOf("MOUSE", StringComparison.OrdinalIgnoreCase) < 0) { pick = t; break; }
            if (pick == null)
                foreach (var t in s.Transitions)
                    if (t != null && t.FsmEvent != null && t.EventName == "FINISHED" && t.ToState != s.Name && fsm.GetState(t.ToState) != null) { pick = t; break; }
            if (pick == null) return null;
            return new Cand { From = s.Name, Ev = pick.FsmEvent, To = pick.ToState };
        }

        /// <summary>Fire the next few clicks (spread over frames so the game keeps running).</summary>
        public void Update(int perFrame)
        {
            for (int k = 0; k < perFrame && next < queue.Count; k++)
            {
                var c = queue[next++];
                var pm = c.Pm;
                if (pm == null || !pm.enabled || !pm.gameObject.activeInHierarchy) continue;
                int before = rt.Fsms.Sent;
                bool replay = false;
                try
                {
                    if (pm.ActiveStateName != c.From) FsmSync.ForceState(pm.Fsm, c.From);
                    if (pm.ActiveStateName == c.From)
                    {
                        FsmSync.ForceInputEdge = true;
                        try { pm.Fsm.Event(c.Ev); }
                        finally { FsmSync.ForceInputEdge = false; }
                    }
                    // the click state is left on entry here (it waits for the mouse to point at it): send the
                    // click like the input filter would have and apply it through the receiver path
                    // part bolting / removal needs the part under the cursor and is synced by ObjectSync attach/detach, not replayed
                    if (rt.Fsms.Sent == before && !PartFsms.Contains(pm.FsmName) && !FsmSync.IsLocalDoor(pm.Fsm) && !FsmSync.NoReplicate.Contains(pm.Fsm)) { replay = true; rt.Fsms.TestFireAs(pm, c.From, c.Ev.Name, c.To); }
                }
                catch (Exception e) { log.AppendLine("  ERR " + c.Path + " <" + pm.FsmName + ">: " + e.GetType().Name + " " + e.Message); }
                Fired++;
                bool rep = rt.Fsms.Sent > before;
                if (rep && !replay) Replicated++;
                if (replay) Replayed++;
                string root = pm.transform.root.name;
                int n; ByRoot.TryGetValue(root, out n); ByRoot[root] = n + 1;
                log.AppendLine((replay ? "REPLAY " : rep ? "SENT " : "LOCAL ") + c.Path + " <" + pm.FsmName + "> " + c.From + " --" + c.Ev.Name + "--> " + c.To + " now " + pm.ActiveStateName);
            }
        }

        public string Summary()
        {
            var l = new List<KeyValuePair<string, int>>(ByRoot);
            l.Sort((a, b) => b.Value.CompareTo(a.Value));
            var parts = new List<string>();
            foreach (var kv in l) parts.Add(kv.Key + ":" + kv.Value);
            return "candidates=" + Candidates + " fired=" + Fired + " replicated=" + Replicated + " replayed=" + Replayed + " skippedDestructive=" + Skipped +
                   " byRoot " + string.Join(" ", parts.ToArray());
        }

        public void WriteLog(string file)
        {
            try { File.WriteAllText(Path.Combine(rt.SettingsDir, file), Summary() + "\n" + log); }
            catch (Exception e) { Log.Warn("sweep log: " + e.Message); }
        }
    }
}
