namespace MSCCoop.Net
{
    static class Protocol
    {
        /// <summary>Bump whenever wire format changes. Peers with different values refuse each other.</summary>
        public const ushort Version = 6;
        public const int MaxPlayers = 4;
        public const int ChReliable = 0;
        public const int ChUnreliable = 1;
        /// <summary>Safe payload for unreliable Steam P2P packets (MTU ~1200).</summary>
        public const int MaxUnreliable = 1100;
        public const int SaveChunkSize = 32 * 1024;
        public const string LobbyKey = "msccoop";
    }

    enum Msg : byte
    {
        // session
        Hello = 1,          // c->h  protocol, modVersion, name
        Welcome = 2,        // h->c  hostName
        Reject = 3,         // h->c  reason
        Bye = 4,            // any
        Ping = 5,           // any   time
        Pong = 6,           // any   echoed time
        PeerInfo = 7,       // h->c  steamId, name, joined(bool)

        // save transfer
        SaveBegin = 10,     // h->c  total, crc
        SaveChunk = 11,     // h->c  offset, len, bytes
        SaveEnd = 12,       // h->c
        Ready = 13,         // c->h  world loaded & scanned

        // object registry
        Bind = 20,          // h->c  count, entries
        Unbind = 21,        // h->c  id
        InitialSyncDone = 22, // h->c

        // ownership
        OwnReq = 30,        // c->h  id, epoch, lock
        OwnSet = 31,        // h->*  id, owner, epoch, lock
        Release = 32,       // c->h  id, epoch

        // state
        ObjStates = 40,     // unreliable batch
        RestState = 41,     // reliable final pose
        Digest = 42,        // h->c  bucket hashes
        ResyncReq = 43,     // c->h  bucket
        VehState = 45,      // unreliable: owner's drivetrain/wheels for remote cars

        // players
        PlayerState = 50,   // unreliable

        // game logic
        WorldVars = 60,     // h->c  changed globals + clock/weather FSM vars
        MoneyDelta = 61,    // c->h  money the client gained / spent locally (host adds it)
        HoistAngle = 62,    // any   motor hoist arm angle from whoever pumps it (relayed by host)
        FsmEvent = 70,      // any   player-caused PlayMaker transition (relayed by host)
        NpcStates = 75,     // h->c  NPC people transform chains
        FsmVars = 72,
        FsmDigest = 73,     // any   authority's (address hash, value hash) of settled FSMs
        FsmResyncReq = 74,  // any   receiver asks the authority to resend these FSMs       // any   authoritative FSM variables + stable states (relayed by host)

        // save & quit / resume
        PlayerSave = 80,    // c->h  reason, player snapshot (periodic, leaving, host saving)
        PlayerSaveAck = 81, // h->c  leaving client's state is stored
        SaveQuit = 82,      // h->c  0 = send your state now, 1 = host saved and quits
        PlayerRestore = 83, // h->c  has, snapshot: resume here after the initial sync

        // developer test harness
        Dev = 90,           // any   tab-separated test command
        AuditReq = 92,      // h->c  token, label: take a world snapshot for the desync audit
        AuditData = 93,     // c->h  token, total, offset, volatileCount, len, bytes (client snapshot)
    }
}
