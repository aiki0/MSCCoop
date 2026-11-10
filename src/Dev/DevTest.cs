using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCCoop.Sync;
using UnityEngine;

namespace MSCCoop.Dev
{
    /// <summary>
    /// Automated two-instance test over the loopback transport. Enabled by a one-shot file
    /// "devtest.txt" (content: host | client) in the mod settings folder. Each instance writes
    /// devtest_report.txt with PASS/FAIL lines and quits the game when done.
    /// </summary>
    sealed class DevTest
    {
        readonly CoopRuntime rt;
        readonly bool isHost;
        readonly StringBuilder report = new StringBuilder();
        int pass, fail;
        int step;
        float stepAt;
        float clientDeadline;
        bool finished;
        readonly List<KeyValuePair<float, Action>> scheduled = new List<KeyValuePair<float, Action>>();
        static float Now { get { return Time.realtimeSinceStartup; } }

        DevTest(CoopRuntime runtime, bool host) { rt = runtime; isHost = host; }

        public static DevTest TryCreate(CoopRuntime rt)
        {
            string file = Path.Combine(rt.SettingsDir, "devtest.txt");
            if (!File.Exists(file)) return null;
            string mode = File.ReadAllText(file).Trim().ToLowerInvariant();
            File.Delete(file); // one-shot: normal launches are never affected
            Log.Info("DEVTEST mode: " + mode);
            var t = new DevTest(rt, mode == "host");
            t.Line("DEVTEST " + mode + " " + DateTime.Now.ToString("o"));
            t.stepAt = Now + 4f;
            return t;
        }

        void Line(string s) { report.AppendLine(s); Log.Info("[devtest] " + s); }
        void Pass(string name, string detail) { pass++; Line("PASS " + name + "  " + detail); }
        void Fail(string name, string detail) { fail++; Line("FAIL " + name + "  " + detail); }
        void Check(string name, bool ok, string detail) { if (ok) Pass(name, detail); else Fail(name, detail); }
        void After(float sec, Action a) { scheduled.Add(new KeyValuePair<float, Action>(Now + sec, a)); }

        void SendDev(string cmd)
        {
            var w = rt.Net.Begin(Msg.Dev); w.Str(cmd);
            if (rt.Net.IsHost) rt.Net.Broadcast(w, true); else rt.Net.SendToHost(w, true);
        }

        // ============================================================ main loop

        public void Update()
        {
            if (finished) return;
            for (int i = scheduled.Count - 1; i >= 0; i--)
            {
                if (Now < scheduled[i].Key) continue;
                var a = scheduled[i].Value;
                scheduled.RemoveAt(i);
                try { a(); } catch (Exception e) { Fail("exception", e.ToString()); }
            }
            if (Now < stepAt) return;

            if (isHost) HostSteps(); else ClientSteps();
        }

        void HostSteps()
        {
            switch (step)
            {
                case 0:
                    rt.Net.HostLoopback();
                    Application.LoadLevel("GAME");
                    step = 1;
                    break;
                case 1:
                    if (!rt.InGame) return;
                    stepAt = Now + 5f; step = 2;
                    break;
                case 2:
                    SelfTests();
                    step = 3; clientDeadline = Now + 300f;
                    break;
                case 3:
                    foreach (var p in rt.Net.Peers.Values)
                        if (p.Ready) { Line("client ready: " + p.Name); step = 4; stepAt = Now + 10f; return; }
                    if (Now >= clientDeadline) { Fail("client-join", "no client within 300 s"); Finish(); }
                    break;
                case 4:
                    HostNetTests();
                    step = 5; stepAt = Now + 45f;
                    break;
                case 5:
                    SendDev("done");
                    Line("FSM stats: sent " + rt.Fsms.Sent + " applied " + rt.Fsms.Applied + " fallback " + rt.Fsms.Fallbacks + " missing " + rt.Fsms.Missing);
                    Line("Obj stats: corrections " + rt.Objs.Corrections + " resyncReq " + rt.Objs.ResyncRequests + " rejected " + rt.Objs.RejectedPackets);
                    // nobody touched anything except the scripted test: background clocks must not leak
                    Check("no-spurious-fsm", rt.Fsms.Sent <= 3, "sent=" + rt.Fsms.Sent);
                    Finish();
                    break;
            }
        }

