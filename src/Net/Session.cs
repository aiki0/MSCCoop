using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Steamworks;
using UnityEngine;

namespace MSCCoop.Net
{
    enum Role { None, Host, Client }

    sealed class Peer
    {
        public CSteamID Id;
        public string Name = "?";
        public float LastRecv;
        public float Rtt;
        public bool Welcomed;   // host: hello accepted
        public bool Ready;      // host: peer finished loading and got initial sync
        public NetWriter UnreliableBatch = new NetWriter(Protocol.MaxUnreliable + 128);
        public int BatchCount;
    }

    /// <summary>
    /// Steam lobby + P2P transport. Star topology: clients only talk to the host,
    /// host relays. Knows nothing about game objects; hands messages to a dispatcher.
    /// </summary>
    sealed class Session
    {
        public Role Role { get; private set; }
        public CSteamID LobbyId { get; private set; }
        public CSteamID HostId { get; private set; }
        public ulong LocalId { get; private set; }
        public string LocalName { get; private set; }
        public readonly Dictionary<ulong, Peer> Peers = new Dictionary<ulong, Peer>();
        public string Status = "";

        public bool IsHost { get { return Role == Role.Host; } }
        public bool IsClient { get { return Role == Role.Client; } }
        public bool Active { get { return Role != Role.None; } }

        public Action<Peer, Msg, NetReader> OnMessage;
        public Action<Peer> OnPeerLost;
        public Action OnJoinedLobby;       // client: lobby entered, host known
        public Action<string> OnSessionEnded;
        public Func<CSteamID, bool> CanAcceptJoinRequest; // e.g. must be in main menu

        // Keep delegates referenced so they are not collected.
        Callback<P2PSessionRequest_t> cbSessionRequest;
        Callback<P2PSessionConnectFail_t> cbConnectFail;
        Callback<GameLobbyJoinRequested_t> cbLobbyJoinRequested;
        Callback<GameRichPresenceJoinRequested_t> cbRichJoin;
        Callback<LobbyChatUpdate_t> cbLobbyChatUpdate;
        CallResult<LobbyCreated_t> crLobbyCreated;
        CallResult<LobbyEnter_t> crLobbyEnter;

        readonly NetWriter scratch = new NetWriter(2048);
        byte[] recvBuf = new byte[64 * 1024];
        public CSteamID PendingLobby = CSteamID.Nil;
        const float PeerTimeout = 20f;
        const float JoiningTimeout = 240f; // GAME scene load blocks the joining client for a long time
        public bool SteamOk { get; private set; }
        /// <summary>Client: true while we are loading/syncing and the host cannot hear from us.</summary>
        public Func<bool> SuppressHostTimeout;
        float nextPing;

        // ---- developer loopback transport (two game copies on one PC, one Steam account)
        public bool Loopback { get; private set; }
        public const int LoopbackPort = 27555;
        static readonly CSteamID LoopbackHostId = new CSteamID(1);
        Socket udp;
        readonly Dictionary<ulong, EndPoint> endpoints = new Dictionary<ulong, EndPoint>();
        byte[] udpSend = new byte[70 * 1024];

        public string NameOf(ulong id)
        {
            Peer p;
            if (Peers.TryGetValue(id, out p) && !string.IsNullOrEmpty(p.Name) && p.Name != "?") return p.Name;
            if (Loopback) return "Pelaaja-" + (id % 10000);
            return SteamFriends.GetFriendPersonaName(new CSteamID(id));
        }

        Socket OpenUdp(int port)
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.ReceiveBufferSize = 8 * 1024 * 1024;
            sock.SendBufferSize = 8 * 1024 * 1024;
            sock.Bind(new IPEndPoint(IPAddress.Loopback, port));
            sock.Blocking = false;
            return sock;
        }

        public void HostLoopback()
        {
            if (Active) return;
            Loopback = true;
            LocalId = LoopbackHostId.m_SteamID;
            LocalName = "Host";
            udp = OpenUdp(LoopbackPort);
            HostId = LoopbackHostId;
            Role = Role.Host;
            Status = "Isännöit (loopback " + LoopbackPort + ")";
            Log.Info(Status);
        }

        public void JoinLoopback()
        {
            if (Active) return;
            Loopback = true;
            // stable per game copy, so a rejoining test client is the "same player" (resume tests)
            uint h = 2166136261;
            foreach (char c in Application.dataPath) h = (h ^ c) * 16777619u;
            LocalId = 1000 + h % 900000;
            LocalName = "Pelaaja-" + (LocalId % 10000);
            udp = OpenUdp(0);
            HostId = LoopbackHostId;
            endpoints[HostId.m_SteamID] = new IPEndPoint(IPAddress.Loopback, LoopbackPort);
            Role = Role.Client;
            var host = AddPeer(HostId);
            host.Name = "Host";
            Status = "Yhdistetään loopback-hostiin...";
            Log.Info("Joining loopback host as " + LocalName);
            if (OnJoinedLobby != null) OnJoinedLobby();
        }

