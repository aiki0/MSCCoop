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
        readonly StringBuilder report = new StringBuilder(); // (factory appends a continued report)
        int pass, fail;
        int step;
        float stepAt;
        float clientDeadline;
        bool finished;
        readonly List<KeyValuePair<float, Action>> scheduled = new List<KeyValuePair<float, Action>>();
        static float Now { get { return Time.realtimeSinceStartup; } }

        DevTest(CoopRuntime runtime, bool host) { rt = runtime; isHost = host; }

        /// <summary>
        /// Test instances never touch the real save folder (shared with the developer's own game):
        /// ES2 and SaveSync use "&lt;game copy&gt;/devsave", reset each run from a one-time copy "devsave_seed".
        /// Called before the runtime starts. If the redirect fails the test is cancelled.
        /// </summary>
        public static void RedirectSaves(string settingsDir)
        {
            string file = Path.Combine(settingsDir, "devtest.txt");
            if (!File.Exists(file)) return;
            try
            {
                string mode = File.ReadAllText(file).Trim().ToLowerInvariant();
                string root = Path.GetDirectoryName(Application.dataPath);
                string dir = Path.Combine(root, "devsave"), seed = Path.Combine(root, "devsave_seed");
                if (!Directory.Exists(seed))
                {
                    Directory.CreateDirectory(seed);
                    foreach (var f in SaveSync.Files)
                    {
                        string src = Path.Combine(Application.persistentDataPath, f); // read only
                        if (File.Exists(src)) File.Copy(src, Path.Combine(seed, f), true);
                    }
                }
                if (mode != "client-rejoin" || !Directory.Exists(dir))
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.CreateDirectory(dir);
                    foreach (var f in Directory.GetFiles(seed)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
                }
                // ES2's cached persistent path (an ES2GlobalSettings.Awake in a scene can reset defaultPCDataPath, not this)
                const System.Reflection.BindingFlags sp = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public;
                Type.GetType("ES2FilenameData, ES2").GetField("persistentDataPath", sp).SetValue(null, dir.Replace('\\', '/'));
                SaveSync.OverrideSaveDir(dir);
                if (!SavesRedirected()) throw new Exception("ES2 still saves to " + Es2Path());
                Log.Info("devtest: saves redirected to " + dir);
            }
            catch (Exception e)
            {
                Log.Error("devtest: cannot redirect saves, test cancelled: " + e);
                try { File.Delete(file); } catch { }
            }
        }

        static string Es2Path()
        {
            return (string)Type.GetType("ES2FilenameData, ES2").GetMethod("GetPersistentPath").Invoke(null, null);
        }

        /// <summary>True while ES2 and SaveSync both write the test copy's own folder.</summary>
        static bool SavesRedirected()
        {
            string real = Path.GetFullPath(Application.persistentDataPath).TrimEnd('\\', '/');
            foreach (var d in new[] { Es2Path(), SaveSync.SaveDir })
                if (string.Equals(Path.GetFullPath(d).TrimEnd('\\', '/'), real, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        public static DevTest TryCreate(CoopRuntime rt)
        {
            string file = Path.Combine(rt.SettingsDir, "devtest.txt");
            if (!File.Exists(file)) return null;
            string mode = File.ReadAllText(file).Trim().ToLowerInvariant();
            File.Delete(file); // one-shot: normal launches are never affected
            Log.Info("DEVTEST mode: " + mode);
            var t = new DevTest(rt, mode == "host");
            if (t.isHost) try { File.Delete(rt.Saves.FilePath); } catch { } // resume tests start from an empty players.json
            if (mode == "client-rejoin")
            {
                // MSCLoader restarts the game when a session returns to the main menu: carry on here
                string part = Path.Combine(rt.SettingsDir, "devtest_part1.txt");
                if (File.Exists(part))
                {
                    foreach (var line in File.ReadAllLines(part))
                    {
                        t.report.AppendLine(line);
                        if (line.StartsWith("PASS ")) t.pass++;
                        else if (line.StartsWith("FAIL ")) t.fail++;
                    }
                    File.Delete(part);
                }
                t.step = 10;
            }
            Application.runInBackground = true; // test windows are minimized / unfocused
            BlockCursorLock();
            t.Line("DEVTEST " + mode + " " + DateTime.Now.ToString("o"));
            t.stepAt = Now + 4f;
            return t;
        }

        /// <summary>
        /// The game locks the cursor every frame; for a minimized test window Unity then warps the
        /// developer's mouse to the screen corner. Test instances must never touch the cursor.
        /// </summary>
        static void BlockCursorLock()
        {
            var h = Harmony.HarmonyInstance.Create("msccoop.devtest.cursor");
            var skip = new Harmony.HarmonyMethod(typeof(DevTest).GetMethod("SkipCall", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic));
            foreach (var target in new[] { typeof(Screen).GetProperty("lockCursor"), typeof(Cursor).GetProperty("lockState") })
            {
                try { h.Patch(target.GetSetMethod(), skip, null, null); Log.Info("devtest: blocked " + target.DeclaringType.Name + "." + target.Name); }
                catch (Exception e) { Log.Dbg("devtest: cannot block " + target.DeclaringType.Name + "." + target.Name + " (engine call): " + e.Message); }
            }
            BlockCursorActions(h);
        }

        static bool SkipCall() { return false; }

        /// <summary>PlayMaker cursor actions: skip the cursor change but finish the action so the FSM carries on.</summary>
        static bool SkipCursorAction(HutongGames.PlayMaker.FsmStateAction __instance) { __instance.Finish(); return false; }

        static void BlockCursorActions(Harmony.HarmonyInstance h)
        {
            var prefix = new Harmony.HarmonyMethod(typeof(DevTest).GetMethod("SkipCursorAction", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic));
            foreach (var typeName in new[] { "HutongGames.PlayMaker.Actions.SetCursorMode", "MSCLoader.SetMouseCursorFix" })
            {
                Type t = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) { t = a.GetType(typeName); if (t != null) break; }
                if (t == null) { Log.Warn("devtest: cursor action type not found: " + typeName); continue; }
                try { h.Patch(t.GetMethod("OnEnter"), prefix, null, null); Log.Info("devtest: blocked " + typeName + ".OnEnter"); }
                catch (Exception e) { Log.Warn("devtest: cannot block " + typeName + ": " + e.Message); }
            }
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

        Action holdPose;
        readonly List<Func<bool>> frames = new List<Func<bool>>(); // per-frame drivers, false = done
        void EveryFrame(float seconds, Action a)
        {
            float until = Now + seconds;
            frames.Add(() => { if (Now > until) return false; a(); return true; });
        }
        readonly HashSet<uint> busy = new HashSet<uint>();
        /// <summary>Re-applied every LateUpdate so the avatar's own animation can't override a test pose.</summary>
        public void LateUpdate()
        {
            if (holdPose != null) holdPose();
            if (lateOnce != null) { var a = lateOnce; lateOnce = null; try { a(); } catch (Exception e) { Fail("late-check", e.Message); } }
        }
        Action lateOnce; // runs once after the ride system placed the player this frame

        float lastFrameAt;
        public void Update()
        {
            float rnow = Time.realtimeSinceStartup;
            if (lastFrameAt > 0 && rnow - lastFrameAt > 0.4f) Log.Info("[devtest] hitch " + (rnow - lastFrameAt).ToString("F2") + " s");
            lastFrameAt = rnow;
            for (int i = frames.Count - 1; i >= 0; i--)
            {
                bool keep;
                try { keep = frames[i](); } catch (Exception e) { Fail("frame-driver", e.Message); keep = false; }
                if (!keep) frames.RemoveAt(i);
            }
            if (finished) return;
            if (!isHost && hostQuitArmed && !rt.Net.Active)
            {
                Check("T30-client-told", rt.Net.Status == "Host tallensi ja lopetti.", "status '" + rt.Net.Status + "'");
                Finish();
                return;
            }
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
                    foreach (var o in rt.Objs.ById.Values) if (o.Id > initialMaxId) initialMaxId = o.Id;
                    step = 3; clientDeadline = Now + 300f;
                    break;
                case 3:
                    foreach (var p in rt.Net.Peers.Values)
                        if (p.Ready) { Line("client ready: " + p.Name); firstClient = p.Id.m_SteamID; firstPeer = p; step = 4; stepAt = Now + 10f; return; }
                    if (Now >= clientDeadline) { Fail("client-join", "no client within 300 s"); Finish(); }
                    break;
                case 4:
                    HostNetTests();
                    step = 5; stepAt = Now + 160f;
                    break;
                case 5:
                    // US-005: client leaves and joins again; meanwhile the world changes
                    ownedBeforeLeave = 0;
                    foreach (var o in rt.Objs.ById.Values) if (o.Owner == firstClient) ownedBeforeLeave++;
                    Line("asking client to rejoin (client owns " + ownedBeforeLeave + " objects)");
                    SendDev("rejoin");
                    step = 6; stepAt = Now + 6f; clientDeadline = Now + 300f;
                    break;
                case 6:
                {
                    if (!awayItemMoved)
                    {
                        awayItemMoved = true;
                        int owned = 0;
                        foreach (var o in rt.Objs.ById.Values) if (o.Owner == firstClient) owned++;
                        Check("T23-reclaimed", ownedBeforeLeave > 0 && owned == 0 && !rt.Net.Peers.ContainsValue(firstPeer),
                              "owned before leaving " + ownedBeforeLeave + ", still owned by the gone client " + owned);
                        // only objects from the save: a rejoiner cannot bind parts that fell off / were spawned this session
                        var runtime = new HashSet<uint>();
                        foreach (var o in rt.Objs.ById.Values) if (o.Id > initialMaxId) runtime.Add(o.Id);
                        awayItem = PickRestingItem(runtime);
                        if (awayItem != null) { awayItem.Tr.position += new Vector3(0.7f, 1.2f, 0.4f); awayItem.Rb.WakeUp(); Line("T22 moved " + awayItem.Go.name + " while client away"); }
                        // T28: the client left with "save & quit": its state is in players.json
                        var st = rt.Saves.Stored(firstClient);
                        float hunger; bool hasHunger = st != null && st.Stats.TryGetValue("PlayerHunger", out hunger) && Mathf.Abs(hunger - ResumeStats[0]) < 1f;
                        Check("T28-sidecar-client-quit", File.Exists(rt.Saves.FilePath) && st != null && hasHunger,
                              st != null ? "pos " + PlayerSnapshot.V(st.Pos) + " stats " + st.Stats.Count + " saved " + st.SavedAt : "no entry for " + firstClient);
                    }
                    foreach (var p in rt.Net.Peers.Values)
                        if (p.Ready && p != firstPeer) { Line("client rejoined: " + p.Name + " (same id " + (p.Id.m_SteamID == firstClient) + ")"); step = 7; stepAt = Now + 12f; return; }
                    if (Now >= clientDeadline) { Fail("T22-rejoin", "client did not rejoin within 300 s"); step = 8; }
                    stepAt = Now + 1f;
                    break;
                }
                case 7:
                    if (awayItem != null && awayItem.Alive)
                        SendDev("expect-pos\t" + awayItem.Id + "\t" + V(awayItem.Tr.position) + "\tT22-world-after-rejoin");
                    else Fail("T22-world-after-rejoin", "no item moved");
                    step = 20; stepAt = Now + 6f;
                    break;
                // ---- world audit: baseline diff, interaction sweep on both machines, diff again
                case 20:
                {
                    sentBeforeAudit = rt.Fsms.Sent;
                    var head = rt.Players.Local.Head;
                    var pl = rt.Players.Local.Player;
                    // same LOD / distance-activated objects on both machines: stand next to each other
                    if (pl != null) SendDev("goto@" + V(pl.transform.position + pl.transform.right * 1.5f));
                    step = 21; stepAt = Now + 8f;
                    break;
                }
                case 21:
                    auditDone = false;
                    rt.Audit.Begin("baseline", res => { auditDone = true; Line("AUDIT baseline " + res.Summary); auditBaseline = res; });
                    step = 22;
                    break;
                case 22:
                    if (!auditDone) return;
                    SendDev("sweep");
                    clientSweepDone = false; clientDeadline = Now + 240f;
                    step = 23;
                    break;
                case 23:
                    if (!clientSweepDone && Now < clientDeadline) return;
                    if (!clientSweepDone) Fail("sweep-client", "client never finished its sweep");
                    sweep = InteractionSweep.Build(rt, 1);
                    Line("host sweep: " + sweep.Candidates + " interaction FSMs");
                    step = 24;
                    break;
                case 24:
                    sweep.Update(6);
                    if (!sweep.Done) return;
                    Line("SWEEP host " + sweep.Summary());
                    sweep.WriteLog("sweep_host.txt");
                    step = 25; stepAt = Now + 25f; // let state, vars and digests settle
                    break;
                case 25:
                    auditDone = false;
                    rt.Audit.Begin("after-sweep", res => { auditDone = true; Line("AUDIT after-sweep " + res.Summary); auditAfter = res; });
                    step = 26;
                    break;
                case 26:
                    if (!auditDone) return;
                    if (auditBaseline != null && auditAfter != null)
                        Line("INFO audit unexpected diffs: baseline " + auditBaseline.Unexpected + " -> after sweep " + auditAfter.Unexpected);
                    step = 8;
                    break;
                case 8:
                    Line("FSM stats: sent " + rt.Fsms.Sent + " applied " + rt.Fsms.Applied + " fallback " + rt.Fsms.Fallbacks + " missing " + rt.Fsms.Missing);
                    Line("Obj stats: corrections " + rt.Objs.Corrections + " resyncReq " + rt.Objs.ResyncRequests + " rejected " + rt.Objs.RejectedPackets);
                    // nobody touched anything except the scripted test: background clocks must not leak
                    Check("no-spurious-fsm", sentBeforeAudit <= 9, "sent before the sweep=" + sentBeforeAudit);
                    Check("T17-no-reject-storm", rt.Objs.RejectedPackets < 20, "rejected=" + rt.Objs.RejectedPackets);
                    // T30: host "save & quit" (client logs its stats now and must be told why the session ends)
                    SendDev("prep-host-savequit");
                    step = 9; stepAt = Now + 3f;
                    break;
                case 9:
                    if (!SavesRedirected()) { Fail("T30-host-save-quit", "saves not redirected (" + Es2Path() + "): not saving"); Finish(); return; }
                    quitStartedLocal = DateTime.Now.AddSeconds(-1);
                    Line("T30 host save & quit");
                    rt.Saves.StartSaveQuit();
                    step = 10; clientDeadline = Now + 30f;
                    break;
                case 10:
                {
                    // poll every frame: the game loads the main menu a few seconds after saving
                    var st = rt.Saves.Stored(firstClient);
                    DateTime saved;
                    bool sidecar = st != null && DateTime.TryParse(st.SavedAt, out saved) && saved >= quitStartedLocal;
                    DateTime since = rt.Saves.GameSaveStartedUtc;
                    bool game = since != DateTime.MinValue;
                    foreach (var f in new[] { "defaultES2File.txt", "items.txt" })
                    {
                        string fp = Path.Combine(SaveSync.SaveDir, f);
                        game = game && File.Exists(fp) && File.GetLastWriteTimeUtc(fp) >= since.AddSeconds(-1);
                    }
                    if ((sidecar && game) || Now >= clientDeadline)
                    {
                        Check("T30-host-sidecar", sidecar, st != null ? "client saved " + st.SavedAt : "no entry for " + firstClient);
                        Check("T30-host-game-save", game, "save dir " + SaveSync.SaveDir + ", started " + (since == DateTime.MinValue ? "never" : since.ToString("o")) + ", status '" + rt.Net.Status + "'");
                        Check("T30-host-session-ended", !rt.Net.Active, rt.Net.Status);
                        Finish();
                    }
                    break;
                }
            }
        }

        /// <summary>T28: values the client stores before its save &amp; quit and must get back after rejoining.</summary>
        static readonly string[] ResumeStatNames = { "PlayerHunger", "PlayerThirst", "PlayerFatigue", "PlayerStress", "PlayerUrine", "PlayerDirtiness" };
        static readonly float[] ResumeStats = { 12.5f, 23.5f, 34.5f, 45.5f, 56.5f, 67.5f };
        string ExpectFile { get { return Path.Combine(rt.SettingsDir, "devtest_expect.txt"); } }
        DateTime quitStartedLocal;
        Peer firstPeer;
        bool hostQuitArmed;
        float resumeDeadline;

        void CheckResume()
        {
            string[] want;
            try { want = File.ReadAllLines(ExpectFile); }
            catch (Exception e) { Fail("T28-resume", "no expectation file: " + e.Message); return; }
            var lp = rt.Players.Local.Player;
            var p = want[0].Split('\t');
            var wantPos = new Vector3(float.Parse(p[0]), float.Parse(p[1]), float.Parse(p[2]));
            float d = lp != null ? (lp.transform.position - wantPos).magnitude : -1;
            Check("T28-resume-position", lp != null && d < 1.5f, "distance " + d.ToString("F2") + " m (" + rt.Saves.RestoreInfo + ")");
            var g = PlayMakerGlobals.Instance.Variables;
            var bad = new List<string>();
            for (int i = 0; i < ResumeStatNames.Length; i++)
            {
                var v = g.FindFsmFloat(ResumeStatNames[i]);
                if (v == null || Mathf.Abs(v.Value - ResumeStats[i]) > 1f) bad.Add(ResumeStatNames[i] + "=" + (v != null ? v.Value.ToString("F2") : "null"));
            }
            Check("T28-resume-stats", bad.Count == 0, bad.Count == 0 ? ResumeStatNames.Length + " stats restored" : string.Join(", ", bad.ToArray()));
        }

        int sentBeforeAudit = -1;
        bool auditDone, clientSweepDone;
        WorldAudit.Result auditBaseline, auditAfter;
        InteractionSweep sweep;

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
                    Check("bind-unresolved", rt.Objs.UnresolvedNonAi == 0, "unresolved=" + rt.Objs.UnresolvedNonAi + " (ai " + (rt.Objs.Unresolved - rt.Objs.UnresolvedNonAi) + ") bound=" + rt.Objs.ById.Count);
                    step = 3; stepAt = Now + 8f;
                    break;
                case 3:
                    MoveClientAway();
                    ClientNetTests();
                    step = 4; stepAt = Now + 215f;
                    break;
                case 4:
                    Fail("done", "host never finished");
                    Finish();
                    break;
                case 10:
                    if (Application.loadedLevelName == "MainMenu" && !rt.Net.Active)
                    {
                        // same process continued: the restart marker is not needed
                        try { File.Delete(Path.Combine(rt.SettingsDir, "devtest.txt")); File.Delete(Path.Combine(rt.SettingsDir, "devtest_part1.txt")); } catch { }
                        Check("T28-own-save-restored", !SaveSync.RestorePending, "client save backup restored after save & quit");
                        Line("rejoining");
                        rt.Net.JoinLoopback();
                        step = 11; stepAt = Now + 10f; rejoinDeadline = Now + 300f;
                    }
                    else stepAt = Now + 1f;
                    break;
                case 11:
                    if (rt.Phase == ClientPhase.Playing) { Pass("T22-rejoin", "playing again, bound " + rt.Objs.ById.Count); step = 12; resumeDeadline = Now + 30f; stepAt = Now + 1f; return; }
                    if (!rt.Net.Active) { Line("retry rejoin (" + rt.Net.Status + ")"); rt.Net.JoinLoopback(); }
                    if (Now > rejoinDeadline) { Fail("T22-rejoin", "never reached Playing again"); Finish(); return; }
                    stepAt = Now + 10f;
                    break;
                case 12:
                    if (rt.Saves.RestoreApplied) { stepAt = Now + 1.5f; step = 13; return; }
                    if (Now > resumeDeadline) { Fail("T28-resume", "no stored state applied after rejoin"); step = 4; stepAt = Now + 600f; return; }
                    stepAt = Now + 0.5f;
                    break;
                case 13:
                    CheckResume();
                    step = 4; stepAt = Now + 600f;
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
                if (o.Kind == ObjKind.Vehicle) { vehicles++; vnames.Add(o.Go.name); } else if (o.Kind == ObjKind.Item) items++;
            }
            Check("objects", items > 20 && vehicles > 0, "items=" + items + " vehicles=" + vehicles);
            var kinds = new Dictionary<ObjKind, int>();
            foreach (var o in rt.Objs.ById.Values) { int c; kinds.TryGetValue(o.Kind, out c); kinds[o.Kind] = c + 1; }
            var ks = new List<string>(); foreach (var kv in kinds) ks.Add(kv.Key + "=" + kv.Value);
            Line("INFO object kinds: " + string.Join(" ", ks.ToArray()));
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

            Check("mirrors", rt.Vars.MirrorsFound == 4, "found=" + rt.Vars.MirrorsFound);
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
            Probe();
        }

        /// <summary>Detailed dump (hierarchy, physics, FSM actions) of the objects the interaction tests use.</summary>
        void Probe()
        {
            var sb = new StringBuilder();
            var keys = new[] { "holiday present", "playermailbox", "motor hoist" };
            foreach (var tr in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (tr == null || tr.hideFlags != HideFlags.None || tr.root.gameObject.hideFlags != HideFlags.None) continue;
                string path = ObjectSync.PathOf(tr), low = path.ToLowerInvariant();
                bool hit = false; foreach (var k in keys) if (low.Contains(k)) hit = true;
                if (!hit) continue;
                var rb = tr.GetComponent<Rigidbody>();
                var o = rt.Objs.Find(tr.gameObject);
                sb.Append("T ").Append(path).Append(" tag=").Append(tr.tag).Append(" layer=").Append(tr.gameObject.layer)
                  .Append(" active=").Append(tr.gameObject.activeInHierarchy);
                if (rb != null) sb.Append(" RB kin=").Append(rb.isKinematic).Append(" mass=").Append(rb.mass).Append(" class=").Append(ObjectSync.Classify(rb));
                foreach (var j in tr.GetComponents<Joint>()) sb.Append(" JOINT ").Append(j.GetType().Name).Append("->").Append(j.connectedBody != null ? ObjectSync.PathOf(j.connectedBody.transform) : "world");
                if (o != null) sb.Append(" NETOBJ ").Append(o.Id).Append(' ').Append(o.Kind);
                foreach (var c in tr.GetComponents<Component>()) if (c != null && !(c is Transform) && !(c is PlayMakerFSM)) sb.Append(" [").Append(c.GetType().Name).Append(']');
                sb.AppendLine();
                foreach (var pm in tr.GetComponents<PlayMakerFSM>())
                {
                    sb.Append("  FSM <").Append(pm.FsmName).Append("> state=").Append(pm.ActiveStateName).Append(" enabled=").Append(pm.enabled).AppendLine();
                    try
                    {
                        foreach (var gt in pm.FsmGlobalTransitions) sb.Append("    GLOBAL ").Append(gt.EventName).Append(" -> ").Append(gt.ToState).AppendLine();
                        foreach (var st in pm.FsmStates)
                        {
                            sb.Append("    [").Append(st.Name).Append("]");
                            foreach (var t in st.Transitions) sb.Append(" ").Append(t.EventName).Append("->").Append(t.ToState);
                            sb.AppendLine();
                            foreach (var a in st.Actions)
                            {
                                if (a == null) continue;
                                sb.Append("      ").Append(a.GetType().Name).Append(':');
                                foreach (var f in a.GetType().GetFields())
                                {
                                    object v = f.GetValue(a); string s = null;
                                    if (v == null) continue;
                                    if (v is NamedVariable) { var nv = (NamedVariable)v; s = (nv.UseVariable ? "$" + nv.Name + "=" : "") + Describe(nv); }
                                    else if (v is FsmEvent) s = "!" + ((FsmEvent)v).Name;
                                    else if (v is FsmOwnerDefault) { var od = (FsmOwnerDefault)v; s = od.OwnerOption == OwnerDefaultOption.UseOwner ? "owner" : "$" + od.GameObject.Name + "=" + Describe(od.GameObject); }
                                    else if (v is FsmEventTarget) { var et = (FsmEventTarget)v; s = et.target + (et.fsmName != null ? "/" + et.fsmName.Value : ""); }
                                    else if (v is string || v.GetType().IsPrimitive || v.GetType().IsEnum) s = v.ToString();
                                    if (s != null && f.Name != "Name" && f.Name != "Enabled" && f.Name != "IsOpen" && f.Name != "Active" && f.Name != "Finished")
                                        sb.Append(' ').Append(f.Name).Append('=').Append(s);
                                }
                                sb.AppendLine();
                            }
                        }
                    }
                    catch (Exception e) { sb.Append("    ERR ").Append(e.Message).AppendLine(); }
                }
            }
            try { File.WriteAllText(Path.Combine(rt.SettingsDir, "probe_" + (isHost ? "host" : "client") + ".txt"), sb.ToString()); } catch { }
        }

        static string Describe(NamedVariable nv)
        {
            try
            {
                var go = nv as FsmGameObject; if (go != null) return go.Value != null ? go.Value.name : "null";
                var p = nv.GetType().GetProperty("Value");
                object v = p != null ? p.GetValue(nv, null) : null;
                return v != null ? v.ToString() : "null";
            }
            catch { return "?"; }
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
                SendDev("busy\t" + a.Id); // client must not pick the same item for T2/T3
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

            // T7: detach a car part and install it again via its own Removal / Assembly FSMs
            After(14f, HostPartTest);

            // T8: host spawns an object the client's world doesn't create by itself
            After(34f, HostSpawnTest);

            // T9: continuous FSM state (car + world) follows its authority
            After(38f, HostVarTest);

            // T10: engine of a car driven by someone else
            After(42f, HostVehicleTest);

            // T11: host walks; avatar must follow and play its walk cycle
            After(48f, HostWalkTest);

            // T12: host "drives" the SATSUMA (pushes it); pose + wheel spin must match
            After(55f, HostDriveTest);

            // T13 / T14: AI traffic and NPC people follow the host
            After(68f, HostWorldFollowTest);

            // T15: silent FSM desync on the client is detected and healed
            After(72f, HostHealTest);

            // T19: real interaction transitions on the SATSUMA (door, ignition / lights)
            After(74f, HostInteractionTests);

            // T17/T18/T20/T21: client drives, owns state, interacts, tampers with a global
            After(76f, () => SendDev("client-drive"));

            // T24-T27: client rides as a passenger in the host-driven SATSUMA, then on the trailer
            After(92f, HostRideTest);

            // T40: client opens the holiday gift package and takes the money inside
            After(108f, () => SendDev("client-present"));

            // T41: money the client gains through a local-only interaction (mailbox envelope) reaches the host
            After(130f, () => SendDev("client-money"));

            // T42 / T43: motor hoist: client pumps the arm, host hooks (engine block triggers)
            After(100f, HostHoistHookTest);
            After(118f, () => SendDev("client-hoist"));
        }

        // ============================================================ ride (passenger / trailer)

        void PushVehicle(NetObj v, float secs, float speed)
        {
            rt.Objs.ForceLocked.Add(v.Id);
            rt.Objs.Claim(v, true);
            var rb = v.Rb; Vector3 dir = v.Tr.forward;
            EveryFrame(secs, () => { var vel = rb.velocity; Vector3 f = dir * speed; rb.velocity = new Vector3(f.x, vel.y, f.z); rb.WakeUp(); });
        }

        void StopPushing(NetObj v, string test)
        {
            rt.Objs.ForceLocked.Remove(v.Id);
            rt.Objs.ReleaseLock(v);
            Check(test, v.Owner == rt.Net.LocalId, "owner=" + v.Owner + " host=" + rt.Net.LocalId + " (" + v.Go.name + ")");
        }

        /// <summary>Host side: the rider's avatar must sit in / stand on our copy of the vehicle.</summary>
        void CheckRiderAvatar(string test, NetObj v, bool seat)
        {
            RemotePlayer rp = null; foreach (var r in rt.Players.Remote.Values) rp = r;
            if (rp == null) { Fail(test, "no remote avatar"); return; }
            Vector3 pos = rp.Root.transform.position;
            if (seat)
            {
                float d = (pos - v.Tr.TransformPoint(Ride.SeatHeadLocal(v))).magnitude;
                Check(test, rp.VehicleId == v.Id && d < 0.45f, "vehicle " + rp.VehicleId + " want " + v.Id + ", head " + d.ToString("F2") + " m from the passenger seat");
            }
            else
            {
                var b = Ride.LocalBounds(v); var l = v.Tr.InverseTransformPoint(pos);
                bool inside = l.x > b.min.x - 0.6f && l.x < b.max.x + 0.6f && l.z > b.min.z - 0.6f && l.z < b.max.z + 0.6f && l.y > b.min.y && l.y < b.max.y + 2.4f;
                Check(test, rp.VehicleId == v.Id && inside, "vehicle " + rp.VehicleId + " want " + v.Id + ", avatar local " + l + " deck bounds " + b);
            }
        }

        void HostRideTest()
        {
            var sat = Satsuma();
            if (sat == null) { Fail("T24", "no SATSUMA"); return; }
            foreach (var o in rt.Objs.ById.Values)
                if (o.Kind == ObjKind.Vehicle && o.Alive) Line("INFO seat " + Ride.SeatHeadLocal(o).ToString("F2") + " " + Ride.Describe(o));
            Line("T24 client rides as passenger in " + sat.Go.name + " (seat " + Ride.SeatHeadLocal(sat) + "), host drives");
            SendDev("ride-seat@" + sat.Id);
            After(1.5f, () => PushVehicle(sat, 3f, 4f));
            After(3.2f, () => CheckRiderAvatar("T24-seat-avatar", sat, true));
            After(3.3f, () => SendDev("ride-check@T24-seat@" + sat.Id));
            After(5.5f, () => StopPushing(sat, "T30-host-keeps-car"));
            After(6.5f, () =>
            {
                NetObj flat = null;
                foreach (var o in rt.Objs.ById.Values) if (o.Alive && Ride.IsTrailer(o)) flat = o;
                if (flat == null) { Fail("T26", "no FLATBED trailer"); SendDev("ride-end@T27-exit"); return; }
                Line("T26 client stands on " + flat.Go.name + ", host pulls it");
                SendDev("ride-trailer@" + flat.Id + "@" + sat.Id);
                After(1.5f, () => PushVehicle(flat, 3f, 3f));
                After(3.2f, () => CheckRiderAvatar("T26-trailer-avatar", flat, false));
                After(3.3f, () => SendDev("ride-check@T26-trailer@" + flat.Id));
                After(5.5f, () => { StopPushing(flat, "T26-host-keeps-trailer"); SendDev("ride-end@T27-exit@" + flat.Id); });
            });
        }

        readonly Dictionary<uint, Vector3> rideStart = new Dictionary<uint, Vector3>();

        /// <summary>Client: after leaving, the player stands beside the vehicle on solid ground, controller back on.</summary>
        void CheckExit(string test, NetObj v)
        {
            var pl = rt.Players.Local.Player;
            var cc = pl.GetComponent<CharacterController>();
            var b = Ride.LocalBounds(v); var l = v.Tr.InverseTransformPoint(pl.transform.position);
            bool outside = l.x < b.min.x || l.x > b.max.x || l.z < b.min.z || l.z > b.max.z;
            float ground; bool g = rt.Ride.GroundBelow(pl.transform.position + Vector3.up * 0.3f, null, out ground);
            float gap = g ? pl.transform.position.y - rt.Ride.FeetOffset - ground : 99f;
            Check(test, !rt.Ride.Active && (cc == null || cc.enabled) && outside && Mathf.Abs(gap) < 0.4f,
                  "riding=" + rt.Ride.Active + " cc=" + (cc != null ? cc.enabled.ToString() : "none") + " outside=" + outside + " local " + l + " feet-ground gap " + gap.ToString("F2"));
        }

        void ShotView(string file)
        {
            var cam = Camera.main;
            if (cam == null) return;
            RenderTexture rtex = null; var prev = cam.targetTexture;
            try
            {
                rtex = new RenderTexture(800, 450, 24);
                cam.targetTexture = rtex; cam.Render();
                RenderTexture.active = rtex;
                var tex = new Texture2D(800, 450, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, 800, 450), 0, 0); tex.Apply();
                RenderTexture.active = null;
                File.WriteAllBytes(Path.Combine(rt.SettingsDir, file), tex.EncodeToPNG());
                UnityEngine.Object.Destroy(tex);
                Line("shot " + file);
            }
            catch (Exception e) { Line("shot failed: " + e.Message); }
            finally { cam.targetTexture = prev; if (rtex != null) UnityEngine.Object.Destroy(rtex); }
        }

        void OnRideDev(string[] p)
        {
            NetObj v;
            switch (p[0])
            {
                case "ride-seat":
                    if (!rt.Objs.ById.TryGetValue(uint.Parse(p[1]), out v) || !v.Alive) { Fail("T24-seat-local", "vehicle " + p[1] + " not bound"); return; }
                    rideStart[v.Id] = v.Tr.position;
                    rt.Ride.StartSeat(v);
                    Line("T24 seated in " + v.Go.name + " local " + rt.Ride.LocalPos);
                    break;
                case "ride-trailer":
                {
                    NetObj car;
                    if (rt.Objs.ById.TryGetValue(uint.Parse(p[2]), out car) && rt.Ride.Active) { rt.Ride.End(true); CheckExit("T29-exit-car", car); }
                    if (!rt.Objs.ById.TryGetValue(uint.Parse(p[1]), out v) || !v.Alive) { Fail("T26-trailer-local", "trailer not bound"); return; }
                    // stand in the middle of the deck: highest surface of the trailer itself
                    var b = Ride.LocalBounds(v);
                    Vector3 top = v.Tr.TransformPoint(new Vector3(b.center.x, b.max.y + 1f, b.center.z));
                    Vector3 feet = v.Tr.TransformPoint(new Vector3(b.center.x, b.max.y, b.center.z)); float best = float.MinValue;
                    foreach (var h in Physics.RaycastAll(top, Vector3.down, 5f))
                        if (!h.collider.isTrigger && h.collider.transform.root == v.Go.transform && h.point.y > best) { best = h.point.y; feet = h.point; }
                    rideStart[v.Id] = v.Tr.position;
                    rt.Ride.StartStanding(v, feet);
                    Line("T26 standing on " + v.Go.name + " local " + rt.Ride.LocalPos);
                    break;
                }
                case "ride-check":
                {
                    string test = p[1];
                    if (!rt.Objs.ById.TryGetValue(uint.Parse(p[2]), out v)) { Fail(test + "-local", "not bound"); return; }
                    var veh = v;
                    lateOnce = () => RideCheck(test, veh);
                    break;
                }
                case "ride-end":
                    if (p.Length > 2 && rt.Objs.ById.TryGetValue(uint.Parse(p[2]), out v) && rt.Ride.Active) { rt.Ride.End(true); CheckExit(p[1], v); }
                    else { if (rt.Ride.Active) rt.Ride.End(true); Fail(p[1], "nothing to leave"); }
                    MoveClientAway();
                    break;
            }
        }

        void RideCheck(string test, NetObj v)
        {
                {
                    var pl = rt.Players.Local;
                    float moved = rideStart.ContainsKey(v.Id) ? (v.Tr.position - rideStart[v.Id]).magnitude : 0f;
                    float d;
                    if (rt.Ride.Seated) d = (pl.Head.position - v.Tr.TransformPoint(Ride.SeatHeadLocal(v))).magnitude;
                    else d = (pl.Player.transform.position - v.Tr.TransformPoint(rt.Ride.LocalPos)).magnitude;
                    Check(test + "-local", rt.Ride.Vehicle == v && d < 0.15f && moved > 1f,
                          "riding " + (rt.Ride.Vehicle != null ? rt.Ride.Vehicle.Go.name : "nothing") + ", off anchor " + d.ToString("F2") + " m, vehicle moved " + moved.ToString("F1") + " m here");
                    Check(test + "-owner", v.Owner != rt.Net.LocalId && !v.PendingClaim, "owner=" + v.Owner + " me=" + rt.Net.LocalId);
                    ShotView("ride_" + test + ".png");
                }
        }

        string healKey, healVar; PlayMakerFSM healFsm;
        int ownedBeforeLeave;
        uint initialMaxId; // host: highest id registered from the save (later ids are runtime objects)
        ulong firstClient; bool awayItemMoved; NetObj awayItem; float rejoinDeadline;
        readonly HashSet<PlayMakerFSM> firedFsms = new HashSet<PlayMakerFSM>();

        NetObj Satsuma()
        {
            foreach (var o in rt.Objs.ById.Values) if (o.Kind == ObjKind.Vehicle && o.Alive && o.Go.name.StartsWith("SATSUMA")) return o;
            return null;
        }

        /// <summary>Fire a real player-interaction transition (same path as input) on a matching FSM; the peer must end in the same state.</summary>
        void FireInteraction(string test, Func<PlayMakerFSM, bool> where)
        {
            PlayMakerFSM chosen = null; FsmTransition tr = null; string clickFrom = null;
            foreach (bool idleClickOnly in new[] { true, false })
            {
            if (chosen != null) break;
            foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                if (idleClickOnly && !FsmSync.IsClickState(pm.Fsm.ActiveState)) continue;
                if (firedFsms.Contains(pm) || FsmSync.ExcludedRoots.Contains(pm.transform.root.name) || !where(pm)) continue;
                if (pm.FsmName == "Removal" || pm.FsmName == "Assembly" || pm.FsmName == "Screw") continue; // not a switch: would take the car apart
                FsmState inputState; FsmTransition click;
                if (!FindClick(pm, out inputState, out click)) continue;
                chosen = pm; tr = click; clickFrom = inputState.Name;
                break;
            }
            }
            if (chosen == null)
            {
                Line("INFO " + test + ": no matching interactive FSM");
                int shown = 0;
                foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
                {
                    if (!where(pm) || shown++ >= 2) continue;
                    var sb = new StringBuilder("  candidate " + ObjectSync.PathOf(pm.transform) + " <" + pm.FsmName + "> active=" + pm.ActiveStateName + ":");
                    foreach (var st in pm.FsmStates)
                    {
                        sb.Append(" [").Append(st.Name).Append(':');
                        try { foreach (var a in st.Actions) sb.Append(a.GetType().Name).Append(','); } catch (Exception e) { sb.Append("ERR ").Append(e.GetType().Name); }
                        sb.Append(']');
                    }
                    Line(sb.ToString());
                }
                return;
            }
            firedFsms.Add(chosen);
            string key = rt.Fsms.AddressKey(chosen);
            Line(test + " click " + ObjectSync.PathOf(chosen.transform) + " <" + chosen.FsmName + "> " + clickFrom + " --" + tr.EventName + "--> " + tr.ToState +
                 " (was " + chosen.ActiveStateName + ")");
            // real path: be in the click state and press (input edge) -> DoTransition hook -> CausedByLocalInput -> send
            int sentBefore = rt.Fsms.Sent;
            if (chosen.ActiveStateName != clickFrom) FsmSync.ForceState(chosen.Fsm, clickFrom);
            if (chosen.ActiveStateName == clickFrom)
            {
                FsmSync.ForceInputEdge = true;
                try { chosen.Fsm.Event(tr.FsmEvent); }
                finally { FsmSync.ForceInputEdge = false; }
            }
            bool realPath = rt.Fsms.Sent > sentBefore;
            if (!realPath)
            {
                Line(test + " click state left on entry (" + chosen.ActiveStateName + "): replaying via TestFireAs");
                rt.Fsms.TestFireAs(chosen, clickFrom, tr.EventName, tr.ToState);
            }
            if (realPath) Pass(test + "-real-filter", "sent by the input filter");
            else Line("INFO " + test + ": no idle click state on matching FSMs, replayed (receiver path still verified)");
            After(5f, () => SendDev("expect-fsm\t" + key + "\t" + chosen.ActiveStateName + "\t" + test));
        }

        /// <summary>
        /// The press a player would make on this FSM: from the active state follow transitions (like
        /// the mouse pointing at the object, "Wait player" -> "Wait button") to a state that waits for a
        /// button / key, and pick the transition its click action sends.
        /// </summary>
        static bool FindClick(PlayMakerFSM pm, out FsmState inputState, out FsmTransition click, bool allowFinished = false)
        {
            inputState = null; click = null;
            var st = pm.Fsm.ActiveState;
            if (st == null) return false;
            var queue = new List<FsmState> { st };
            for (int qi = 0; qi < queue.Count && qi < 12 && inputState == null; qi++)
            {
                if (IsClickState(queue[qi])) { inputState = queue[qi]; break; }
                foreach (var t in queue[qi].Transitions)
                {
                    var to = t != null ? pm.Fsm.GetState(t.ToState) : null;
                    if (to != null && !queue.Contains(to)) queue.Add(to);
                }
            }
            if (inputState == null) return false;
            // the event the click action sends (e.g. GetMouseButtonDown.sendEvent) is the press
            var clickEvents = new List<string>();
            foreach (var act in inputState.Actions)
            {
                if (act == null) continue;
                // (hover actions in the same state send FINISHED on mouse-off: that is not the press)
                if (allowFinished && !IsClickAction(act)) continue;
                foreach (var f in act.GetType().GetFields())
                    if (f.FieldType == typeof(FsmEvent)) { var ev = f.GetValue(act) as FsmEvent; if (ev != null) clickEvents.Add(ev.Name); }
            }
            foreach (var t in inputState.Transitions)
            {
                if (t != null && t.FsmEvent != null && clickEvents.Contains(t.EventName) && t.ToState != inputState.Name &&
                    pm.Fsm.GetState(t.ToState) != null && t.EventName.IndexOf("MOUSE", StringComparison.OrdinalIgnoreCase) < 0)
                { click = t; return true; }
            }
            foreach (var t in inputState.Transitions)
            {
                if (t == null || t.FsmEvent == null || t.EventName == "FINISHED" || pm.Fsm.GetState(t.ToState) == null) continue;
                if (t.EventName.IndexOf("MOUSE", StringComparison.OrdinalIgnoreCase) >= 0 && t.EventName.IndexOf("DOWN", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.EventName.IndexOf("UP", StringComparison.OrdinalIgnoreCase) < 0) continue; // hover enter/exit, not a press
                click = t; return true;
            }
            // a click action that just finishes its state (GetButtonDown without sendEvent)
            if (allowFinished)
                foreach (var t in inputState.Transitions)
                    if (t != null && t.EventName == "FINISHED" && pm.Fsm.GetState(t.ToState) != null) { click = t; return true; }
            return false;
        }

        /// <summary>A player's press on this FSM through the real path: hover locally, input edge, click event.</summary>
        bool PlayerClick(PlayMakerFSM pm, string test)
        {
            FsmState from; FsmTransition t;
            if (!FindClick(pm, out from, out t, true)) { Line("INFO " + test + ": no click state in " + Describe(pm)); return false; }
            if (pm.ActiveStateName != from.Name) FsmSync.ForceState(pm.Fsm, from.Name);
            // a hover state ("Wait button") leaves itself at once when nothing is under the test's
            // mouse: sit in it without running its actions, as if the player were pointing at the object
            if (pm.ActiveStateName != from.Name) SetActiveStateQuietly(pm.Fsm, from);
            int sent = rt.Fsms.Sent;
            FsmSync.ForceInputEdge = true;
            try { pm.Fsm.Event(t.FsmEvent); }
            finally { FsmSync.ForceInputEdge = false; }
            Line(test + " click " + Describe(pm) + " " + from.Name + " --" + t.EventName + "--> " + t.ToState + " now " + pm.ActiveStateName +
                 " (replicated " + (rt.Fsms.Sent - sent) + ")");
            return rt.Fsms.Sent > sent;
        }

        static void SetActiveStateQuietly(Fsm fsm, FsmState st)
        {
            foreach (var f in typeof(Fsm).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
            {
                if (f.FieldType == typeof(FsmState) && f.Name.IndexOf("activeState", StringComparison.OrdinalIgnoreCase) >= 0) f.SetValue(fsm, st);
                else if (f.FieldType == typeof(string) && f.Name.IndexOf("activeStateName", StringComparison.OrdinalIgnoreCase) >= 0) f.SetValue(fsm, st.Name);
            }
        }

        static string Describe(PlayMakerFSM pm) { return ObjectSync.PathOf(pm.transform) + " <" + pm.FsmName + ">"; }

        /// <summary>A state that reacts to a button / key press (not just the mouse hovering over something).</summary>
        static bool IsClickAction(FsmStateAction a)
        {
            string n = a.GetType().Name;
            return n.StartsWith("GetMouseButton") || n.StartsWith("GetButton") || n.StartsWith("GetKey") || n.StartsWith("CInputGet");
        }

        static bool IsClickState(FsmState st)
        {
            try
            {
                foreach (var a in st.Actions)
                {
                    if (a == null) continue;
                    string n = a.GetType().Name;
                    if (n.StartsWith("GetMouseButton") || n.StartsWith("GetButton") || n.StartsWith("GetKey") || n.StartsWith("CInputGet")) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        static bool OnSatsuma(PlayMakerFSM pm) { return pm.transform.root.name.StartsWith("SATSUMA"); }
        static bool IsCar(PlayMakerFSM pm) { return pm.transform.root.GetComponent("CarDynamics") != null; }
        static bool PathHas(PlayMakerFSM pm, params string[] keys)
        {
            string n = (ObjectSync.PathOf(pm.transform) + " " + pm.FsmName).ToLowerInvariant();
            foreach (var k in keys) if (n.Contains(k)) return true;
            return false;
        }
        static bool NameHas(PlayMakerFSM pm, params string[] keys)
        {
            string n = (pm.gameObject.name + " " + pm.FsmName).ToLowerInvariant();
            foreach (var k in keys) if (n.Contains(k)) return true;
            return false;
        }

        /// <summary>US-002/003/004 client side: drive the SATSUMA, own its state, interact, tamper with a global.</summary>
        void ClientDriveTests()
        {
            var sat = Satsuma();
            if (sat == null) { Fail("T17", "no SATSUMA here"); return; }
            rt.Objs.ForceLocked.Add(sat.Id);
            rt.Objs.Claim(sat, true);
            Line("T17 client claims SATSUMA " + sat.Id);
            // the host refuses while its own copy still settles from T12 (owner activity grace); the claim retries every second
            After(3f, () =>
            {
                Check("T17-claim", sat.Owner == rt.Net.LocalId && sat.Locked, "owner=" + sat.Owner + " locked=" + sat.Locked);
                var rb = sat.Rb; Vector3 dir = -sat.Tr.forward;
                var vc = rt.Vehicles.Get(sat.Id);
                if (vc != null)
                {
                    // as if a driver sat in: the game only simulates wheels of an occupied / nearby car
                    foreach (var wh in vc.Wheels) if (wh != null) wh.enabled = true;
                    if (vc.Dt != null) vc.Dt.enabled = true;
                }
                EveryFrame(3f, () => { var v = rb.velocity; Vector3 f = dir * 4f; rb.velocity = new Vector3(f.x, v.y, f.z); rb.WakeUp(); });
                After(1.8f, () => SendDev("expect-wheels@" + sat.Id + "@" + AvgWheelSpin(rt.Vehicles.Get(sat.Id)).ToString("R") + "@T17-host-wheel-spin"));

                // T18: we own the car now, so our change to its FSM state is authoritative
                ClientAuthorityTest();

                After(6f, () => { rt.Objs.ForceLocked.Remove(sat.Id); rt.Objs.ReleaseLock(sat); Line("T17 released SATSUMA"); });
                After(13f, () => SendDev("expect-pos\t" + sat.Id + "\t" + V(sat.Tr.position) + "\tT17-client-car-pose"));
            });

            // T23 prep: keep holding an item (locked) until we leave the session
            var keep = PickRestingItem(new HashSet<uint>(busy));
            if (keep != null) { rt.Objs.ForceLocked.Add(keep.Id); rt.Objs.Claim(keep, true); Line("T23 holding " + keep.Go.name + " id " + keep.Id); }

            // T20: client-side interaction reaches the host
            FireInteraction("T20-client-interaction", pm => OnSatsuma(pm) && NameHas(pm, "hood", "door", "light", "wiper", "radio"));

            // T21: a local change to a shared global must snap back to the host's value
            var g = PlayMakerGlobals.Instance.Variables.FindFsmFloat("HouseElectricityKWH");
            if (g != null)
            {
                g.Value += 500f;
                Line("T21 tampered HouseElectricityKWH locally");
                After(3f, () => SendDev("req-global@HouseElectricityKWH@T21-global-heal"));
            }
        }

        static FsmFloat MoneyVar { get { return PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerMoney"); } }

        static PlayMakerFSM FindFsm(string fsmName, Func<PlayMakerFSM, bool> where)
        {
            PlayMakerFSM best = null;
            foreach (var pm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
            {
                if (pm == null || pm.hideFlags != HideFlags.None || pm.FsmName != fsmName || !where(pm)) continue;
                if (best == null || (pm.gameObject.activeInHierarchy && !best.gameObject.activeInHierarchy)) best = pm;
            }
            return best;
        }

        /// <summary>
        /// T40: the client opens the holiday present held in its hand (the game parents held items under
        /// PLAYER) and takes the money inside. The host must see the package opened and get the money,
        /// and the client's money must stay after the host's periodic full resend of the globals.
        /// </summary>
        void ClientPresentTest()
        {
            var use = FindFsm("Use", pm => pm.gameObject.name.StartsWith("holiday present"));
            if (use == null || !use.gameObject.activeInHierarchy) { Fail("T40-present", "no active holiday present here"); return; }
            var o = rt.Objs.Find(use.gameObject);
            var money = MoneyVar;
            float before = money.Value;
            string key = rt.Fsms.AddressKey(use);
            Line("T40 present " + Describe(use) + " state " + use.ActiveStateName + " netobj " + (o != null ? o.Id.ToString() : "-") + " money " + before);
            if (o != null) { rt.Objs.ForceLocked.Add(o.Id); rt.Objs.Claim(o, true); }
            After(1.5f, () =>
            {
                // hold it like the game does: under the player's hand
                var pivot = rt.Players.Local.Player != null ? FindChild(rt.Players.Local.Player.transform, "ItemPivot") : null;
                var tr = use.transform; var oldParent = tr.parent; var rb = use.GetComponent<Rigidbody>();
                bool kin = rb != null && rb.isKinematic;
                if (pivot != null) { if (rb != null) rb.isKinematic = true; tr.SetParent(pivot, true); }
                Line("T40 holding present under " + (pivot != null ? ObjectSync.PathOf(pivot) : "(no ItemPivot)"));
                bool sent = PlayerClick(use, "T40-present-open");
                Check("T40-present-open-sent", sent, "client replicated the opening");
                After(0.5f, () =>
                {
                    if (tr != null && tr.parent == pivot && pivot != null) { tr.SetParent(oldParent, true); if (rb != null) rb.isKinematic = kin; }
                    if (o != null) { rt.Objs.ForceLocked.Remove(o.Id); if (o.Alive) rt.Objs.ReleaseLock(o); }
                });
                After(3f, () =>
                {
                    string state = use != null && use.gameObject.activeInHierarchy ? use.ActiveStateName : "<gone>";
                    Line("T40 present after opening: " + state);
                    var cash = FindFsm("Use", pm => pm.gameObject.name == "Money" && ObjectSync.PathOf(pm.transform).Contains("holiday present") && pm.gameObject.activeInHierarchy);
                    if (cash == null) cash = FindFsm("Use", pm => pm.gameObject.name == "Money" && pm.gameObject.activeInHierarchy);
                    if (cash == null) { Fail("T40-present-money", "no money in the opened present"); return; }
                    PlayerClick(cash, "T40-present-money");
                    After(1.5f, () => Check("T40-client-money-gain", money.Value > before + 0.5f, "before " + before + " now " + money.Value));
                    After(12f, () =>
                    {
                        Check("T40-client-money-stays", money.Value > before + 0.5f, "before " + before + " after 12 s " + money.Value);
                        string st = use != null && use.gameObject.activeInHierarchy ? use.ActiveStateName : "<gone>";
                        SendDev("expect-fsm-or-gone@" + key.Replace('\t', '@') + "@" + st + "@T40-host-present");
                        SendDev("expect-money@" + before.ToString("R") + "@" + money.Value.ToString("R") + "@T40-host-money");
                    });
                });
            });
        }

        /// <summary>T41: a local-only money change on the client (envelope money) is added on the host and stays.</summary>
        void ClientMoneyTest()
        {
            var money = MoneyVar;
            float before = money.Value;
            money.Value += 75f;
            Line("T41 client took 75 mk locally: " + before + " -> " + money.Value);
            After(10f, () =>
            {
                Check("T41-client-money-stays", Mathf.Abs(money.Value - (before + 75f)) < 0.01f, "before " + before + " after 10 s " + money.Value);
                SendDev("expect-money@" + before.ToString("R") + "@" + money.Value.ToString("R") + "@T41-host-money");
            });
        }

        /// <summary>T42: the client pumps the motor hoist arm up (what the Usage FSM's "Up" state does every frame).</summary>
        void ClientHoistTest()
        {
            if (rt.Hoists.List.Count == 0) { Fail("T42-hoist-arm", "no motor hoist here"); return; }
            var h = rt.Hoists.List[0];
            float start = h.Angle.Value;
            float dir = start > 370f ? -1f : 1f;
            Line("T42 pumping hoist " + h.Base.Id + " from angle " + start);
            EveryFrame(1.5f, () =>
            {
                h.Angle.Value = Mathf.Clamp(h.Angle.Value + 0.07f * dir, 330f, 380f);
                var e = h.Arm.localEulerAngles; e.x = h.Angle.Value; h.Arm.localEulerAngles = e;
            });
            After(4f, () =>
            {
                Check("T42-hoist-pumped-here", Mathf.Abs(h.Angle.Value - start) > 1f, "angle " + start + " -> " + h.Angle.Value);
                SendDev("expect-hoist@" + h.Base.Id + "@" + h.Angle.Value.ToString("R") + "@T42-hoist-arm");
            });
        }

        /// <summary>T43: the engine block reaches both hook triggers on the host; the client's hook must follow (bolts appear).</summary>
        void HostHoistHookTest()
        {
            var hook = FindFsm("Hook", pm => pm.gameObject.name == "Hoist" && pm.FsmVariables.FindFsmBool("Trigger1") != null && pm.gameObject.activeInHierarchy);
            if (hook == null) { Fail("T43-hoist-hook", "no motor hoist Hook FSM"); return; }
            var t1 = hook.FsmVariables.FindFsmBool("Trigger1"); var t2 = hook.FsmVariables.FindFsmBool("Trigger2");
            string key = rt.Fsms.AddressKey(hook);
            Line("T43 block at the hoist hooks: " + Describe(hook) + " state " + hook.ActiveStateName);
            t1.Value = true; t2.Value = true;
            After(6f, () =>
            {
                var bolts = hook.transform.Find("Hooks/Bolts");
                bool b = bolts != null && bolts.gameObject.activeSelf;
                Line("T43 host hook " + hook.ActiveStateName + " bolts " + b);
                Check("T43-hoist-hook-host", hook.ActiveStateName == "Trigger" && b, "state " + hook.ActiveStateName + " bolts " + b);
                SendDev("expect-hook@" + key.Replace('\t', '@') + "@" + hook.ActiveStateName + "@" + b + "@T43-hoist-hook");
                After(2f, () => { t1.Value = false; t2.Value = false; Line("T43 block left the hooks"); });
                After(10f, () =>
                {
                    bool b2 = bolts != null && bolts.gameObject.activeSelf;
                    SendDev("expect-hook@" + key.Replace('\t', '@') + "@" + hook.ActiveStateName + "@" + b2 + "@T43-hoist-unhook");
                });
            });
        }

        static Transform FindChild(Transform t, string name)
        {
            if (t.name == name) return t;
            for (int i = 0; i < t.childCount; i++) { var r = FindChild(t.GetChild(i), name); if (r != null) return r; }
            return null;
        }

        /// <summary>
        /// T18: write 1234.5 into SATSUMA FSM floats the game leaves alone (verified 1 s later on this
        /// machine), then the host must hold exactly 1234.5: only the owner's sync can put it there.
        /// </summary>
        void ClientAuthorityTest()
        {
            var cands = new List<KeyValuePair<PlayMakerFSM, FsmFloat>>();
            foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                if (!OnSatsuma(pm) || pm.FsmName == "Removal" || pm.FsmName == "Assembly") continue;
                foreach (var f in pm.FsmVariables.FloatVariables)
                {
                    string n = f.Name.ToLowerInvariant();
                    if (n.Contains("time") || n.Contains("rpm") || n.Contains("speed") || n.Contains("wear") || n.Contains("temp")) continue;
                    cands.Add(new KeyValuePair<PlayMakerFSM, FsmFloat>(pm, f));
                    if (cands.Count >= 12) break;
                }
                if (cands.Count >= 12) break;
            }
            if (cands.Count == 0) { Fail("T18-client-authority", "no SATSUMA FSM float"); return; }
            foreach (var c in cands) c.Value.Value = 1234.5f;
            After(1f, () =>
            {
                foreach (var c in cands)
                {
                    if (c.Value.Value != 1234.5f) continue; // the game rewrote this one
                    var pm = c.Key; string vn = c.Value.Name;
                    Line("T18 " + ObjectSync.PathOf(pm.transform) + " <" + pm.FsmName + "> " + vn + " keeps 1234.5 here");
                    string key = rt.Fsms.AddressKey(pm);
                    After(4f, () => SendDev("expect-var\t" + key + "\t" + vn + "\t1234.5\tT18-client-authority"));
                    return;
                }
                Fail("T18-client-authority", "every candidate float was rewritten by the game (" + cands.Count + ")");
            });
        }

        void HostInteractionTests()
        {
            // this save's SATSUMA has no doors installed: any car's door / hood (incl. the hood lock) counts
            FireInteraction("T19-door", pm => IsCar(pm) && PathHas(pm, "door", "hood", "bootlid", "trunk"));
            FireInteraction("T19-ignition-or-lights", pm => OnSatsuma(pm) && NameHas(pm, "ignition", "key", "light", "starter"));
        }

        /// <summary>T15: the client silently corrupts a host-owned FSM value; the FSM digest must heal it.</summary>
        void HostHealTest()
        {
            if (healKey == null) { Fail("T15-fsm-heal", "no world FSM from T9"); return; }
            Line("T15 asking client to corrupt " + healVar);
            SendDev("corrupt-var@" + healKey.Replace('\t', '@') + "@" + healVar);
            After(15f, () =>
            {
                var fv = healFsm.FsmVariables.FindFsmFloat(healVar);
                SendDev("expect-var\t" + healKey + "\t" + healVar + "\t" + fv.Value.ToString("R") + "\tT15-fsm-heal");
            });
        }

        void HostWalkTest()
        {
            var pl = rt.Players.Local.Player;
            if (pl == null) { Fail("T11", "no PLAYER"); return; }
            var tr = pl.transform;
            Vector3 start = tr.position, dir = Vector3.ProjectOnPlane(rt.Players.Local.Head.forward, Vector3.up).normalized;
            float t0 = Now;
            Line("T11 walking 5 m");
            EveryFrame(3.6f, () => { tr.position = start + dir * Mathf.Min(5f, (Now - t0) * 1.4f); });
            After(2f, () => SendDev("expect-walking"));
            After(5.5f, () => SendDev("expect-avatar@" + V(rt.Players.Local.Head.position) + "@T11-avatar-end"));
        }

        static float AvgWheelSpin(VehicleSync.Car c)
        {
            if (c == null || c.Wheels.Length == 0) return 0;
            float sum = 0; foreach (var w in c.Wheels) if (w != null) sum += Mathf.Abs(w.angularVelocity);
            return sum / c.Wheels.Length;
        }

        void HostDriveTest()
        {
            NetObj sat = null;
            foreach (var o in rt.Objs.ById.Values) if (o.Kind == ObjKind.Vehicle && o.Go.name.StartsWith("SATSUMA")) sat = o;
            if (sat == null || sat.Rb == null) { Fail("T12", "no SATSUMA"); return; }
            var car = rt.Vehicles.Get(sat.Id);
            var rb = sat.Rb;
            Vector3 dir = sat.Tr.forward;
            Line("T12 pushing SATSUMA at 4 m/s for 3 s");
            EveryFrame(3f, () => { var v = rb.velocity; Vector3 f = dir * 4f; rb.velocity = new Vector3(f.x, v.y, f.z); rb.WakeUp(); });
            After(1.8f, () =>
            {
                float spin = AvgWheelSpin(car);
                Line("T12 host wheel spin " + spin.ToString("F2") + " rad/s, moving=" + sat.IsMovingLocally() + " wheels=" + car.Wheels.Length +
                     " lastSent=" + car.LastSentAv.ToString("F2") + " sentAgo=" + (Time.realtimeSinceStartup - car.LastSentAt).ToString("F2") + " owner=" + sat.Owner);
                SendDev("expect-wheels@" + sat.Id + "@" + spin.ToString("R"));
            });
            After(10f, () => SendDev("expect-pos@" + sat.Id + "@" + V(sat.Tr.position) + "@T12-car-pose"));
        }

        void HostWorldFollowTest()
        {
            var sb = new StringBuilder("expect-ai");
            int n = 0;
            foreach (var o in rt.Objs.ById.Values)
            {
                if (o.Kind != ObjKind.Ai || !o.Alive || !o.Go.activeInHierarchy) continue;
                sb.Append("@").Append(o.Id).Append("@").Append(V(o.Tr.position));
                if (++n >= 6) break;
            }
            Line("T13 checking " + n + " AI cars");
            if (n > 0) SendDev(sb.ToString()); else Line("INFO T13 no active AI car on host");

            string path; var npc = rt.Npcs.FindMoving(out path);
            if (npc == null) { Line("INFO T14 no NPC tracked (tracked=" + rt.Npcs.Tracked + ")"); return; }
            Line("T14 checking NPC " + path + " (tracked " + rt.Npcs.Tracked + ")");
            SendDev("expect-npc@" + path + "@" + V(npc.position) + "@" + npc.gameObject.activeInHierarchy);
        }

        PlayMakerFSM PickVarFsm(Func<PlayMakerFSM, bool> where, out string varName)
        {
            varName = null;
            PlayMakerFSM best = null; int bestScore = -1;
            foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                if (!where(pm) || FsmSync.IsInputState(pm.Fsm.ActiveState)) continue;
                foreach (var f in pm.FsmVariables.FloatVariables)
                {
                    int score = 0;
                    string n = f.Name.ToLowerInvariant();
                    if (n.Contains("wear") || n.Contains("level") || n.Contains("fuel") || n.Contains("oil")) score += 2;
                    if (n.Contains("timer") || n.Contains("rpm") || n.Contains("speed") || n.Contains("time")) score -= 5;
                    if (score > bestScore) { bestScore = score; best = pm; varName = f.Name; }
                }
            }
            return best;
        }

        void HostVarTest()
        {
            string carVar, worldVar;
            var car = PickVarFsm(pm => pm.transform.root.name.StartsWith("SATSUMA") && !FsmVarSync.IsPerMachine(pm), out carVar);
            var world = PickVarFsm(pm => pm.transform.root.name == "YARD" && !FsmVarSync.IsPerMachine(pm), out worldVar);
            foreach (var pair in new[] { new KeyValuePair<PlayMakerFSM, string>(car, carVar), new KeyValuePair<PlayMakerFSM, string>(world, worldVar) })
            {
                var pm = pair.Key; string name = pair.Value;
                string test = pm == car ? "T9-car-var" : "T9-world-var";
                if (pm == null) { Fail(test, "no FSM with a float var"); continue; }
                var fv = pm.FsmVariables.FindFsmFloat(name);
                fv.Value = 4321.5f;
                Line(test + " set " + ObjectSync.PathOf(pm.transform) + " <" + pm.FsmName + "> " + name);
                string key = rt.Fsms.AddressKey(pm);
                if (pm == world) { healKey = key; healVar = name; healFsm = pm; }
                After(6f, () => SendDev("expect-var\t" + key + "\t" + name + "\t" + fv.Value.ToString("R") + "\t" + test));
            }
            After(6.5f, () => Line("FSM vars: tracked " + rt.FsmVars.VarsTracked + " sent " + rt.FsmVars.ValuesSent + " bytes " + rt.FsmVars.BytesSent));
        }

        void HostVehicleTest()
        {
            NetObj sat = null;
            foreach (var o in rt.Objs.ById.Values) if (o.Kind == ObjKind.Vehicle && o.Go.name.StartsWith("SATSUMA")) sat = o;
            var car = sat != null ? rt.Vehicles.Get(sat.Id) : null;
            Check("vehicle-hooks", VehicleSync.HookInstalled, VehicleSync.HookError);
            if (car == null || car.Dt == null) { Fail("T10", "SATSUMA drivetrain not found"); return; }
            car.TestRpm = 2500f;
            Line("T10 reporting SATSUMA rpm 2500 (id " + sat.Id + ")");
            After(5f, () => SendDev("expect-rpm	" + sat.Id + "	2500"));
            After(8f, () => car.TestRpm = -1f);
        }

        static string ParentPath(Transform t) { return t.parent != null ? ObjectSync.PathOf(t.parent) : ""; }

        void HostPartTest()
        {
            PlayMakerFSM removal = null, assembly = null; int bestScore = -1;
            foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                if (pm.FsmName != "Removal" || pm.transform.parent == null) continue;
                if (!pm.transform.root.name.StartsWith("SATSUMA")) continue;
                if (pm.Fsm.GetState("Remove part") == null) continue;
                var trig = pm.FsmVariables.FindFsmGameObject("Trigger");
                if (trig == null || trig.Value == null) continue;
                PlayMakerFSM asm = null;
                foreach (var c in trig.Value.GetComponents<PlayMakerFSM>())
                    if (c.FsmName == "Assembly" && c.Fsm.GetState("Assemble") != null) asm = c;
                if (asm == null) continue;
                // simple body part, nothing installed on top of it
                int score = pm.GetComponentsInChildren<PlayMakerFSM>(true).Length < 12 ? 1 : 0;
                if (pm.gameObject.name.StartsWith("bumper rear")) score += 2;
                if (score > bestScore) { bestScore = score; removal = pm; assembly = asm; }
            }
            if (removal == null) { Fail("T7", "no removable SATSUMA part with Assembly trigger"); return; }

            var part = removal.gameObject;
            string origParent = ParentPath(part.transform);
            Vector3 origLocal = part.transform.localPosition;
            Line("T7 detaching " + ObjectSync.PathOf(part.transform) + " (trigger " + assembly.gameObject.name + ")");
            rt.Fsms.TestSwitch(removal, "Remove part");

            After(10f, () =>
            {
                var o = rt.Objs.Find(part);
                var rb = part.GetComponent<Rigidbody>();
                Line("T7 host after detach: parent='" + ParentPath(part.transform) + "' tag=" + part.tag +
                     " rb=" + (rb != null ? (rb.isKinematic ? "kinematic" : "dynamic") : "none") + " id=" + (o != null ? o.Id.ToString() : "-"));
                Check("T7-host-detached", part.transform.parent == null && o != null, "registered=" + (o != null));
                if (o == null) return;
                SendDev("expect-detached\t" + o.Id + "\t" + V(part.transform.position));

                After(3f, () =>
                {
                    var pv = assembly.FsmVariables.FindFsmGameObject("Part");
                    if (pv != null && pv.Value != part) Line("T7 note: Assembly.Part = " + (pv.Value != null ? pv.Value.name : "null"));
                    rt.Fsms.TestSwitch(assembly, "Assemble");
                    After(6f, () =>
                    {
                        var rb2 = part.GetComponent<Rigidbody>();
                        string kin = rb2 != null ? (rb2.isKinematic ? "kinematic" : "dynamic") : "none";
                        string p = ParentPath(part.transform);
                        Check("T7-host-reattached", p == origParent,
                              "parent='" + p + "' tag=" + part.tag + " rb=" + kin + " local shift " +
                              (part.transform.localPosition - origLocal).magnitude.ToString("F3"));
                        SendDev("expect-attached\t" + o.Id + "\t" + p + "\t" + V(part.transform.localPosition) + "\t" + kin);
                    });
                });
            });
        }

        void HostSpawnTest()
        {
            var tpl = PickRestingItem(null);
            if (tpl == null) { Fail("T8", "no template item"); return; }
            var go = (GameObject)UnityEngine.Object.Instantiate(tpl.Go, tpl.Tr.position + new Vector3(0.6f, 1.2f, 0f), tpl.Tr.rotation);
            go.name = tpl.Go.name;
            Line("T8 spawned copy of " + tpl.Go.name);
            After(14f, () =>
            {
                var o = rt.Objs.Find(go);
                if (o == null) { Fail("T8-spawn", "host never registered the spawn"); return; }
                SendDev("expect-pos\t" + o.Id + "\t" + V(go.transform.position) + "\tT8-spawn");
            });
        }

        void HostFsmTest()
        {
            PlayMakerFSM chosen = null; FsmTransition tr = null;
            foreach (bool doorsOnly in new[] { true, false })
            {
                foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
                {
                    if (FsmSync.ExcludedRoots.Contains(pm.transform.root.name)) continue;
                    // not a switch: removing a part (e.g. a Satsuma door) drops it onto the car for later tests
                    if (pm.FsmName == "Removal" || pm.FsmName == "Assembly" || pm.FsmName == "Screw") continue;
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

        void MoveClientAway()
        {
            var pl = rt.Players.Local.Player;
            if (pl == null) return;
            Vector3 from = pl.transform.position, to = from + new Vector3(150f, 0f, 0f);
            RaycastHit hit;
            if (Physics.Raycast(to + Vector3.up * 400f, Vector3.down, out hit, 1000f)) to = hit.point + Vector3.up * 1.2f;
            pl.transform.position = to;
            Line("INFO client player moved 150 m away from the host: " + from + " -> " + to);
        }

        void ClientNetTests()
        {
            var avoid = new HashSet<uint>(busy);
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

        /// <summary>Render the remote avatar from a temporary camera to a PNG in the settings folder.</summary>
        void Shot(RemotePlayer rp, string file, Vector3 localDir)
        {
            GameObject camGo = null; RenderTexture rtex = null;
            try
            {
                var root = rp.Root.transform;
                Vector3 target = root.position + Vector3.down * 0.8f;
                camGo = new GameObject("DevShotCam");
                var cam = camGo.AddComponent<Camera>();
                cam.fieldOfView = 50; cam.nearClipPlane = 0.05f; cam.farClipPlane = 500f;
                // render only the avatar (layer 31) on a plain background so scenery can't hide it
                foreach (var t in rp.Root.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = 31;
                cam.cullingMask = 1 << 31;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.55f, 0.7f, 0.85f);
                camGo.transform.position = target + root.TransformDirection(localDir) * 3f + Vector3.up * 0.2f;
                camGo.transform.LookAt(target);
                rtex = new RenderTexture(640, 640, 24);
                cam.targetTexture = rtex;
                cam.Render();
                RenderTexture.active = rtex;
                var tex = new Texture2D(640, 640, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, 640, 640), 0, 0);
                tex.Apply();
                RenderTexture.active = null;
                File.WriteAllBytes(Path.Combine(rt.SettingsDir, file), tex.EncodeToPNG());
                UnityEngine.Object.Destroy(tex);
                Line("shot " + file);
            }
            catch (Exception e) { Line("shot failed: " + e.Message); }
            finally
            {
                foreach (var t in rp.Root.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = 0;
                if (camGo != null) { camGo.GetComponent<Camera>().targetTexture = null; UnityEngine.Object.Destroy(camGo); }
                if (rtex != null) UnityEngine.Object.Destroy(rtex);
            }
        }

        public void OnDev(string cmd)
        {
            var p = cmd.Split('\t', '@');
            switch (p[0])
            {
                case "prep-host-savequit":
                case "done":
                    Line("FSM stats: sent " + rt.Fsms.Sent + " applied " + rt.Fsms.Applied + " fallback " + rt.Fsms.Fallbacks + " missing " + rt.Fsms.Missing);
                    Line("Obj stats: corrections " + rt.Objs.Corrections + " resyncReq " + rt.Objs.ResyncRequests + " rejected " + rt.Objs.RejectedPackets +
                         " spawned " + rt.Objs.Spawned + " unresolved " + rt.Objs.Unresolved);
                    Line("FSM vars: tracked " + rt.FsmVars.VarsTracked + " applied " + rt.FsmVars.ValuesApplied + " states " + rt.FsmVars.StatesApplied +
                         " missing " + rt.FsmVars.Missing + " rejected " + rt.FsmVars.Rejected + " sent " + rt.FsmVars.ValuesSent);
                    Line("FSM digest: mismatches " + rt.FsmVars.DigestMismatches + " resync requested " + rt.FsmVars.ResyncRequested +
                         " served " + rt.FsmVars.ResyncServed);
                    Line("T16 missing FSM samples (" + rt.FsmVars.MissingSamples.Count + "):");
                    foreach (var m in rt.FsmVars.MissingSamples) Line("  missing: " + m);
                    if (p[0] == "prep-host-savequit") { hostQuitArmed = true; break; }
                    Finish();
                    break;
                case "busy": busy.Add(uint.Parse(p[1])); break;
                case "goto":
                {
                    var pl = rt.Players.Local.Player;
                    if (pl != null) pl.transform.position = new Vector3(float.Parse(p[1]), float.Parse(p[2]), float.Parse(p[3]));
                    Line("INFO client moved next to the host for the audit");
                    break;
                }
                case "sweep":
                {
                    var sw = InteractionSweep.Build(rt, 0);
                    Line("client sweep: " + sw.Candidates + " interaction FSMs");
                    frames.Add(() =>
                    {
                        sw.Update(6);
                        if (!sw.Done) return true;
                        Line("SWEEP client " + sw.Summary());
                        sw.WriteLog("sweep_client.txt");
                        SendDev("sweep-done");
                        return false;
                    });
                    break;
                }
                case "sweep-done": clientSweepDone = true; break;
                case "client-drive": ClientDriveTests(); break;
                case "client-present": ClientPresentTest(); break;
                case "client-money": ClientMoneyTest(); break;
                case "client-hoist": ClientHoistTest(); break;
                case "expect-hoist":
                {
                    // p: baseId angle test
                    uint id = uint.Parse(p[1]); float want = float.Parse(p[2]);
                    HoistSync.Hoist h = null; foreach (var x in rt.Hoists.List) if (x.Base.Id == id) h = x;
                    if (h == null) { Fail(p[3], "no motor hoist " + id + " here"); break; }
                    float armX = h.Arm.localEulerAngles.x;
                    Check(p[3], Mathf.Abs(h.Angle.Value - want) < 0.05f && Mathf.Abs(Mathf.DeltaAngle(armX, want)) < 0.1f,
                          "angle here " + h.Angle.Value + " arm " + armX + " pumped " + want + " (applied " + rt.Hoists.Applied + ")");
                    break;
                }
                case "expect-hook":
                {
                    // p: objId path fsm index state bolts test
                    var pm = rt.Fsms.ResolveKey(p[1], p[2], p[3], p[4]);
                    if (pm == null) { Fail(p[7], "Hook FSM not found"); break; }
                    var bolts = pm.transform.Find("Hooks/Bolts");
                    bool bActive = bolts != null && bolts.gameObject.activeSelf;
                    Check(p[7], pm.ActiveStateName == p[5] && bActive.ToString() == p[6],
                          "here " + pm.ActiveStateName + " bolts " + bActive + ", host " + p[5] + " bolts " + p[6]);
                    break;
                }
                case "ride-seat": case "ride-trailer": case "ride-check": case "ride-end": OnRideDev(p); break;
                case "req-global":
                {
                    var gv = PlayMakerGlobals.Instance.Variables.FindFsmFloat(p[1]);
                    if (gv != null) SendDev("expect-global@" + p[1] + "@" + gv.Value.ToString("R") + "@" + p[2]);
                    break;
                }
                case "rejoin":
                    Line("leaving session to rejoin");
                    frames.Clear(); scheduled.Clear();
                    // T28: leave with "save & quit" from a known spot with known stats
                    {
                        var g = PlayMakerGlobals.Instance.Variables;
                        for (int i = 0; i < ResumeStatNames.Length; i++) { var v = g.FindFsmFloat(ResumeStatNames[i]); if (v != null) v.Value = ResumeStats[i]; }
                        var lp = rt.Players.Local.Player;
                        try { File.WriteAllText(ExpectFile, lp != null ? V(lp.transform.position) : "0\t0\t0"); }
                        catch (Exception e) { Fail("T28-resume", "cannot persist expectation: " + e.Message); }
                        Line("T28 save & quit at " + (lp != null ? lp.transform.position.ToString() : "?"));
                        rt.Saves.StartSaveQuit();
                        if (!rt.Saves.Busy) { Fail("T28-save-quit", "save & quit did not start"); rt.Net.End("devtest rejoin"); }
                    }
                    // the game process may restart on the way to the main menu: persist the test state
                    try
                    {
                        File.WriteAllText(Path.Combine(rt.SettingsDir, "devtest_part1.txt"), report.ToString());
                        File.WriteAllText(Path.Combine(rt.SettingsDir, "devtest.txt"), "client-rejoin");
                    }
                    catch (Exception e) { Fail("T22-rejoin", "cannot persist test state: " + e.Message); }
                    step = 10; stepAt = Now + 3f;
                    break;
                case "corrupt-var":
                {
                    var pm = rt.Fsms.ResolveKey(p[1], p[2], p[3], p[4]);
                    var fv = pm != null ? pm.FsmVariables.FindFsmFloat(p[5]) : null;
                    if (fv == null) { Fail("T15-fsm-heal", "cannot corrupt " + p[2] + " " + p[5]); break; }
                    fv.Value = -777f;
                    Line("T15 corrupted " + p[5] + " locally (digest must heal it)");
                    break;
                }
                case "expect-walking":
                {
                    RemotePlayer rp = null; foreach (var r in rt.Players.Remote.Values) rp = r;
                    if (rp == null || rp.Body == null) { Fail("T11-walk-anim", "no avatar body"); break; }
                    Check("T11-walk-anim", rp.Body.Speed > 0.5f, "avatar speed " + rp.Body.Speed.ToString("F2") + " m/s veh=" + rp.VehicleId + " recvAgo=" + (Time.realtimeSinceStartup - rp.LastRecv).ToString("F2") + " dt=" + Time.deltaTime.ToString("F3"));
                    Shot(rp, "avatar_walking_live.png", Vector3.right);
                    break;
                }
                case "expect-wheels":
                {
                    var car = rt.Vehicles.Get(uint.Parse(p[1]));
                    float want = float.Parse(p[2]);
                    string name = p.Length > 3 ? p[3] : "T12-wheel-spin";
                    // read after the sync's LateUpdate: the game's own scripts rewrite wheels during Update
                    // the host's value and ours are sampled at different frames: watch a moment (the host keeps pushing)
                    VehicleSync.DevDiag = true;
                    int tries = 0;
                    Action probe = null;
                    probe = () =>
                    {
                        float here = AvgWheelSpin(car);
                        bool ok = car != null && want > 0.5f && Mathf.Abs(here - want) < Mathf.Max(1f, want * 0.5f);
                        if (!ok && ++tries < 60) { lateOnce += probe; return; }
                        float recv = 0; if (car != null) foreach (var av in car.WheelAv) recv += Mathf.Abs(av);
                        Check(name, ok, "here=" + here.ToString("F2") + " host=" + want.ToString("F2") + " rad/s frames=" + tries +
                              (car != null ? " received=" + (car.WheelAv.Length > 0 ? recv / car.WheelAv.Length : 0).ToString("F2") +
                               " age=" + (Now - car.RecvAt).ToString("F2") + " owner=" + car.O.Owner + " cars=" + rt.Vehicles.CountWithId(car.O.Id) +
                               " alive=" + car.O.Alive + " last " + car.LastRecv : ""));
                    };
                    lateOnce += probe;
                    break;
                }
                case "expect-ai":
                {
                    int ok = 0, bad = 0, unbound = 0; var bads = new List<string>();
                    for (int i = 1; i + 3 < p.Length; i += 4)
                    {
                        uint id = uint.Parse(p[i]);
                        var want = new Vector3(float.Parse(p[i + 1]), float.Parse(p[i + 2]), float.Parse(p[i + 3]));
                        NetObj o;
                        if (!rt.Objs.ById.TryGetValue(id, out o) || !o.Alive) { unbound++; continue; }
                        float d = (o.Tr.position - want).magnitude;
                        if (d < 6f) ok++; else { bad++; bads.Add(o.Go.name + " " + d.ToString("F1") + "m"); }
                    }
                    Check("T13-ai-traffic", bad == 0 && ok > 0, "ok=" + ok + " off=" + bad + " unbound=" + unbound + " " + string.Join(", ", bads.ToArray()));
                    break;
                }
                case "expect-npc":
                {
                    var t = rt.Npcs.Find(p[1]);
                    if (t == null) { Fail("T14-npc", "not tracked here: " + p[1] + " (tracked " + rt.Npcs.Tracked + ")"); break; }
                    var want = new Vector3(float.Parse(p[2]), float.Parse(p[3]), float.Parse(p[4]));
                    float d = (t.position - want).magnitude;
                    Check("T14-npc", d < 1.5f && t.gameObject.activeInHierarchy.ToString() == p[5],
                          "distance " + d.ToString("F2") + " m active=" + t.gameObject.activeInHierarchy + " host=" + p[5] + " applied=" + rt.Npcs.Applied);
                    break;
                }
                case "expect-var":
                {
                    var pm = rt.Fsms.ResolveKey(p[1], p[2], p[3], p[4]);
                    if (pm == null) { Fail(p[7], "FSM not found " + p[2] + " <" + p[3] + ">"); break; }
                    var fv = pm.FsmVariables.FindFsmFloat(p[5]);
                    float want = float.Parse(p[6]);
                    Check(p[7], fv != null && Mathf.Abs(fv.Value - want) <= Mathf.Max(0.01f, Mathf.Abs(want) * 0.01f),
                          "here=" + (fv != null ? fv.Value.ToString("R") : "null") + " host=" + p[6] + " (" + p[5] + ")");
                    break;
                }
                case "expect-rpm":
                {
                    var car = rt.Vehicles.Get(uint.Parse(p[1]));
                    float want = float.Parse(p[2]);
                    if (car == null || car.Dt == null) { Fail("T10-remote-rpm", "car not found here"); break; }
                    lateOnce += () => Check("T10-remote-rpm", Mathf.Abs(car.Dt.rpm - want) < 50f, "here=" + car.Dt.rpm.ToString("F0") + " host=" + p[2] +
                          " received=" + rt.Vehicles.Received + " carRpm=" + car.Rpm + " age=" + (Now - car.RecvAt).ToString("F2") +
                          " owner=" + car.O.Owner + " me=" + rt.Net.LocalId + " dtEnabled=" + car.Dt.enabled);
                    break;
                }
                case "expect-detached":
                {
                    uint id = uint.Parse(p[1]);
                    var want = new Vector3(float.Parse(p[2]), float.Parse(p[3]), float.Parse(p[4]));
                    NetObj o;
                    if (!rt.Objs.ById.TryGetValue(id, out o) || !o.Alive) { Fail("T7-detached", "part " + id + " not bound here (unresolved " + rt.Objs.Unresolved + ")"); break; }
                    float d = (o.Tr.position - want).magnitude;
                    Check("T7-detached", o.Tr.parent == null && d < 0.3f,
                          "parent='" + ParentPath(o.Tr) + "' distance " + d.ToString("F3") + " m tag=" + o.Go.tag);
                    break;
                }
                case "expect-attached":
                {
                    uint id = uint.Parse(p[1]);
                    var want = new Vector3(float.Parse(p[3]), float.Parse(p[4]), float.Parse(p[5]));
                    NetObj o;
                    if (!rt.Objs.ById.TryGetValue(id, out o) || !o.Alive) { Fail("T7-attached", "part " + id + " not bound here"); break; }
                    var rb = o.Go.GetComponent<Rigidbody>();
                    string kin = rb != null ? (rb.isKinematic ? "kinematic" : "dynamic") : "none";
                    float d = (o.Tr.localPosition - want).magnitude;
                    string par = ParentPath(o.Tr);
                    Check("T7-attached", par == p[2] && d < 0.02f && kin == p[6],
                          "parent='" + par + "' local distance " + d.ToString("F3") + " rb=" + kin + " (host rb=" + p[6] + ")");
                    break;
                }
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
                    if (p.Length > 4)
                    {
                        RemotePlayer rp2 = null; foreach (var r in rt.Players.Remote.Values) rp2 = r;
                        float d2 = rp2 != null ? (rp2.Root.transform.position - want).magnitude : -1;
                        Check(p[4], rp2 != null && d2 < 1f, "distance " + d2.ToString("F2") + " m");
                        break;
                    }
                    RemotePlayer rp = null;
                    foreach (var r in rt.Players.Remote.Values) rp = r;
                    if (rp == null) { Fail("T5-avatar", "no remote avatar"); break; }
                    float d = (rp.Root.transform.position - want).magnitude;
                    Check("T5-avatar", d < 1.5f, "distance " + d.ToString("F2") + " m (vehicle " + rp.VehicleId + ", last packet " +
                          (Time.realtimeSinceStartup - rp.LastRecv).ToString("F2") + " s ago, avatar " + rp.Root.transform.position + " host " + want + ")");
                    Check("T5-avatar-model", rp.Body != null, PlayerModel.TemplateInfo);
                    Shot(rp, "avatar_front.png", Vector3.forward);
                    Shot(rp, "avatar_side.png", Vector3.right);
                    if (rp.Body != null)
                    {
                        // skinning updates once per frame: pose, then render on a later frame
                        var body = rp.Body;
                        After(0.5f, () => { holdPose = () => body.Pose(Mathf.PI / 2, 1f, 0f); });
                        After(1.0f, () => Shot(rp, "avatar_walk.png", Vector3.right));
                        After(1.2f, () => { holdPose = () => body.Pose(0, 0, 1f); });
                        After(1.7f, () => Shot(rp, "avatar_sit.png", Vector3.right));
                        After(1.9f, () => { holdPose = () => body.Pose(0, 0, 0); });
                        After(2.4f, () => Shot(rp, "avatar_stand.png", Vector3.forward));
                        After(2.6f, () => { holdPose = null; Line("INFO bones " + body.BoneReport); });
                    }
                    break;
                }
                case "expect-global":
                {
                    var v = PlayMakerGlobals.Instance.Variables.FindFsmFloat(p[1]);
                    float want = float.Parse(p[2]);
                    Check(p.Length > 3 ? p[3] : "T6-global-" + p[1], v != null && Mathf.Abs(v.Value - want) < 0.01f, "here=" + (v != null ? v.Value.ToString("R") : "null") + " host=" + p[2]);
                    break;
                }
                case "expect-fsm-or-gone":
                {
                    // p: objId path fsm index state test
                    var pm = rt.Fsms.ResolveKey(p[1], p[2], p[3], p[4]);
                    int got; rt.Fsms.ReceivedByKey.TryGetValue(p[1] + "\t" + p[2] + "\t" + p[3] + "\t" + p[4], out got);
                    Check(p[6] + "-received", got > 0, "events received for this FSM: " + got);
                    string here = pm != null && pm.gameObject.activeInHierarchy ? pm.ActiveStateName : "<gone>";
                    Check(p[6], here == p[5], "here=" + here + " client=" + p[5]);
                    break;
                }
                case "expect-money":
                {
                    // p: before clientNow test
                    float before = float.Parse(p[1]), client = float.Parse(p[2]);
                    float here = MoneyVar.Value;
                    Check(p[3], here > before + 0.5f && Mathf.Abs(here - client) < 0.01f, "before " + before + " host " + here + " client " + client +
                          " (deltas applied " + rt.Vars.MoneyDeltasApplied + ")");
                    break;
                }
                case "expect-fsm":
                {
                    var pm = rt.Fsms.ResolveKey(p[1], p[2], p[3], p[4]);
                    string fsmTest = p.Length > 6 ? p[6] : "T4-fsm";
                    if (pm == null) { Fail(fsmTest, "FSM not found: " + p[2] + " <" + p[3] + ">"); break; }
                    int got; rt.Fsms.ReceivedByKey.TryGetValue(p[1] + "\t" + p[2] + "\t" + p[3] + "\t" + p[4], out got);
                    Check(fsmTest + "-received", got > 0, "events received for this FSM: " + got);
                    Check(fsmTest, pm.ActiveStateName == p[5], "here=" + pm.ActiveStateName + " host=" + p[5] +
                          " (applied " + rt.Fsms.Applied + ", fallback " + rt.Fsms.Fallbacks + ")");
                    break;
                }
            }
        }
    }
}