        void ClientSteps()
        {
            switch (step)
            {
                case 0:
                    rt.Net.JoinLoopback();
                    step = 1; stepAt = Now + 20f;
                    break;
                case 1:
                    // host rejects until it is in game: retry
                    if (rt.Phase == ClientPhase.Playing) { step = 2; stepAt = Now + 5f; return; }
                    if (!rt.Net.Active) { Line("retry join (" + rt.Net.Status + ")"); rt.Net.JoinLoopback(); }
                    stepAt = Now + 15f;
                    if (Now > 600f) { Fail("join", "never reached Playing"); Finish(); }
                    break;
                case 2:
                    SelfTests();
                    Check("bind-unresolved", rt.Objs.Unresolved == 0, "unresolved=" + rt.Objs.Unresolved + " bound=" + rt.Objs.ById.Count);
                    step = 3; stepAt = Now + 8f;
                    break;
                case 3:
                    ClientNetTests();
                    step = 4; stepAt = Now + 150f;
                    break;
                case 4:
                    Fail("done", "host never finished");
                    Finish();
                    break;
            }
        }

        void Finish()
        {
            finished = true;
            Line("RESULT pass=" + pass + " fail=" + fail);
            try { File.WriteAllText(Path.Combine(rt.SettingsDir, "devtest_report.txt"), report.ToString()); }
            catch (Exception e) { Log.Error("report write: " + e.Message); }
            rt.StartCoroutine(QuitSoon());
        }

        System.Collections.IEnumerator QuitSoon()
        {
            yield return new WaitForSeconds(3f);
            if (rt.Net.Active) rt.Net.End("devtest done");
            Application.Quit();
        }

        // ============================================================ single-instance checks

        void SelfTests()
        {
            Check("harmony-hook", FsmSync.HookInstalled, FsmSync.HookError);
            int seen = FsmSync.TransitionsSeen;
            Check("transitions-observed", seen > 0, "count=" + seen);

            var lp = rt.Players.Local;
            Check("player", lp.Player != null, "head=" + (lp.Head != null ? lp.Head.name : "null"));
            Line("INFO held-var: " + (lp.Held != null ? lp.Held.name : "(nothing held)"));

            int items = 0, vehicles = 0;
            var vnames = new List<string>();
            foreach (var o in rt.Objs.ById.Values)
            {
                if (o.Kind == ObjKind.Vehicle) { vehicles++; vnames.Add(o.Go.name); } else items++;
            }
            Check("objects", items > 20 && vehicles > 0, "items=" + items + " vehicles=" + vehicles);
            Line("INFO vehicles: " + string.Join(", ", vnames.ToArray()));

            if (isHost)
            {
                int ok, wrong, unresolved;
                var wrongList = new List<string>();
                rt.Objs.SelfTestBinding(out ok, out wrong, out unresolved, wrongList);
                Check("binding-selftest", wrong == 0 && unresolved == 0, "ok=" + ok + " wrong=" + wrong + " unresolved=" + unresolved);
                foreach (var w in wrongList) Line("  wrong: " + w);
            }

            // FSM classification + address round trip
            int fsms = 0, interactive = 0, excluded = 0, addrOk = 0, addrFail = 0;
            var byRoot = new Dictionary<string, int>();
            var failSamples = new List<string>();
            foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                fsms++;
                bool hasInput = false;
                foreach (var st in pm.FsmStates) if (FsmSync.IsInputState(st)) { hasInput = true; break; }
                if (!hasInput) continue;
                string root = pm.transform.root.name;
                if (FsmSync.ExcludedRoots.Contains(root)) { excluded++; continue; }
                interactive++;
                int c; byRoot.TryGetValue(root, out c); byRoot[root] = c + 1;
                var parts = rt.Fsms.AddressKey(pm).Split('\t');
                var back = rt.Fsms.ResolveKey(parts[0], parts[1], parts[2], parts[3]);
                if (back == pm) addrOk++;
                else { addrFail++; if (failSamples.Count < 15) failSamples.Add(ObjectSync.PathOf(pm.transform) + " <" + pm.FsmName + ">"); }
            }
            Line("INFO fsms=" + fsms + " interactive=" + interactive + " excludedPerPlayer=" + excluded);
            var roots = new List<string>();
            foreach (var kv in byRoot) roots.Add(kv.Key + ":" + kv.Value);
            roots.Sort();
            Line("INFO interactive by root: " + string.Join(", ", roots.ToArray()));
            Check("fsm-address-roundtrip", addrFail == 0, "ok=" + addrOk + " fail=" + addrFail);
            foreach (var f in failSamples) Line("  addr-fail: " + f);

