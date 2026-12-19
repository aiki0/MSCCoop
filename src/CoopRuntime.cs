using System;
using System.Collections.Generic;
using MSCCoop.Net;
using MSCCoop.Sync;
using UnityEngine;

namespace MSCCoop
{
    enum ClientPhase { None, Handshake, Download, Loading, Syncing, Playing }

    /// <summary>Persistent (DontDestroyOnLoad) driver: owns the session and all sync systems.</summary>
    sealed class CoopRuntime : MonoBehaviour
    {
        public static CoopRuntime I;
        public const string ModVersion = "0.6.0";

        public Session Net;
        public ObjectSync Objs;
        public Players Players;
        public FsmSync Fsms;
        public WorldVarSync Vars;
        public FsmVarSync FsmVars;
        public HoistSync Hoists;
        public VehicleSync Vehicles;
        public NpcSync Npcs;
        public Ride Ride;
        public PlayerSaves Saves;
        public Dev.DevTest Test;
        public Dev.WorldAudit Audit;
        public string SettingsDir;
        public ClientPhase Phase;

        bool inGame;
        bool worldInitDone;
        float worldReadyAt = -1;
        NetObj lastHeld, lastVehicle;

        // client download
        byte[] download; uint downloadCrc; int downloadReceived;

        // host uploads
        sealed class Upload { public Peer To; public byte[] Data; public int Offset; }
        readonly List<Upload> uploads = new List<Upload>();

        public bool ShowGui = true;
        public bool WreckMpLoaded;

        static float Now { get { return Time.realtimeSinceStartup; } }
        public bool InGame { get { return inGame && worldInitDone; } }

        void Awake()
        {
            I = this;
            DontDestroyOnLoad(gameObject);
            Net = new Session();
            Objs = new ObjectSync(Net);
            Players = new Players(Net);
            Fsms = new FsmSync(Net, Objs);
            Vars = new WorldVarSync(Net);
            FsmVars = new FsmVarSync(Net, Objs, Fsms);
            Hoists = new HoistSync(Net, Objs);
            Vehicles = new VehicleSync(Net, Objs);
            Npcs = new NpcSync(Net);
            Ride = new Ride(Players.Local, Objs);
            Saves = new PlayerSaves(this);
            Audit = new Dev.WorldAudit(this);
            FsmSync.Install();
            VehicleSync.Install();

            Net.CanAcceptJoinRequest = lobby => Application.loadedLevelName == "MainMenu";
            Net.OnJoinedLobby = SendHello;
            Net.OnMessage = Dispatch;
            Net.OnPeerLost = PeerLost;
            Net.OnSessionEnded = SessionEnded;
            Net.SuppressHostTimeout = () => Phase == ClientPhase.Download || Phase == ClientPhase.Loading || Phase == ClientPhase.Syncing;
            if (!Net.Init()) Net.Status = "Steam ei käytettävissä - moninpeli pois päältä.";

            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (a.GetName().Name.StartsWith("WreckMP", StringComparison.OrdinalIgnoreCase) &&
                    !a.GetName().Name.EndsWith("Preloader", StringComparison.OrdinalIgnoreCase))
                    WreckMpLoaded = true;
            if (WreckMpLoaded) Log.Warn("WreckMP is loaded - run only one multiplayer mod at a time.");

            SaveSync.RestoreIfPending();
        }

        /// <summary>Called by the mod right after SettingsDir is known (Awake runs before that).</summary>
        public void AfterSetup()
        {
            Test = Dev.DevTest.TryCreate(this);
        }

        // ============================================================ level flow

        void OnLevelWasLoaded(int level)
        {
            string name = Application.loadedLevelName;
            Log.Info("Level loaded: " + name);
            PlayerModel.ResetTemplate();
            if (name != "MainMenu") return;

            inGame = false; worldInitDone = false;
            lastHeld = lastVehicle = null;
            Ride.Reset();
            Objs.Reset();
            Players.Clear();
            Fsms.Reset();
            FsmVars.Reset();
            Hoists.Reset();
            Vehicles.Reset();
            Npcs.Reset();
            Audit.Reset();
            if (Net.Active) Net.End("Palattiin päävalikkoon.");
            Saves.Reset();
            SaveSync.RestoreIfPending();
            if (Net.PendingLobby.IsValid()) Net.RequestJoin(Net.PendingLobby);
        }