        public bool Init()
        {
            try
            {
                LocalId = SteamUser.GetSteamID().m_SteamID;
                LocalName = SteamFriends.GetPersonaName();
                cbSessionRequest = Callback<P2PSessionRequest_t>.Create(OnSessionRequest);
                cbConnectFail = Callback<P2PSessionConnectFail_t>.Create(OnConnectFail);
                cbLobbyJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnLobbyJoinRequested);
                cbRichJoin = Callback<GameRichPresenceJoinRequested_t>.Create(OnRichPresenceJoin);
                cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
                crLobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
                crLobbyEnter = CallResult<LobbyEnter_t>.Create(OnLobbyEnter);
                SteamNetworking.AllowP2PPacketRelay(true);
                Log.Info("Steam ready: " + LocalName + " (" + LocalId + ")");
                SteamOk = true;
                return true;
            }
            catch (Exception e)
            {
                Log.Error("Steam init failed: " + e);
                return false;
            }
        }

        // ---------------------------------------------------------------- lobby

        public void Host()
        {
            if (Active || !SteamOk) return;
            Status = "Luodaan lobbya...";
            crLobbyCreated.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, Protocol.MaxPlayers));
        }

        void OnLobbyCreated(LobbyCreated_t r, bool ioFail)
        {
            if (ioFail || r.m_eResult != EResult.k_EResultOK)
            {
                Status = "Lobbyn luonti epäonnistui: " + r.m_eResult;
                Log.Error(Status);
                return;
            }
            LobbyId = new CSteamID(r.m_ulSteamIDLobby);
            HostId = new CSteamID(LocalId);
            Role = Role.Host;
            SteamMatchmaking.SetLobbyData(LobbyId, Protocol.LobbyKey, Protocol.Version.ToString());
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + LobbyId.m_SteamID);
            SteamFriends.SetRichPresence("status", "MSC Coop");
            Status = "Isännöit peliä";
            Log.Info("Lobby created " + LobbyId.m_SteamID);
        }

        public void Invite()
        {
            if (IsHost) SteamFriends.ActivateGameOverlayInviteDialog(LobbyId);
        }

        void OnLobbyJoinRequested(GameLobbyJoinRequested_t r) { RequestJoin(r.m_steamIDLobby); }

        void OnRichPresenceJoin(GameRichPresenceJoinRequested_t r)
        {
            string s = r.m_rgchConnect ?? "";
            int i = s.IndexOf("+connect_lobby ", StringComparison.Ordinal);
            ulong id;
            if (i >= 0 && ulong.TryParse(s.Substring(i + 15).Trim(), out id))
                RequestJoin(new CSteamID(id));
        }

        public void RequestJoin(CSteamID lobby)
        {
            if (!SteamOk) return;
            if (Active) { Log.Warn("Already in a session, ignoring join request."); return; }
            if (CanAcceptJoinRequest != null && !CanAcceptJoinRequest(lobby))
            {
                PendingLobby = lobby;
                Status = "Palaa päävalikkoon liittyäksesi peliin.";
                return;
            }
            PendingLobby = CSteamID.Nil;
            Status = "Liitytään lobbyyn...";
            crLobbyEnter.Set(SteamMatchmaking.JoinLobby(lobby));
        }

        void OnLobbyEnter(LobbyEnter_t r, bool ioFail)
        {
            if (ioFail || r.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                Status = "Lobbyyn liittyminen epäonnistui (" + r.m_EChatRoomEnterResponse + ")";
                Log.Error(Status);
                return;
            }
            var lobby = new CSteamID(r.m_ulSteamIDLobby);
            string ver = SteamMatchmaking.GetLobbyData(lobby, Protocol.LobbyKey);
            if (ver != Protocol.Version.ToString())
            {
                Status = "Versio ei täsmää (host " + (ver == "" ? "?" : ver) + ", sinä " + Protocol.Version + ")";
                Log.Error(Status);
                SteamMatchmaking.LeaveLobby(lobby);
                return;
            }
            LobbyId = lobby;
            HostId = SteamMatchmaking.GetLobbyOwner(lobby);
            Role = Role.Client;
            var host = AddPeer(HostId);
            host.Name = SteamFriends.GetFriendPersonaName(HostId);
            Status = "Yhdistetään hostiin " + host.Name + "...";
            Log.Info("Entered lobby " + lobby.m_SteamID + ", host " + HostId.m_SteamID);
            if (OnJoinedLobby != null) OnJoinedLobby();
        }

        void OnLobbyChatUpdate(LobbyChatUpdate_t r)
        {
            if (!Active || r.m_ulSteamIDLobby != LobbyId.m_SteamID) return;
            const uint left = 0x0002 | 0x0004 | 0x0008 | 0x0010; // left, disconnected, kicked, banned
            if ((r.m_rgfChatMemberStateChange & left) == 0) return;
            ulong who = r.m_ulSteamIDUserChanged;
            if (IsClient && who == HostId.m_SteamID) End("Host poistui.");
            else if (IsHost) DropPeer(who, "left lobby");
        }

        // ---------------------------------------------------------------- p2p

        void OnSessionRequest(P2PSessionRequest_t r)
        {
            ulong id = r.m_steamIDRemote.m_SteamID;
            bool allowed = false;
            if (IsClient) allowed = id == HostId.m_SteamID;
            else if (IsHost) allowed = IsLobbyMember(id);
            if (allowed) SteamNetworking.AcceptP2PSessionWithUser(r.m_steamIDRemote);
            else Log.Warn("Rejected P2P session from " + id);
        }

        void OnConnectFail(P2PSessionConnectFail_t r)
        {
            Log.Warn("P2P connect fail " + r.m_steamIDRemote.m_SteamID + " err " + r.m_eP2PSessionError);
            if (IsClient && r.m_steamIDRemote == HostId) End("Yhteys hostiin katkesi.");
            else if (IsHost) DropPeer(r.m_steamIDRemote.m_SteamID, "p2p fail");
        }

        bool IsLobbyMember(ulong id)
        {
            if (Loopback) return true;
            int n = SteamMatchmaking.GetNumLobbyMembers(LobbyId);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(LobbyId, i).m_SteamID == id) return true;
            return false;
        }

        public Peer AddPeer(CSteamID id)
        {
            Peer p;
            if (!Peers.TryGetValue(id.m_SteamID, out p))
            {
                p = new Peer { Id = id, LastRecv = Time.realtimeSinceStartup };
                Peers[id.m_SteamID] = p;
            }
            return p;
        }

        /// <summary>Forget a peer without closing the P2P session (so a just-sent Reject still arrives).</summary>
        public void ForgetPeer(ulong id) { Peers.Remove(id); }

        public void DropPeer(ulong id, string reason)
        {
            Peer p;
            if (!Peers.TryGetValue(id, out p)) return;
            Log.Info("Peer " + p.Name + " dropped: " + reason);
            Peers.Remove(id);
            endpoints.Remove(id);
            if (!Loopback) SteamNetworking.CloseP2PSessionWithUser(p.Id);
            if (OnPeerLost != null) OnPeerLost(p);
        }

        public Peer HostPeer { get { Peer p; Peers.TryGetValue(HostId.m_SteamID, out p); return p; } }

        // ---------------------------------------------------------------- send

        /// <summary>Begin a message in the shared scratch writer.</summary>
        public NetWriter Begin(Msg type)
        {
            scratch.Reset();
            scratch.U8((byte)type);
            return scratch;
        }

        public bool Send(Peer to, NetWriter w, bool reliable)
        {
            if (to == null) return false;
            if (Loopback)
            {
                EndPoint ep;
                if (!endpoints.TryGetValue(to.Id.m_SteamID, out ep) || udp == null) return false;
                int n = w.Length + 8;
                if (udpSend.Length < n) udpSend = new byte[n];
                ulong me = LocalId;
                for (int i = 0; i < 8; i++) udpSend[i] = (byte)(me >> (8 * i));
                System.Buffer.BlockCopy(w.Buffer, 0, udpSend, 8, w.Length);
                try { udp.SendTo(udpSend, 0, n, SocketFlags.None, ep); return true; }
                catch (SocketException) { return false; }
            }
            return SteamNetworking.SendP2PPacket(to.Id, w.Buffer, (uint)w.Length,
                reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliableNoDelay,
                reliable ? Protocol.ChReliable : Protocol.ChUnreliable);
        }

        /// <summary>Send to every peer except one (host relay) - clients just have the host as peer.</summary>
        public void Broadcast(NetWriter w, bool reliable, Peer except = null, bool readyOnly = true)
        {
            foreach (var p in Peers.Values)
            {
                if (p == except) continue;
                if (IsHost && readyOnly && !p.Ready) continue;
                Send(p, w, reliable);
            }
        }

        public void SendToHost(NetWriter w, bool reliable) { Send(HostPeer, w, reliable); }

        // ---------------------------------------------------------------- update

        public void Update()
        {
            if (SteamOk) SteamAPI.RunCallbacks();
            if (!Active) return;

            if (Loopback) ReceiveUdp();
            else
            {
                Receive(Protocol.ChReliable);
                Receive(Protocol.ChUnreliable);
            }

            float now = Time.realtimeSinceStartup;
            if (now >= nextPing)
            {
                nextPing = now + 1f;
                var w = Begin(Msg.Ping);
                w.F32(now);
                Broadcast(w, false, null, false);
            }

            // timeouts
            List<ulong> dead = null;
            foreach (var kv in Peers)
            {
                float limit = PeerTimeout;
                if (IsHost && !kv.Value.Ready) limit = JoiningTimeout;
                if (IsClient && SuppressHostTimeout != null && SuppressHostTimeout()) limit = JoiningTimeout;
                if (now - kv.Value.LastRecv > limit)
                    (dead ?? (dead = new List<ulong>())).Add(kv.Key);
            }
            if (dead != null)
            {
                foreach (var id in dead)
                {
                    if (IsClient && id == HostId.m_SteamID) { End("Host ei vastaa (aikakatkaisu)."); return; }
                    DropPeer(id, "timeout");
                }
            }
        }

        void Receive(int channel)
        {
            uint size;
            while (Active && SteamNetworking.IsP2PPacketAvailable(out size, channel))
            {
                if (size > recvBuf.Length) recvBuf = new byte[size];
                uint read;
                CSteamID from;
                if (!SteamNetworking.ReadP2PPacket(recvBuf, size, out read, out from, channel)) break;
                if (read < 1) continue;
                Handle(from, recvBuf, 0, (int)read, null);
            }
        }

        void ReceiveUdp()
        {
            while (Active && udp != null && udp.Available > 0)
            {
                EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = udp.ReceiveFrom(recvBuf, ref ep); }
                catch (SocketException) { break; }
                if (n < 9) continue;
                ulong id = 0;
                for (int i = 0; i < 8; i++) id |= (ulong)recvBuf[i] << (8 * i);
                Handle(new CSteamID(id), recvBuf, 8, n - 8, ep);
            }
        }

        void Handle(CSteamID from, byte[] data, int offset, int length, EndPoint ep)
        {
            {
                Peer peer;
                if (!Peers.TryGetValue(from.m_SteamID, out peer))
                {
                    // Host accepts first contact (Hello) from lobby members only.
                    if (IsHost && IsLobbyMember(from.m_SteamID) && data[offset] == (byte)Msg.Hello)
                    {
                        peer = AddPeer(from);
                        if (ep != null) endpoints[from.m_SteamID] = ep;
                    }
                    else
                        return;
                }
                peer.LastRecv = Time.realtimeSinceStartup;

                var r = new NetReader(data, offset, length);
                var type = (Msg)r.U8();
                try
                {
                    if (type == Msg.Ping)
                    {
                        float t = r.F32();
                        var w = Begin(Msg.Pong); w.F32(t);
                        Send(peer, w, false);
                    }
                    else if (type == Msg.Pong)
                    {
                        float rtt = Time.realtimeSinceStartup - r.F32();
                        peer.Rtt = peer.Rtt <= 0 ? rtt : Mathf.Lerp(peer.Rtt, rtt, 0.2f);
                    }
                    else if (type == Msg.Bye)
                    {
                        if (IsClient) { End("Host lopetti session."); return; }
                        DropPeer(from.m_SteamID, "bye");
                        return;
                    }
                    else if (OnMessage != null)
                    {
                        OnMessage(peer, type, r);
                    }
                }
                catch (Exception e)
                {
                    Log.Error("Message " + type + " from " + peer.Name + " failed: " + e);
                }
            }
        }

        /// <summary>Flush per-peer unreliable batches (object states).</summary>
        public void FlushBatches()
        {
            foreach (var p in Peers.Values)
            {
                if (p.BatchCount > 0) Send(p, p.UnreliableBatch, false);
                p.UnreliableBatch.Reset();
                p.BatchCount = 0;
            }
        }

        // ---------------------------------------------------------------- end

        public void End(string reason)
        {
            if (!Active) return;
            Log.Info("Session ended: " + reason);
            try
            {
                var w = Begin(Msg.Bye);
                Broadcast(w, true, null, false);
                if (Loopback)
                {
                    if (udp != null) udp.Close();
                    udp = null;
                    endpoints.Clear();
                }
                else
                {
                    foreach (var p in Peers.Values) SteamNetworking.CloseP2PSessionWithUser(p.Id);
                    if (LobbyId.IsValid()) SteamMatchmaking.LeaveLobby(LobbyId);
                    SteamFriends.ClearRichPresence();
                }
            }
            catch (Exception e) { Log.Warn("End cleanup: " + e.Message); }
            Peers.Clear();
            Role = Role.None;
            Loopback = false;
            if (SteamOk) { LocalId = SteamUser.GetSteamID().m_SteamID; LocalName = SteamFriends.GetPersonaName(); }
            LobbyId = CSteamID.Nil;
            HostId = CSteamID.Nil;
            Status = reason;
            if (OnSessionEnded != null) OnSessionEnded(reason);
        }
    }
}