            Check("mirrors", rt.Vars.MirrorsFound == 2, "found=" + rt.Vars.MirrorsFound);
            var shared = new List<string>(); var priv = new List<string>();
            var g = PlayMakerGlobals.Instance.Variables;
            foreach (var v in g.FloatVariables) (WorldVarSync.IsShared(v.Name) ? shared : priv).Add(v.Name);
            foreach (var v in g.IntVariables) (WorldVarSync.IsShared(v.Name) ? shared : priv).Add(v.Name);
            foreach (var v in g.BoolVariables) (WorldVarSync.IsShared(v.Name) ? shared : priv).Add(v.Name);
            foreach (var v in g.StringVariables) (WorldVarSync.IsShared(v.Name) ? shared : priv).Add(v.Name);
            Line("INFO shared globals (" + shared.Count + "): " + string.Join(", ", shared.ToArray()));
            Line("INFO per-player globals (" + priv.Count + "): " + string.Join(", ", priv.ToArray()));

            // remote-follow kinematic round trip on a resting item
            var item = PickRestingItem(null);
            if (item != null)
            {
                bool before = item.Rb.isKinematic;
                item.EnterRemote(); bool during = item.Rb.isKinematic; item.LeaveRemote();
                Check("kinematic-roundtrip", during && item.Rb.isKinematic == before, item.Go.name);
            }

            DevDump.Run(rt.SettingsDir);
        }

        NetObj PickRestingItem(HashSet<uint> avoid)
        {
            var lp = rt.Players.Local.Player;
            Vector3 center = lp != null ? lp.transform.position : Vector3.zero;
            NetObj best = null; float bestD = float.MaxValue;
            foreach (var o in rt.Objs.ById.Values)
            {
                if (o.Kind != ObjKind.Item || !o.Alive || o.Locked || o.RemoteActive || o.Streaming) continue;
                if (avoid != null && avoid.Contains(o.Id)) continue;
                var rb = o.Rb;
                if (rb == null || rb.isKinematic || o.Tr.parent != null) continue;
                if (o.Owner != rt.Net.HostId.m_SteamID && rt.Net.Active) continue;
                float d = (o.Tr.position - center).sqrMagnitude;
                if (d < bestD) { bestD = d; best = o; }
            }
            return best;
        }

        // ============================================================ network checks

        static string V(Vector3 v) { return v.x.ToString("R") + "\t" + v.y.ToString("R") + "\t" + v.z.ToString("R"); }

        void HostNetTests()
        {
            // T1: host throws an item; the client must see it land at the same spot.
            var a = PickRestingItem(null);
            if (a != null)
            {
                a.Tr.position += Vector3.up * 1.5f;
                a.Rb.WakeUp();
                Line("T1 lifted " + a.Go.name + " id " + a.Id);
                After(8f, () => SendDev("expect-pos\t" + a.Id + "\t" + V(a.Tr.position) + "\tT1-host-item"));
            }
            else Fail("T1", "no resting item");

            // T5: avatar position
            After(2f, () =>
            {
                var head = rt.Players.Local.Head;
                if (head != null) SendDev("expect-avatar\t" + V(head.position));
            });

            // T6: shared money
            var money = PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerMoney");
            if (money != null)
            {
                money.Value += 1234f;
                After(4f, () => SendDev("expect-global\tPlayerMoney\t" + money.Value.ToString("R")));
            }
            else Fail("T6", "PlayerMoney global not found");

            // T4: replicate a real FSM transition (prefer a door)
            After(6f, HostFsmTest);
        }