        /// <summary>Called from MSCLoader PostLoad (GAME scene fully loaded).</summary>
        public void OnGameLoaded()
        {
            inGame = true;
            worldInitDone = false;
            ShowGui = false; // mouse-look needs a locked cursor; F8 opens the menu
            worldReadyAt = Now + 3f; // let FSMs finish their load states before we index the world
        }

        void InitWorld()
        {
            worldInitDone = true;
            Players.Local.ResetVehicleCache();
            Players.Local.Find();
            Objs.OnWorldLoaded();
            Objs.LocalPlayer = Players.Local.Player != null ? Players.Local.Player.transform : null;
            Fsms.Reset();
            Vars.OnWorldLoaded();
            FsmVars.Reset();
            Hoists.Reset();
            Vehicles.OnWorldLoaded();
            Npcs.Reset();
            if (Net.IsClient)
            {
                Phase = ClientPhase.Syncing;
                Net.Status = "Synkronoidaan maailmaa...";
                Net.SendToHost(Net.Begin(Msg.Ready), true);
            }
        }

        // ============================================================ update

        void Update()
        {
            if (Test != null) Dev.BackgroundWindow.Guard();
            Guard("net", () => Net.Update());
            Guard("init", () => { if (inGame && !worldInitDone && Now >= worldReadyAt) InitWorld(); });

            if (InGame)
            {
                NetObj held = null, vehicle = null;
                Guard("local", () =>
                {
                    held = Objs.Find(Players.Local.Held);
                    vehicle = Players.Local.CurrentVehicle(Objs);
                });
                bool synced = Net.IsHost || (Net.IsClient && Phase == ClientPhase.Playing);
                Fsms.Ready = synced;
                if (synced) Guard("vars", Vars.Update);
                if (synced) Guard("money", Vars.TrackMoney);
                if (synced) Guard("fsmvars", FsmVars.Update);
                if (synced) Guard("hoists", Hoists.Update);
                if (synced) Guard("vehicles", Vehicles.Update);
                if (synced) Guard("npcs", Npcs.Update);
                if (synced)
                {
                    Guard("objects", () =>
                    {
                        TrackLocalInteraction(held, ref lastHeld);
                        TrackLocalInteraction(vehicle, ref lastVehicle);
                        Objs.Update(held, vehicle);
                    });
                }
                Guard("ride", () => Ride.Update(vehicle, Net.Active && synced, ShowGui));
                // a passenger is reported like a driver (head relative to the vehicle), but never claims it
                Guard("players", () => Players.Update(Objs, Ride.Active ? Ride.Vehicle : vehicle));
                Guard("saves", Saves.Update);
                if (synced) Guard("audit", Audit.Update);
            }

            if (Test != null) Guard("devtest", Test.Update);
            Guard("uploads", PumpUploads);
            Guard("flush", () => { if (Net.Active) Net.FlushBatches(); });

            if (Input.GetKeyDown(KeyCode.F8))
            {
                ShowGui = !ShowGui;
                if (InGame && !ShowGui)
                {
                    Cursor.lockState = CursorLockMode.Locked;
                    Cursor.visible = false;
                }
            }
            if (ShowGui && InGame)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
        }

        readonly Dictionary<string, float> lastErrorAt = new Dictionary<string, float>();

        /// <summary>Isolate subsystems so one failing system can't stop the others; rate-limit error spam.</summary>
        void Guard(string what, Action a)
        {
            try { a(); }
            catch (Exception e)
            {
                float t;
                if (lastErrorAt.TryGetValue(what, out t) && Now - t < 5f) return;
                lastErrorAt[what] = Now;
                Log.Error(what + ": " + e);
            }
        }

