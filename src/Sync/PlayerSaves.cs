using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using Newtonsoft.Json;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>One player's resumable state. The host keeps these in players.json, keyed by SteamID.</summary>
    sealed class PlayerSnapshot
    {
        public string Name = "";
        public string SavedAt = "";
        public float[] Pos = new float[3];   // PLAYER root, world space
        public float Yaw;
        public string Vehicle = "";          // vehicle GameObject name, "" = on foot
        public string Mode = "";             // "" on foot, "drive", "seat", "stand"
        public float[] Local = new float[3]; // PLAYER root in the vehicle's local space
        public Dictionary<string, float> Stats = new Dictionary<string, float>();

        public static float[] A(Vector3 v) { return new[] { v.x, v.y, v.z }; }
        public static Vector3 V(float[] a) { return a != null && a.Length == 3 ? new Vector3(a[0], a[1], a[2]) : Vector3.zero; }

        public void Write(NetWriter w)
        {
            w.Vec3(V(Pos)); w.F32(Yaw); w.Str(Vehicle ?? ""); w.Str(Mode ?? ""); w.Vec3(V(Local));
            w.U8((byte)Stats.Count);
            foreach (var kv in Stats) { w.Str(kv.Key); w.F32(kv.Value); }
        }

        public static PlayerSnapshot Read(NetReader r)
        {
            var s = new PlayerSnapshot();
            s.Pos = A(r.Vec3()); s.Yaw = r.F32(); s.Vehicle = r.Str(); s.Mode = r.Str(); s.Local = A(r.Vec3());
            int n = r.U8();
            for (int i = 0; i < n; i++) { string k = r.Str(); s.Stats[k] = r.F32(); }
            return s;
        }
    }

    /// <summary>
    /// "Tallenna ja lopeta" + resume on rejoin. Clients report their state (position, vehicle/seat,
    /// per-player stats) to the host every few seconds and when they leave; the host stores it in
    /// players.json next to the coop log. A rejoining SteamID gets its state back after the initial sync.
    /// The host's own state is in the game's real save, which the host's save & quit runs.
    /// </summary>
    sealed class PlayerSaves
    {
        /// <summary>Per-player globals worth resuming (money etc. stay the host's shared values).</summary>
        public static readonly string[] StatNames =
        {
            "PlayerHunger", "PlayerThirst", "PlayerFatigue", "PlayerStress", "PlayerUrine",
            "PlayerDirtiness", "PlayerDrunk", "PlayerBurns", "PlayerAllergy"
        };
        const float PeriodicInterval = 5f;
        const float QuitTimeout = 4f;

        enum ReportReason : byte { Periodic = 0, Leaving = 1, HostSaving = 2 }
        enum QuitStage { None, HostCollect, ClientWaitAck }

        readonly CoopRuntime rt;
        Session Net { get { return rt.Net; } }
        static float Now { get { return Time.realtimeSinceStartup; } }

        // host
        Dictionary<string, PlayerSnapshot> store;
        bool dirty;
        // client
        bool restoreReceived;
        PlayerSnapshot pendingRestore;
        float restoreAt, nextReport;
        public bool RestoreApplied;
        public string RestoreInfo = "";
        // save & quit
        QuitStage quit;
        float quitDeadline;
        readonly HashSet<ulong> waitingFor = new HashSet<ulong>();
        public bool Busy { get { return quit != QuitStage.None; } }
        /// <summary>UTC time the host last started the game's own save (devtest checks file times against it).</summary>
        public DateTime GameSaveStartedUtc = DateTime.MinValue;

        Transform pauseMenu;

        public PlayerSaves(CoopRuntime runtime) { rt = runtime; }

        public string FilePath { get { return Path.Combine(rt.SettingsDir, "players.json"); } }

        /// <summary>Session over or level changed: forget per-session client state, keep the store on disk.</summary>
        public void Reset()
        {
            if (dirty) Flush();
            store = null;
            restoreReceived = false; pendingRestore = null; RestoreApplied = false;
            quit = QuitStage.None; waitingFor.Clear();
            pauseMenu = null;
        }

        // ============================================================ store (host)

        Dictionary<string, PlayerSnapshot> Store
        {
            get
            {
                if (store != null) return store;
                store = new Dictionary<string, PlayerSnapshot>();
                try
                {
                    if (File.Exists(FilePath))
                        store = JsonConvert.DeserializeObject<Dictionary<string, PlayerSnapshot>>(File.ReadAllText(FilePath)) ?? store;
                }
                catch (Exception e) { Log.Warn("players.json unreadable, starting empty: " + e.Message); }
                return store;
            }
        }

        public void Flush()
        {
            try
            {
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(Store, Formatting.Indented));
                dirty = false;
                Log.Info("players.json written (" + Store.Count + " players)");
            }
            catch (Exception e) { Log.Error("players.json write failed: " + e.Message); }
        }

        public PlayerSnapshot Stored(ulong id)
        {
            PlayerSnapshot s;
            return Store.TryGetValue(id.ToString(), out s) ? s : null;
        }

        // ============================================================ capture / apply (local player)

        public PlayerSnapshot Capture()
        {
            var lp = rt.Players.Local;
            var s = new PlayerSnapshot();
            if (lp.Player == null) return s;
            var tr = lp.Player.transform;
            s.Pos = PlayerSnapshot.A(tr.position);
            s.Yaw = tr.eulerAngles.y;
            var g = PlayMakerGlobals.Instance.Variables;
            foreach (var n in StatNames)
            {
                var v = g.FindFsmFloat(n);
                if (v != null) s.Stats[n] = v.Value;
            }
            var ride = rt.Ride;
            if (ride != null && ride.Active && ride.Vehicle.Alive)
            {
                s.Vehicle = ride.Vehicle.Go.name; s.Mode = ride.Seated ? "seat" : "stand";
                s.Local = PlayerSnapshot.A(ride.LocalPos);
                return s;
            }
            var veh = lp.CurrentVehicle(rt.Objs);
            if (veh != null && veh.Alive)
            {
                s.Vehicle = veh.Go.name; s.Mode = "drive";
                s.Local = PlayerSnapshot.A(veh.Tr.InverseTransformPoint(tr.position));
            }
            return s;
        }

        NetObj FindVehicle(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var o in rt.Objs.ById.Values)
                if (o.Kind == ObjKind.Vehicle && o.Alive && o.Go.name == name) return o;
            return null;
        }

        /// <summary>Highest solid surface below <paramref name="from"/> within <paramref name="dist"/>, ignoring the player and <paramref name="skip"/>.</summary>
        static bool GroundBelow(Vector3 from, float dist, Transform player, Transform skip, out float y)
        {
            y = 0; bool found = false;
            foreach (var h in Physics.RaycastAll(from, Vector3.down, dist))
            {
                if (h.collider == null || h.collider.isTrigger) continue;
                var root = h.collider.transform.root;
                if (root == player || (skip != null && root == skip)) continue;
                if (!found || h.point.y > y) { y = h.point.y; found = true; }
            }
            return found;
        }

        void Apply(PlayerSnapshot s)
        {
            var pl = rt.Players.Local.Player;
            if (pl == null) { RestoreInfo = "no PLAYER"; return; }
            var g = PlayMakerGlobals.Instance.Variables;
            foreach (var kv in s.Stats)
            {
                var v = g.FindFsmFloat(kv.Key);
                if (v != null && Array.IndexOf(StatNames, kv.Key) >= 0) v.Value = kv.Value;
            }

            var tr = pl.transform;
            // how high the PLAYER root stands above the ground right now (spawned, grounded)
            float feet = 1.2f, gy;
            if (GroundBelow(tr.position + Vector3.up * 0.5f, 5f, tr.root, null, out gy)) feet = Mathf.Clamp(tr.position.y - gy, 0.3f, 2f);

            Vector3 target = PlayerSnapshot.V(s.Pos);
            Transform skip = null;
            var veh = FindVehicle(s.Vehicle);
            string how = "on foot";
            if (veh != null && (s.Mode == "seat" || s.Mode == "stand") && rt.Ride != null)
            {
                // passenger seat / trailer deck: back on the same spot of the same vehicle
                rt.Ride.StartAt(veh, s.Mode == "seat", PlayerSnapshot.V(s.Local));
                RestoreInfo = s.Mode + " on " + veh.Go.name + " local " + PlayerSnapshot.V(s.Local);
                Log.Info("Resumed player state: " + RestoreInfo + ", " + s.Stats.Count + " stats");
                return;
            }
            else if (veh != null)
            {
                // the driver's seat is the game's own drive mode: step out by the driver's door
                target = veh.Tr.TransformPoint(PlayerSnapshot.V(s.Local)) - veh.Tr.right * 1.6f;
                skip = veh.Tr.root; how = "beside " + veh.Go.name + " (driver)";
            }
            else if (!string.IsNullOrEmpty(s.Vehicle)) how = "on foot (" + s.Vehicle + " not found)";

            // safely grounded: the surface just below the stored spot, else the terrain from high above
            if (GroundBelow(target + Vector3.up * 1.0f, 4f, tr.root, skip, out gy)) target.y = Mathf.Max(target.y, gy + feet * 0.9f);
            else if (GroundBelow(new Vector3(target.x, target.y + 400f, target.z), 1000f, tr.root, skip, out gy)) target.y = gy + feet;

            tr.position = target;
            tr.rotation = Quaternion.Euler(0, s.Yaw, 0);
            RestoreInfo = how + " at " + target;
            Log.Info("Resumed player state: " + RestoreInfo + ", " + s.Stats.Count + " stats");
        }

        // ============================================================ per frame

        public void Update()
        {
            if (Net.IsClient && rt.InGame && rt.Phase == ClientPhase.Playing)
            {
                if (pendingRestore != null && Now >= restoreAt && rt.Players.Local.Valid)
                {
                    var s = pendingRestore; pendingRestore = null;
                    Apply(s);
                    RestoreApplied = true;
                    nextReport = Now + 1f;
                }
                // periodic "last known state" only after the host told us what to resume (or that nothing is stored)
                if (restoreReceived && pendingRestore == null && quit == QuitStage.None && Now >= nextReport)
                {
                    nextReport = Now + PeriodicInterval;
                    Report(ReportReason.Periodic);
                }
            }

            if (quit == QuitStage.HostCollect && (waitingFor.Count == 0 || Now >= quitDeadline)) HostFinishSaveQuit();
            else if (quit == QuitStage.ClientWaitAck && Now >= quitDeadline) ClientLeave();
        }

        void Report(ReportReason reason)
        {
            var w = Net.Begin(Msg.PlayerSave);
            w.U8((byte)reason);
            Capture().Write(w);
            Net.SendToHost(w, true);
        }

        // ============================================================ save & quit

        public bool PauseMenuOpen
        {
            get
            {
                if (pauseMenu == null)
                {
                    var sys = GameObject.Find("Systems");
                    if (sys != null) pauseMenu = sys.transform.Find("OptionsMenu");
                }
                return pauseMenu != null && pauseMenu.gameObject.activeInHierarchy;
            }
        }

        void ClosePauseMenu()
        {
            if (PauseMenuOpen) pauseMenu.gameObject.SetActive(false);
            Time.timeScale = 1f; // the save FSM waits in game time
        }

        /// <summary>The "Tallenna ja lopeta" button (host or client).</summary>
        public void StartSaveQuit()
        {
            if (quit != QuitStage.None || !rt.InGame) return;
            if (Net.IsHost)
            {
                if (GameSave.Find() == null) { Net.Status = "Pelin tallennusta ei löytynyt - ei tallennettu."; Log.Error(Net.Status); return; }
                ClosePauseMenu();
                waitingFor.Clear();
                foreach (var p in Net.Peers.Values) if (p.Ready) waitingFor.Add(p.Id.m_SteamID);
                var w = Net.Begin(Msg.SaveQuit); w.U8(0);
                Net.Broadcast(w, true);
                quit = QuitStage.HostCollect; quitDeadline = Now + QuitTimeout;
                Net.Status = "Tallennetaan...";
                Log.Info("Save & quit: collecting " + waitingFor.Count + " player states");
            }
            else if (Net.IsClient && rt.Phase == ClientPhase.Playing)
            {
                ClosePauseMenu();
                Report(ReportReason.Leaving);
                quit = QuitStage.ClientWaitAck; quitDeadline = Now + QuitTimeout;
                Net.Status = "Tallennetaan sijaintisi hostille...";
            }
        }

        void HostFinishSaveQuit()
        {
            quit = QuitStage.None;
            if (waitingFor.Count > 0) Log.Warn("Save & quit: " + waitingFor.Count + " players did not answer, using their last known state");
            Flush();
            var w = Net.Begin(Msg.SaveQuit); w.U8(1);
            Net.Broadcast(w, true);
            Net.End("Tallensit ja lopetit.");
            GameSaveStartedUtc = DateTime.UtcNow;
            if (!GameSave.Run(rt)) { Net.Status = "Pelin tallennus epäonnistui."; Log.Error(Net.Status); }
        }

        void ClientLeave()
        {
            quit = QuitStage.None;
            Net.End("Tallensit ja lopetit. Host jatkaa samasta kohdasta kun liityt uudelleen.");
        }

        // ============================================================ messages

        /// <summary>Host: a client's state report.</summary>
        public void OnPlayerSave(Peer from, NetReader r)
        {
            var reason = (ReportReason)r.U8();
            var s = PlayerSnapshot.Read(r);
            s.Name = from.Name;
            s.SavedAt = DateTime.Now.ToString("o");
            Store[from.Id.m_SteamID.ToString()] = s;
            dirty = true;
            if (reason == ReportReason.Periodic) return;
            Flush();
            if (reason == ReportReason.Leaving)
            {
                Net.Send(from, Net.Begin(Msg.PlayerSaveAck), true);
                Log.Info(from.Name + " saved and is leaving");
            }
            else waitingFor.Remove(from.Id.m_SteamID);
        }

        /// <summary>Host: a client finished its initial sync; tell it what to resume (always answered).</summary>
        public void OnPeerReady(Peer p)
        {
            var s = Stored(p.Id.m_SteamID);
            var w = Net.Begin(Msg.PlayerRestore);
            w.Bool(s != null);
            if (s != null) s.Write(w);
            Net.Send(p, w, true);
            if (s != null) Log.Info("Sending stored state to " + p.Name + " (saved " + s.SavedAt + ")");
        }

        /// <summary>Host: a client left or timed out - its last report becomes the stored state.</summary>
        public void OnPeerLost(Peer p)
        {
            waitingFor.Remove(p.Id.m_SteamID);
            if (dirty) Flush();
        }

        public void OnPlayerRestore(NetReader r)
        {
            restoreReceived = true;
            if (!r.Bool()) return;
            pendingRestore = PlayerSnapshot.Read(r);
            restoreAt = Now + 0.5f; // let the bound world settle for a moment
        }

        public void OnSaveQuit(NetReader r)
        {
            if (r.U8() == 0)
            {
                Report(ReportReason.HostSaving);
                Net.Status = "Host tallentaa...";
            }
            else
            {
                Time.timeScale = 1f;
                Net.End("Host tallensi ja lopetti.");
            }
        }

        public void OnSaveAck() { if (quit == QuitStage.ClientWaitAck) ClientLeave(); }
    }

    /// <summary>Runs the game's own save: the SAVEGAME button FSM (toilets/bed) from its click onwards.</summary>
    static class GameSave
    {
        const string FirstState = "Mute audio"; // CLICK -> Mute audio -> Save -> Save all (SAVEGAME event) -> Wait 2 -> Load menu

        public static PlayMakerFSM Find()
        {
            PlayMakerFSM best = null;
            foreach (var pm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
            {
                if (pm == null || pm.hideFlags != HideFlags.None || pm.gameObject.name != "SAVEGAME" || pm.FsmName != "Button") continue;
                if (pm.transform.root.gameObject.hideFlags != HideFlags.None || pm.Fsm.GetState(FirstState) == null) continue;
                if (best == null || (pm.gameObject.activeInHierarchy && !best.gameObject.activeInHierarchy)) best = pm;
            }
            return best;
        }

        public static bool Run(MonoBehaviour host)
        {
            var pm = Find();
            if (pm == null) return false;
            Log.Info("Running the game's save via " + ObjectSync.PathOf(pm.transform));
            if (!pm.gameObject.activeInHierarchy)
            {
                // the level is unloaded right after, so moving the button out of its LOD parent is harmless
                pm.transform.SetParent(null, true);
                pm.gameObject.SetActive(true);
            }
            pm.enabled = true;
            host.StartCoroutine(Start(pm));
            return true;
        }

        static System.Collections.IEnumerator Start(PlayMakerFSM pm)
        {
            yield return null; // a just-activated FSM enters its start state first
            yield return null;
            if (pm == null || !FsmSync.ForceState(pm.Fsm, FirstState)) Log.Error("Game save: cannot enter '" + FirstState + "'");
        }
    }
}
