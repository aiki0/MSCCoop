using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCCoop.Sync;
using UnityEngine;

namespace MSCCoop.Dev
{
    /// <summary>
    /// Developer desync audit: both machines take a full snapshot of everything that should be shared
    /// (transforms + active/renderer/collider state under every world root, rigidbody poses, every
    /// PlayMaker FSM's state and variables, shared globals), the client sends its copy to the host and
    /// the host writes a diff report grouped by root and category ("audit_LABEL.txt").
    ///
    /// Per-machine things are left out: the local player / camera / GUI roots, remote avatars, FSMs
    /// that follow the local player (FsmVarSync.IsPerMachine), per-player globals. Values that change
    /// on their own during a 2 s window on the same machine (clocks, animations, moving traffic) are
    /// marked volatile and not compared.
    /// </summary>
    sealed class WorldAudit
    {
        readonly CoopRuntime rt;
        Session S { get { return rt.Net; } }
        static float Now { get { return Time.realtimeSinceStartup; } }
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public WorldAudit(CoopRuntime runtime) { rt = runtime; }

        /// <summary>Roots that only exist for / follow the local player.</summary>
        static readonly HashSet<string> SkipRoots = new HashSet<string>
        {
            "PLAYER", "GUI", "Systems", "MSCCoop", "DevShotCam",
            "LakeReflectionFPSCamera", // the local camera's water reflection
            "MasterAudio", "HOTween",  // sound emitters placed where a sound last played here / tween driver
            "RagDoll"                  // the local player's own fall / knock-out body
        };

        static bool SkipRoot(string n) { return SkipRoots.Contains(n) || n.StartsWith("CoopPlayer") || n.StartsWith("MSCLoader"); }

        // ============================================================ snapshot