        /// <summary>Picking up / entering a vehicle locks ownership; letting go releases the lock.</summary>
        void TrackLocalInteraction(NetObj current, ref NetObj last)
        {
            if (current == last) return;
            if (last != null) Objs.ReleaseLock(last);
            if (current != null) Objs.Claim(current, true);
            last = current;
        }

        // ============================================================ session callbacks

        void SendHello()
        {
            Phase = ClientPhase.Handshake;
            var w = Net.Begin(Msg.Hello);
            w.U16(Protocol.Version); w.Str(ModVersion); w.Str(Net.LocalName);
            Net.SendToHost(w, true);
        }

        void PeerLost(Peer p)
        {
            uploads.RemoveAll(u => u.To == p);
            Players.Remove(p.Id.m_SteamID);
            if (!Net.IsHost) return;
            Saves.OnPeerLost(p);
            Objs.ReclaimFrom(p.Id.m_SteamID);
            var w = Net.Begin(Msg.PeerInfo);
            w.U64(p.Id.m_SteamID); w.Str(p.Name); w.Bool(false);
            Net.Broadcast(w, true);
        }

        void SessionEnded(string reason)
        {
            var phase = Phase;
            Phase = ClientPhase.None;
            uploads.Clear();
            download = null;
            Players.Clear();
            Saves.Reset();
            lastHeld = lastVehicle = null;
            bool inHostWorld = phase == ClientPhase.Loading || phase == ClientPhase.Syncing || phase == ClientPhase.Playing;
            if (inHostWorld)
            {
                // The loaded (or loading) world is the host's. Leave it; our own save is restored
                // in OnLevelWasLoaded(MainMenu), never while the host world is still running.
                Objs.Reset();
                inGame = false; worldInitDone = false;
                Application.LoadLevel("MainMenu");
                return;
            }
            Objs.TakeEverythingBack();
            if (Application.loadedLevelName == "MainMenu") SaveSync.RestoreIfPending();
        }

        // ============================================================ dispatch

        void Dispatch(Peer from, Msg type, NetReader r)
        {
            if (Net.IsHost) DispatchHost(from, type, r);
            else DispatchClient(from, type, r);
        }

        void DispatchHost(Peer from, Msg type, NetReader r)
        {
            switch (type)
            {
                case Msg.Hello:
                {
                    if (from.Welcomed) return; // duplicate Hello: don't resend the save
                    ushort proto = r.U16(); string ver = r.Str(); from.Name = r.Str();
                    string reject = null;
                    if (proto != Protocol.Version) reject = "Protokollaversio eroaa (host " + Protocol.Version + ", sinä " + proto + ")";
                    else if (!InGame) reject = "Host ei ole vielä pelissä. Yritä hetken päästä uudelleen.";
                    else if (Net.Peers.Count > Protocol.MaxPlayers - 1) reject = "Peli on täynnä.";
                    if (reject != null)
                    {
                        var rw = Net.Begin(Msg.Reject); rw.Str(reject);
                        Net.Send(from, rw, true);
                        Log.Info("Rejected " + from.Name + ": " + reject);
                        Net.ForgetPeer(from.Id.m_SteamID); // don't count towards the player limit
                        return;
                    }
                    from.Welcomed = true;
                    var w = Net.Begin(Msg.Welcome); w.Str(Net.LocalName);
                    Net.Send(from, w, true);
                    byte[] save = SaveSync.Pack();
                    var b = Net.Begin(Msg.SaveBegin); b.U32((uint)save.Length); b.U32(SaveSync.Crc32(save));
                    Net.Send(from, b, true);
                    uploads.Add(new Upload { To = from, Data = save });
                    Log.Info(from.Name + " (mod " + ver + ") joining, sending save " + save.Length + " bytes");
                    break;
                }
                case Msg.Ready:
                    if (!from.Welcomed || !InGame) return;
                    Objs.SendInitialSync(from);
                    Vars.SendFull(from);
                    from.Ready = true; // FSM full sync is a targeted send; mark ready first so later deltas include them
                    FsmVars.SendFull(from);
                    Npcs.SendFull(from);
                    from.Ready = true;
                    Saves.OnPeerReady(from); // after the initial sync: resume where this SteamID left off
                    var info = Net.Begin(Msg.PeerInfo);
                    info.U64(from.Id.m_SteamID); info.Str(from.Name); info.Bool(true);
                    Net.Broadcast(info, true, from);
                    Log.Info(from.Name + " is in the game.");
                    break;
                case Msg.OwnReq: if (from.Ready) Objs.OnOwnReq(from, r); break;
                case Msg.Release: if (from.Ready) Objs.OnRelease(from, r); break;
                case Msg.ObjStates: if (from.Ready) Objs.OnObjStates(from, r); break;
                case Msg.RestState: if (from.Ready) Objs.OnRestState(from, r); break;
                case Msg.ResyncReq: if (from.Ready) Objs.OnResyncReq(from, r); break;
                case Msg.PlayerState: if (from.Ready) Players.OnPlayerState(from, r); break;
                case Msg.FsmEvent: if (from.Ready) Fsms.OnFsmEvent(from, r); break;
                case Msg.MoneyDelta: if (from.Ready) Vars.OnMoneyDelta(from, r); break;
                case Msg.HoistAngle: if (from.Ready) Hoists.OnHoistAngle(from, r); break;
                case Msg.FsmVars: if (from.Ready) FsmVars.OnFsmVars(from, r); break;
                case Msg.FsmDigest: if (from.Ready) FsmVars.OnFsmDigest(from, r); break;
                case Msg.FsmResyncReq: if (from.Ready) FsmVars.OnFsmResyncReq(from, r); break;
                case Msg.VehState: if (from.Ready) Vehicles.OnVehState(from, r); break;
                case Msg.PlayerSave: if (from.Ready) Saves.OnPlayerSave(from, r); break;
                case Msg.Dev: if (Test != null) Test.OnDev(r.Str()); break;
                case Msg.AuditData: if (from.Ready) Audit.OnData(from, r); break;
            }
        }