        void HostFsmTest()
        {
            PlayMakerFSM chosen = null; FsmTransition tr = null;
            foreach (bool doorsOnly in new[] { true, false })
            {
                foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
                {
                    if (FsmSync.ExcludedRoots.Contains(pm.transform.root.name)) continue;
                    if (doorsOnly && pm.gameObject.name.IndexOf("door", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var st = pm.Fsm.ActiveState;
                    if (st == null || !FsmSync.IsInputState(st)) continue;
                    foreach (var t in st.Transitions)
                    {
                        if (t == null || t.FsmEvent == null || t.EventName == "FINISHED") continue;
                        if (pm.Fsm.GetState(t.ToState) == null) continue;
                        chosen = pm; tr = t; break;
                    }
                    if (chosen != null) break;
                }
                if (chosen != null) break;
            }
            if (chosen == null) { Fail("T4", "no interactive FSM candidate"); return; }
            string key = rt.Fsms.AddressKey(chosen);
            Line("T4 firing " + ObjectSync.PathOf(chosen.transform) + " <" + chosen.FsmName + "> " +
                 chosen.ActiveStateName + " --" + tr.EventName + "--> " + tr.ToState);
            rt.Fsms.TestFire(chosen, tr);
            After(5f, () => SendDev("expect-fsm\t" + key + "\t" + chosen.ActiveStateName));
        }

        void ClientNetTests()
        {
            var avoid = new HashSet<uint>();
            // T2: client throws an item; host must agree where it lands (ownership claim path)
            var b = PickRestingItem(avoid);
            if (b != null)
            {
                avoid.Add(b.Id);
                b.Tr.position += Vector3.up * 1.5f;
                b.Rb.WakeUp();
                Line("T2 lifted " + b.Go.name + " id " + b.Id);
                After(10f, () =>
                {
                    Check("T2-client-owns", b.Owner == rt.Net.LocalId, "owner=" + b.Owner);
                    SendDev("expect-pos\t" + b.Id + "\t" + V(b.Tr.position) + "\tT2-client-item");
                });
            }
            else Fail("T2", "no resting item");

            // T3: silent local desync (teleport without physics) must be healed by digest/resync
            var c = PickRestingItem(avoid);
            if (c != null)
            {
                Vector3 orig = c.Tr.position;
                c.Tr.position = orig + new Vector3(3f, 0.05f, 0f);
                c.Rb.velocity = Vector3.zero;
                c.Rb.Sleep();
                Line("T3 displaced " + c.Go.name + " id " + c.Id);
                After(20f, () =>
                {
                    float d = (c.Tr.position - orig).magnitude;
                    Check("T3-desync-healed", d < 0.3f, "distance from host pose " + d.ToString("F2") + " m, resyncReq=" + rt.Objs.ResyncRequests);
                });
            }
            else Fail("T3", "no second resting item");
        }

        public void OnDev(string cmd)
        {
            var p = cmd.Split('\t');
            switch (p[0])
            {
                case "done":
                    Line("FSM stats: sent " + rt.Fsms.Sent + " applied " + rt.Fsms.Applied + " fallback " + rt.Fsms.Fallbacks + " missing " + rt.Fsms.Missing);
                    Line("Obj stats: corrections " + rt.Objs.Corrections + " resyncReq " + rt.Objs.ResyncRequests + " rejected " + rt.Objs.RejectedPackets);
                    Finish();
                    break;
                case "expect-pos":
                {
                    uint id = uint.Parse(p[1]);
                    var want = new Vector3(float.Parse(p[2]), float.Parse(p[3]), float.Parse(p[4]));
                    NetObj o;
                    if (!rt.Objs.ById.TryGetValue(id, out o) || !o.Alive) { Fail(p[5], "object " + id + " not bound here"); break; }
                    float d = (o.Tr.position - want).magnitude;
                    Check(p[5], d < 0.25f, "distance " + d.ToString("F3") + " m (" + o.Go.name + ")");
                    break;
                }
                case "expect-avatar":
                {
                    var want = new Vector3(float.Parse(p[1]), float.Parse(p[2]), float.Parse(p[3]));
                    RemotePlayer rp = null;
                    foreach (var r in rt.Players.Remote.Values) rp = r;
                    if (rp == null) { Fail("T5-avatar", "no remote avatar"); break; }
                    float d = (rp.Root.transform.position - want).magnitude;
                    Check("T5-avatar", d < 1.5f, "distance " + d.ToString("F2") + " m");
                    break;
                }
                case "expect-global":
                {
                    var v = PlayMakerGlobals.Instance.Variables.FindFsmFloat(p[1]);
                    float want = float.Parse(p[2]);
                    Check("T6-global-" + p[1], v != null && Mathf.Abs(v.Value - want) < 0.01f, "here=" + (v != null ? v.Value.ToString("R") : "null") + " host=" + p[2]);
                    break;
                }
                case "expect-fsm":
                {
                    var pm = rt.Fsms.ResolveKey(p[1], p[2], p[3], p[4]);
                    if (pm == null) { Fail("T4-fsm", "FSM not found: " + p[2] + " <" + p[3] + ">"); break; }
                    Check("T4-fsm", pm.ActiveStateName == p[5], "here=" + pm.ActiveStateName + " host=" + p[5] +
                          " (applied " + rt.Fsms.Applied + ", fallback " + rt.Fsms.Fallbacks + ")");
                    break;
                }
            }
        }
    }
}