        public static Dictionary<string, string> Take(CoopRuntime rt)
        {
            var d = new Dictionary<string, string>(80000);
            var roots = new List<Transform>();
            foreach (var tr in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (tr == null || tr.parent != null || tr.hideFlags != HideFlags.None || tr.gameObject.hideFlags != HideFlags.None) continue;
                if (SkipRoot(tr.name)) continue;
                // UI (mod loader menus, their element prefabs) is per machine
                if (tr is RectTransform || tr.GetComponent<Canvas>() != null) continue;
                roots.Add(tr);
            }
            // equal-named roots: order by position so both machines number them the same way
            roots.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.name, b.name);
                if (c != 0) return c;
                c = a.position.x.CompareTo(b.position.x);
                return c != 0 ? c : a.position.z.CompareTo(b.position.z);
            });
            var rootIdx = new Dictionary<string, int>();
            var sb = new StringBuilder(256);
            foreach (var r in roots)
            {
                int i; rootIdx.TryGetValue(r.name, out i); rootIdx[r.name] = i + 1;
                Walk(rt, r, r.name + (i > 0 ? "#" + i : ""), "", d, sb);
            }

            var g = PlayMakerGlobals.Instance.Variables;
            foreach (var v in g.FloatVariables) if (WorldVarSync.IsShared(v.Name)) d["G|" + v.Name] = "v=" + F(v.Value);
            foreach (var v in g.IntVariables) if (WorldVarSync.IsShared(v.Name)) d["G|" + v.Name] = "v=" + v.Value;
            foreach (var v in g.BoolVariables) if (WorldVarSync.IsShared(v.Name)) d["G|" + v.Name] = "v=" + (v.Value ? 1 : 0);
            foreach (var v in g.StringVariables) if (WorldVarSync.IsShared(v.Name)) d["G|" + v.Name] = "v=" + Clean(v.Value);
            return d;
        }

        static string F(float v) { return v.ToString("0.###", Inv); }
        static string Clean(string s) { return s == null ? "" : s.Replace(';', '_').Replace('\n', '_').Replace('\t', '_').Replace('=', '_'); }

        static void Walk(CoopRuntime rt, Transform t, string key, string parentKey, Dictionary<string, string> d, StringBuilder sb)
        {
            var go = t.gameObject;
            if (go.name.StartsWith("CoopPlayer")) return;
            var o = rt.Objs.Find(go);
            if (o != null) key = "@" + o.Id + ":" + go.name; // synced object: its id is the same everywhere
            sb.Length = 0;
            sb.Append("a=").Append(go.activeSelf ? 1 : 0);
            if (o != null)
            {
                var p = t.position; var q = t.rotation;
                sb.Append(";wp=").Append(F(p.x)).Append(',').Append(F(p.y)).Append(',').Append(F(p.z));
                sb.Append(";wr=").Append(F(q.x)).Append(',').Append(F(q.y)).Append(',').Append(F(q.z)).Append(',').Append(F(q.w));
                sb.Append(";par=").Append(Clean(parentKey));
            }
            else
            {
                var p = t.localPosition; var q = t.localRotation;
                sb.Append(";lp=").Append(F(p.x)).Append(',').Append(F(p.y)).Append(',').Append(F(p.z));
                sb.Append(";lr=").Append(F(q.x)).Append(',').Append(F(q.y)).Append(',').Append(F(q.z)).Append(',').Append(F(q.w));
                var rb = go.GetComponent<Rigidbody>();
                if (rb != null) sb.Append(";k=").Append(rb.isKinematic ? 1 : 0);
            }
            var rend = go.GetComponent<Renderer>();
            if (rend != null) sb.Append(";r=").Append(rend.enabled ? 1 : 0);
            var col = go.GetComponent<Collider>();
            if (col != null) sb.Append(";c=").Append(col.enabled ? 1 : 0);
            d["T|" + key] = sb.ToString();

            var fsms = go.GetComponents<PlayMakerFSM>();
            if (fsms.Length > 0)
            {
                var idx = new Dictionary<string, int>();
                foreach (var pm in fsms)
                {
                    if (pm == null) continue;
                    int i; idx.TryGetValue(pm.FsmName, out i); idx[pm.FsmName] = i + 1;
                    var parts = FsmVarSync.PartsOf(pm);
                    string extra = "";
                    if (parts.Kind == 1 || (parts.Kind == 2 && !parts.Analyzed)) extra = ";pm=1";
                    else if (parts.Kind == 2)
                    {
                        var lv = new List<string>(parts.Vars); var ls = new List<string>(parts.States);
                        extra = ";pm=2;lv=" + Clean(string.Join(",", lv.ToArray())) + ";ls=" + Clean(string.Join(",", ls.ToArray()));
                    }
                    d["F|" + key + "|" + Clean(pm.FsmName) + "#" + i] = FsmValue(pm, sb) + extra;
                }
            }

            int n = t.childCount;
            if (n == 0) return;
            var seen = new Dictionary<string, int>();
            for (int c = 0; c < n; c++)
            {
                var ch = t.GetChild(c);
                int k; seen.TryGetValue(ch.name, out k); seen[ch.name] = k + 1;
                Walk(rt, ch, key + "/" + ch.name + "#" + k, key, d, sb);
            }
        }

        static string FsmValue(PlayMakerFSM pm, StringBuilder sb)
        {
            sb.Length = 0;
            string st = pm.ActiveStateName ?? "";
            sb.Append("s=").Append(Clean(st));
            if (FsmSync.IsInputState(pm.Fsm.ActiveState)) sb.Append(";si=1");
            sb.Append(";en=").Append(pm.enabled ? 1 : 0);
            var v = pm.FsmVariables;
            foreach (var x in v.FloatVariables) sb.Append(";f.").Append(Clean(x.Name)).Append('=').Append(F(x.Value));
            foreach (var x in v.IntVariables) sb.Append(";i.").Append(Clean(x.Name)).Append('=').Append(x.Value);
            foreach (var x in v.BoolVariables) sb.Append(";b.").Append(Clean(x.Name)).Append('=').Append(x.Value ? 1 : 0);
            foreach (var x in v.StringVariables) sb.Append(";t.").Append(Clean(x.Name)).Append('=').Append(Clean(x.Value));
            foreach (var x in v.Vector3Variables)
            {
                var p = x.Value;
                sb.Append(";v.").Append(Clean(x.Name)).Append('=').Append(F(p.x)).Append(',').Append(F(p.y)).Append(',').Append(F(p.z));
            }
            foreach (var x in v.GameObjectVariables)
                sb.Append(";g.").Append(Clean(x.Name)).Append('=').Append(x.Value != null ? Clean(x.Value.name) : "null");
            return sb.ToString();
        }

        // ============================================================ comparison

        static Dictionary<string, string> Fields(string v)
        {
            var d = new Dictionary<string, string>();
            foreach (var part in v.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                d[part.Substring(0, eq)] = part.Substring(eq + 1);
            }
            return d;
        }

        static float[] Nums(string s)
        {
            var p = s.Split(',');
            var r = new float[p.Length];
            for (int i = 0; i < p.Length; i++)
                if (!float.TryParse(p[i], NumberStyles.Float, Inv, out r[i])) return null;
            return r;
        }

        /// <summary>Same value within the tolerance of its kind.</summary>
        static bool Same(string field, string a, string b)
        {
            if (a == b || a == "*" || b == "*") return true;
            if (field == "wp" || field == "lp" || field.StartsWith("v."))
            {
                var x = Nums(a); var y = Nums(b);
                if (x == null || y == null || x.Length != y.Length) return false;
                float d2 = 0; for (int i = 0; i < x.Length; i++) d2 += (x[i] - y[i]) * (x[i] - y[i]);
                return d2 < 0.05f * 0.05f;
            }
            if (field == "wr" || field == "lr")
            {
                var x = Nums(a); var y = Nums(b);
                if (x == null || y == null || x.Length != 4 || y.Length != 4) return false;
                float dot = Mathf.Abs(x[0] * y[0] + x[1] * y[1] + x[2] * y[2] + x[3] * y[3]);
                return dot > 0.999f; // ~5 degrees (3-decimal snapshot values)
            }
            if (field.StartsWith("t.") && FsmVarSync.IsMachinePath(a) && FsmVarSync.IsMachinePath(b)) return true; // install folders
            if (field.StartsWith("f."))
            {
                float x, y;
                if (!float.TryParse(a, NumberStyles.Float, Inv, out x) || !float.TryParse(b, NumberStyles.Float, Inv, out y)) return false;
                return Mathf.Abs(x - y) <= Mathf.Max(0.02f, Mathf.Abs(y) * 0.02f);
            }
            if (field == "v")
            {
                float x, y;
                if (float.TryParse(a, NumberStyles.Float, Inv, out x) && float.TryParse(b, NumberStyles.Float, Inv, out y))
                    return Mathf.Abs(x - y) <= Mathf.Max(0.02f, Mathf.Abs(y) * 0.02f);
            }
            return false;
        }

        /// <summary>Mark fields that changed between two snapshots of the same machine as volatile ("*").</summary>
        public static int MarkVolatile(Dictionary<string, string> first, Dictionary<string, string> second)
        {
            int n = 0;
            var keys = new List<string>(second.Keys);
            var sb = new StringBuilder(256);
            foreach (var k in keys)
            {
                string a;
                if (!first.TryGetValue(k, out a)) continue;
                string b = second[k];
                if (a == b) continue;
                var fa = Fields(a); var fb = Fields(b);
                bool changed = false;
                sb.Length = 0;
                foreach (var kv in fb)
                {
                    string av;
                    bool vol = !fa.TryGetValue(kv.Key, out av) || !Same(kv.Key, av, kv.Value);
                    if (vol) { changed = true; n++; }
                    if (sb.Length > 0) sb.Append(';');
                    sb.Append(kv.Key).Append('=').Append(vol ? "*" : kv.Value);
                }
                if (changed) second[k] = sb.ToString();
            }
            return n;
        }

        public static string Serialize(Dictionary<string, string> d)
        {
            var sb = new StringBuilder(d.Count * 80);
            foreach (var kv in d) sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
            return sb.ToString();
        }

        public static Dictionary<string, string> Parse(string s)
        {
            var d = new Dictionary<string, string>();
            foreach (var line in s.Split('\n'))
            {
                int tab = line.IndexOf('\t');
                if (tab > 0) d[line.Substring(0, tab)] = line.Substring(tab + 1);
            }
            return d;
        }

        // ============================================================ exceptions

        /// <summary>
        /// Differences that are correct by design (per machine). Matched on "key|field"; every entry
        /// is listed in the report under its reason, so nothing disappears silently.
        /// </summary>
        public static readonly List<KeyValuePair<System.Text.RegularExpressions.Regex, string>> Exceptions =
            new List<KeyValuePair<System.Text.RegularExpressions.Regex, string>>();

        static void Ex(string pattern, string reason)
        {
            Exceptions.Add(new KeyValuePair<System.Text.RegularExpressions.Regex, string>(
                new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant), reason));
        }

        static WorldAudit()
        {
            Ex(@"/skeleton#\d+/.*\|l[rp]$", "character bones: limbs animate per machine (bodies are placed by NpcSync / avatars / vehicle sync)");
            Ex(@"/(Tire|tire|TireFL|TireFR|TireRL|TireRR|bicycle_pedals|Driveshaft_end|start)#\d+\|lr$", "wheel / shaft roll angle: rolling phase is per machine, wheel speed is synced");
            Ex(@"(?i)/(driverdoors|doors?[lr]?)#\d+\|lr$", "hinged car door: simulated per machine on purpose (FsmSync.IsLocalDoor)");
            Ex(@"^[TF]\|HUMANS/", "NPC walker AI internals (targets, obstacle timers): their bodies are host-driven by NpcSync");
            Ex(@"/(LookTarget|TargetSelf|HeadTarget|LookAt|Target)#\d+(/[^|]*)?\|(lp|lr|f\.|v\.)", "NPC look-at / random targets: per machine idle animation");
            Ex(@"(RadioMast|CloudSystem|WaspHive|FlyingWasps|Speedometer#0/AdjustmentPivot|Tachometer#0/needle)", "ambient visual animation (blinking mast, clouds, wasps) / gauge needle lag");
            Ex(@"\|(f\.Wait|f\.Time|f\.Math|f\.Aggression)$", "random idle timers: each machine draws its own");
            Ex(@"^[TF]\|(@\d+:(BUS|FITTAN|AIboat\d*|KUSKI|AMIS\d*|KYLAJANI|POLICECAR\d*)[/|]|TRAFFIC/|NPC_CARS/|TargetSafe)",
               "AI vehicle driving logic runs on every machine; their pose, wheels, engine and FSM values follow the host (residual per-frame drift)");
            Ex(@"\|pm1:", "FSM follows the local player by design (LOD / distance / raycast by name, hinged car door): per machine");
            Ex(@"\|pm2:", "player-relative state or variable (distance / raycast / trigger / camera result) of a shared FSM: per machine");
        }

        static string ExceptionFor(string key, string field)
        {
            string probe = key + "|" + field;
            foreach (var e in Exceptions) if (e.Key.IsMatch(probe)) return e.Value;
            return null;
        }

        // ============================================================ diff

        public sealed class Result
        {
            public int Compared, HostOnly, ClientOnly, Diffs, Unexpected, Excepted;
            public string Path;
            public string Summary;
        }

        static string RootOf(string key)
        {
            int bar = key.IndexOf('|');
            string rest = bar >= 0 ? key.Substring(bar + 1) : key;
            if (rest.StartsWith("@"))
            {
                int colon = rest.IndexOf(':');
                int slash = rest.IndexOf('/');
                string name = colon > 0 ? rest.Substring(colon + 1, (slash > colon ? slash : rest.Length) - colon - 1) : rest;
                int pipe = name.IndexOf('|'); if (pipe >= 0) name = name.Substring(0, pipe);
                return "@" + name;
            }
            int end = rest.IndexOfAny(new[] { '/', '|' });
            string root = end >= 0 ? rest.Substring(0, end) : rest;
            int hash = root.IndexOf('#'); if (hash > 0) root = root.Substring(0, hash);
            return root;
        }

        static string Category(string key, string field)
        {
            char c = key[0];
            if (c == 'G') return "global";
            if (c == 'F')
            {
                int colon = field.IndexOf(':'); if (colon >= 0) field = field.Substring(colon + 1);
                if (field == "s") return "fsm-state";
                if (field == "en") return "fsm-enabled";
                return "fsm-var";
            }
            switch (field)
            {
                case "a": return "active";
                case "r": return "renderer";
                case "c": return "collider";
                case "k": return "kinematic";
                case "par": return "parent";
                case "wp": case "wr": return key.Contains("|@") ? "synced-object-pose" : "pose";
                case "lp": case "lr": return key.Contains("|@") && key.IndexOf('/') > 0 ? "child-of-synced-pose" : "local-pose";
            }
            return "other";
        }

        public static Result Diff(Dictionary<string, string> host, Dictionary<string, string> client, string label, string dir, string extraHeader)
        {
            var res = new Result();
            var lines = new List<KeyValuePair<string, string>>();   // (root, line) unexpected
            var except = new Dictionary<string, List<string>>();     // reason -> lines
            var byCat = new Dictionary<string, int>();
            var byRoot = new Dictionary<string, int>();
            var hostOnlyByRoot = new Dictionary<string, int>();
            var clientOnlyByRoot = new Dictionary<string, int>();
            int volatileSkipped = 0;

            Action<string, string, string> add = (key, field, text) =>
            {
                res.Diffs++;
                string reason = ExceptionFor(key, field);
                if (reason != null)
                {
                    res.Excepted++;
                    List<string> l; if (!except.TryGetValue(reason, out l)) except[reason] = l = new List<string>();
                    if (l.Count < 200) l.Add(text);
                    return;
                }
                res.Unexpected++;
                string cat = Category(key, field), root = RootOf(key);
                int c; byCat.TryGetValue(cat, out c); byCat[cat] = c + 1;
                byRoot.TryGetValue(root, out c); byRoot[root] = c + 1;
                lines.Add(new KeyValuePair<string, string>(root + "\u0001" + cat, text));
            };

            foreach (var kv in host)
            {
                string cv;
                if (!client.TryGetValue(kv.Key, out cv))
                {
                    res.HostOnly++;
                    string r = RootOf(kv.Key); int c; hostOnlyByRoot.TryGetValue(r, out c); hostOnlyByRoot[r] = c + 1;
                    add(kv.Key, "missing", kv.Key + "  ONLY ON HOST  " + Short(kv.Value));
                    continue;
                }
                res.Compared++;
                if (cv == kv.Value) continue;
                var fh = Fields(kv.Value); var fc = Fields(cv);
                bool bothInput = fh.ContainsKey("si") && fc.ContainsKey("si");
                string pmk; fh.TryGetValue("pm", out pmk);
                string lvs, lss; fh.TryGetValue("lv", out lvs); fh.TryGetValue("ls", out lss);
                var lv = new HashSet<string>((lvs ?? "").Split(','));
                var ls = new HashSet<string>((lss ?? "").Split(','));
                foreach (var f in fh)
                {
                    if (f.Key == "si" || f.Key == "pm" || f.Key == "lv" || f.Key == "ls") continue;
                    string other;
                    if (!fc.TryGetValue(f.Key, out other)) other = "(none)";
                    if (f.Value == "*" || other == "*") { if (f.Value != other) volatileSkipped++; continue; }
                    if (Same(f.Key, f.Value, other)) continue;
                    // both FSMs wait for the local player's hover / click: which one is per player
                    if (f.Key == "s" && bothInput) continue;
                    bool local = pmk == "1" ||
                                 (pmk == "2" && (f.Key == "s" ? ls.Contains(f.Value) || ls.Contains(other) : f.Key.Length > 2 && lv.Contains(f.Key.Substring(2))));
                    add(kv.Key, local ? "pm" + pmk + ":" + f.Key : f.Key, kv.Key + "  " + f.Key + ": host=" + f.Value + " client=" + other);
                }
            }
            foreach (var kv in client)
            {
                if (host.ContainsKey(kv.Key)) continue;
                res.ClientOnly++;
                string r = RootOf(kv.Key); int c; clientOnlyByRoot.TryGetValue(r, out c); clientOnlyByRoot[r] = c + 1;
                add(kv.Key, "missing", kv.Key + "  ONLY ON CLIENT  " + Short(kv.Value));
            }

            var sb = new StringBuilder(1 << 20);
            sb.AppendLine("MSCCoop world audit '" + label + "' " + DateTime.Now.ToString("o"));
            if (!string.IsNullOrEmpty(extraHeader)) sb.AppendLine(extraHeader);
            sb.AppendLine("entries host=" + host.Count + " client=" + client.Count + " compared=" + res.Compared +
                          " hostOnly=" + res.HostOnly + " clientOnly=" + res.ClientOnly + " volatileSkipped=" + volatileSkipped);
            sb.AppendLine("diffs=" + res.Diffs + " unexpected=" + res.Unexpected + " justifiedExceptions=" + res.Excepted);
            sb.AppendLine();
            sb.AppendLine("== unexpected by category");
            foreach (var kv in Sorted(byCat)) sb.AppendLine("  " + kv.Key + " " + kv.Value);
            sb.AppendLine("== unexpected by root");
            foreach (var kv in Sorted(byRoot)) sb.AppendLine("  " + kv.Key + " " + kv.Value);
            if (hostOnlyByRoot.Count > 0) { sb.AppendLine("== only on host, by root"); foreach (var kv in Sorted(hostOnlyByRoot)) sb.AppendLine("  " + kv.Key + " " + kv.Value); }
            if (clientOnlyByRoot.Count > 0) { sb.AppendLine("== only on client, by root"); foreach (var kv in Sorted(clientOnlyByRoot)) sb.AppendLine("  " + kv.Key + " " + kv.Value); }
            sb.AppendLine();
            sb.AppendLine("== unexpected details (root / category)");
            lines.Sort((a, b) => string.CompareOrdinal(a.Key + a.Value, b.Key + b.Value));
            string lastGroup = null;
            foreach (var l in lines)
            {
                if (l.Key != lastGroup) { lastGroup = l.Key; sb.AppendLine("[" + l.Key.Replace('\u0001', ' ') + "]"); }
                sb.AppendLine("  " + l.Value);
            }
            sb.AppendLine();
            sb.AppendLine("== justified exceptions");
            foreach (var kv in except)
            {
                sb.AppendLine("[" + kv.Key + "] " + kv.Value.Count + (kv.Value.Count >= 200 ? "+" : ""));
                foreach (var l in kv.Value) sb.AppendLine("  " + l);
            }

            res.Path = Path.Combine(dir, "audit_" + label + ".txt");
            try { File.WriteAllText(res.Path, sb.ToString()); } catch (Exception e) { Log.Error("audit write: " + e.Message); }
            var cats = new List<string>();
            foreach (var kv in Sorted(byCat)) cats.Add(kv.Key + "=" + kv.Value);
            res.Summary = "compared=" + res.Compared + " diffs=" + res.Diffs + " unexpected=" + res.Unexpected + " exceptions=" + res.Excepted +
                          " hostOnly=" + res.HostOnly + " clientOnly=" + res.ClientOnly + " [" + string.Join(" ", cats.ToArray()) + "]";
            return res;
        }

        static string Short(string v) { return v.Length > 160 ? v.Substring(0, 160) + "..." : v; }

        static List<KeyValuePair<string, int>> Sorted(Dictionary<string, int> d)
        {
            var l = new List<KeyValuePair<string, int>>(d);
            l.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
            return l;
        }

        // ============================================================ network flow

        const float VolatileWindow = 2f;
        const int ChunkSize = 16 * 1024;

        // capture (both sides)
        uint capToken; float capSecondAt = -1; Dictionary<string, string> capFirst;
        string capLabel;
        // host
        Action<Result> onDone;
        Dictionary<string, string> hostSnap;
        float deadline = -1;
        byte[] recv; int recvGot; uint recvToken;
        int hostVolatile, clientVolatile;
        // client upload
        byte[] upload; int uploadOffset; uint uploadToken;

        public bool Busy { get { return deadline > 0; } }

        /// <summary>Host: start an audit; the result arrives in <paramref name="done"/> (also on timeout, then Path is null).</summary>
        public void Begin(string label, Action<Result> done)
        {
            if (!S.IsHost) return;
            capToken++;
            capLabel = label; onDone = done; hostSnap = null; recv = null; recvGot = 0; recvToken = capToken;
            deadline = Now + 90f;
            var w = S.Begin(Msg.AuditReq); w.U32(capToken); w.Str(label);
            S.Broadcast(w, true);
            StartCapture();
            Log.Info("Audit '" + label + "' started");
        }

        void StartCapture()
        {
            capFirst = Take(rt);
            capSecondAt = Now + VolatileWindow;
        }

        public void OnReq(NetReader r)
        {
            capToken = r.U32(); capLabel = r.Str();
            Log.Info("Audit '" + capLabel + "' requested by host");
            StartCapture();
        }

        public void OnData(Peer from, NetReader r)
        {
            uint token = r.U32(); int total = (int)r.U32(); int offset = (int)r.U32(); int vol = (int)r.U32(); int len = r.U16();
            if (token != recvToken || deadline < 0) return;
            if (recv == null || recv.Length != total) { recv = new byte[total]; recvGot = 0; }
            if (offset < 0 || offset + len > total) return;
            Buffer.BlockCopy(r.Bytes(len), 0, recv, offset, len);
            recvGot += len;
            clientVolatile = vol;
        }

        public void Update()
        {
            if (capSecondAt > 0 && Now >= capSecondAt)
            {
                capSecondAt = -1;
                var second = Take(rt);
                int vol = MarkVolatile(capFirst, second);
                capFirst = null;
                if (S.IsHost) { hostSnap = second; hostVolatile = vol; }
                else
                {
                    upload = Encoding.UTF8.GetBytes(Serialize(second)); uploadOffset = 0; uploadToken = capToken;
                    clientVolatile = vol;
                    Log.Info("Audit snapshot " + second.Count + " entries, " + (upload.Length / 1024) + " KB, volatile fields " + vol);
                }
            }

            if (upload != null)
            {
                for (int k = 0; k < 4 && upload != null; k++)
                {
                    int len = Math.Min(ChunkSize, upload.Length - uploadOffset);
                    var w = S.Begin(Msg.AuditData);
                    w.U32(uploadToken); w.U32((uint)upload.Length); w.U32((uint)uploadOffset); w.U32((uint)clientVolatile); w.U16((ushort)len);
                    w.Bytes(upload, uploadOffset, len);
                    if (!S.Active || !S.Send(S.HostPeer, w, true)) break;
                    uploadOffset += len;
                    if (uploadOffset >= upload.Length) upload = null;
                }
            }

            if (deadline > 0 && S.IsHost)
            {
                bool complete = hostSnap != null && recv != null && recvGot >= recv.Length;
                if (complete)
                {
                    deadline = -1;
                    var client = Parse(Encoding.UTF8.GetString(recv));
                    recv = null;
                    var res = Diff(hostSnap, client, capLabel, rt.SettingsDir,
                                   "volatile fields host=" + hostVolatile + " client=" + clientVolatile);
                    hostSnap = null;
                    Log.Info("Audit '" + capLabel + "': " + res.Summary + " -> " + res.Path);
                    var cb = onDone; onDone = null;
                    if (cb != null) cb(res);
                }
                else if (Now > deadline)
                {
                    deadline = -1;
                    Log.Warn("Audit '" + capLabel + "' timed out (client data " + recvGot + "/" + (recv != null ? recv.Length : -1) + ")");
                    var cb = onDone; onDone = null;
                    if (cb != null) cb(new Result { Summary = "timeout (client data " + recvGot + "/" + (recv != null ? recv.Length : -1) + ")" });
                }
            }
        }

        public void Reset() { deadline = -1; capSecondAt = -1; upload = null; recv = null; hostSnap = null; capFirst = null; onDone = null; }
    }
}