        void DispatchClient(Peer from, Msg type, NetReader r)
        {
            if (from.Id != Net.HostId) return;
            switch (type)
            {
                case Msg.Welcome:
                    Phase = ClientPhase.Download;
                    Net.Status = "Ladataan hostin tallennusta...";
                    break;
                case Msg.Reject:
                    Net.End("Host hylkäsi: " + r.Str());
                    break;
                case Msg.SaveBegin:
                {
                    uint total = r.U32();
                    if (total > 64u * 1024 * 1024) { Net.End("Tallennus liian suuri."); return; }
                    download = new byte[total]; downloadCrc = r.U32(); downloadReceived = 0;
                    break;
                }
                case Msg.SaveChunk:
                {
                    if (download == null) return;
                    int offset = (int)r.U32(); int len = r.U16();
                    if (offset < 0 || offset + len > download.Length) { Net.End("Virheellinen tallennuspaketti."); return; }
                    byte[] chunk = r.Bytes(len);
                    Buffer.BlockCopy(chunk, 0, download, offset, len);
                    downloadReceived += len;
                    Net.Status = "Ladataan tallennusta " + (100 * downloadReceived / Math.Max(1, download.Length)) + " %";
                    break;
                }
                case Msg.SaveEnd:
                    FinishDownload();
                    break;
                case Msg.Bind: Objs.OnBind(r); break;
                case Msg.Unbind: Objs.OnUnbind(r, lastHeld); break;
                case Msg.InitialSyncDone:
                {
                    uint count = r.U32();
                    Objs.OnInitialSyncDone();
                    Phase = ClientPhase.Playing;
                    Net.Status = "Pelissä (" + Objs.ById.Count + "/" + count + " objektia sidottu)";
                    Log.Info("Initial sync done: bound " + Objs.ById.Count + " of " + count + ", unresolved " + Objs.Unresolved);
                    break;
                }
                case Msg.OwnSet: Objs.OnOwnSet(r); break;
                case Msg.ObjStates: if (Phase == ClientPhase.Playing) Objs.OnObjStates(from, r); break;
                case Msg.RestState: Objs.OnRestState(from, r); break;
                case Msg.Digest: if (Phase == ClientPhase.Playing) Objs.OnDigest(r); break;
                case Msg.PlayerState: if (InGame) Players.OnPlayerState(from, r); break;
                case Msg.FsmEvent: if (Phase == ClientPhase.Playing) Fsms.OnFsmEvent(from, r); break;
                case Msg.HoistAngle: if (Phase == ClientPhase.Playing) Hoists.OnHoistAngle(from, r); break;
                case Msg.FsmVars: if (Phase == ClientPhase.Playing) FsmVars.OnFsmVars(from, r); break;
                case Msg.FsmDigest: if (Phase == ClientPhase.Playing) FsmVars.OnFsmDigest(from, r); break;
                case Msg.FsmResyncReq: if (Phase == ClientPhase.Playing) FsmVars.OnFsmResyncReq(from, r); break;
                case Msg.VehState: if (Phase == ClientPhase.Playing) Vehicles.OnVehState(from, r); break;
                case Msg.NpcStates: if (Phase == ClientPhase.Playing) Npcs.OnNpcStates(r); break;
                case Msg.PlayerRestore: if (Phase == ClientPhase.Playing) Saves.OnPlayerRestore(r); break;
                case Msg.PlayerSaveAck: Saves.OnSaveAck(); break;
                case Msg.SaveQuit: if (InGame) Saves.OnSaveQuit(r); break;
                case Msg.WorldVars: if (InGame) Vars.OnWorldVars(r); break;
                case Msg.Dev: if (Test != null) Test.OnDev(r.Str()); break;
                case Msg.AuditReq: if (Phase == ClientPhase.Playing) Audit.OnReq(r); break;
                case Msg.PeerInfo:
                {
                    ulong id = r.U64(); string name = r.Str(); bool joined = r.Bool();
                    if (!joined) Players.Remove(id);
                    Log.Info(name + (joined ? " liittyi peliin." : " poistui pelistä."));
                    break;
                }
            }
        }

        void FinishDownload()
        {
            if (download == null || downloadReceived != download.Length)
            {
                Net.End("Tallennuksen siirto keskeytyi.");
                return;
            }
            if (SaveSync.Crc32(download) != downloadCrc)
            {
                Net.End("Tallennus vioittui siirrossa (CRC).");
                return;
            }
            try
            {
                SaveSync.Install(download);
            }
            catch (Exception e)
            {
                Log.Error("Save install failed: " + e);
                SaveSync.RestoreIfPending();
                Net.End("Tallennuksen asennus epäonnistui.");
                return;
            }
            download = null;
            Phase = ClientPhase.Loading;
            Net.Status = "Ladataan peliä...";
            Application.LoadLevel("GAME");
        }

        void PumpUploads()
        {
            for (int i = uploads.Count - 1; i >= 0; i--)
            {
                var u = uploads[i];
                for (int k = 0; k < 2 && u.Offset < u.Data.Length; k++)
                {
                    int len = Math.Min(Protocol.SaveChunkSize, u.Data.Length - u.Offset);
                    var w = Net.Begin(Msg.SaveChunk);
                    w.U32((uint)u.Offset); w.U16((ushort)len); w.Bytes(u.Data, u.Offset, len);
                    if (!Net.Send(u.To, w, true)) break; // Steam send buffer full: retry same offset next frame
                    u.Offset += len;
                }
                if (u.Offset >= u.Data.Length && Net.Send(u.To, Net.Begin(Msg.SaveEnd), true))
                    uploads.RemoveAt(i);
            }
        }

        void LateUpdate()
        {
            if (InGame && Net.IsClient && Phase == ClientPhase.Playing) Guard("npcs-late", Npcs.LateUpdate);
            if (InGame) Guard("vehicles-late", Vehicles.LateUpdate);
            if (InGame) Guard("ride-late", Ride.LateUpdate);
            if (Test != null) { Guard("devtest-late", Test.LateUpdate); Dev.BackgroundWindow.Guard(); }
        }

        void OnGUI() { CoopGui.Draw(this); if (InGame) Ride.OnGUI(); }

        void OnApplicationQuit()
        {
            if (Net.Active) Net.End("Peli suljettiin.");
        }
    }
}
