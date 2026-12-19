using System.Collections.Generic;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Registry + ownership + state streaming + desync reconciliation for physics objects.
    ///
    /// Desync strategy (in order of defence):
    ///  1. Identical start: client loads the host's save (SaveSync).
    ///  2. Host-assigned ids, bound on the client by hierarchy path, then name+nearest position.
    ///     Ids never depend on registration order on the client (MSCMP's main id-desync bug).
    ///  3. Single writer: one owner per object, host arbitrates claims, epochs reject stale packets.
    ///  4. Reliable final rest pose whenever an object stops moving.
    ///  5. Periodic bucketed digests of all resting objects; mismatching buckets get resent.
    /// </summary>
    sealed class ObjectSync
    {
        public const int Buckets = 32;

        readonly Session s;
        public readonly Dictionary<uint, NetObj> ById = new Dictionary<uint, NetObj>();
        readonly Dictionary<int, NetObj> byInstance = new Dictionary<int, NetObj>();
        uint nextId = 1;

        public bool WorldReady;
        /// <summary>Objects kept claimed+locked as if held/driven (devtest drives cars without a player in them).</summary>
        public readonly HashSet<uint> ForceLocked = new HashSet<uint>();
        public int Corrections;       // objects moved by resync (client)
        public int ResyncRequests;
        public int RejectedPackets;

        // client binding
        struct BindInfo
        {
            public uint Id; public ObjKind Kind; public ulong Owner; public ushort Epoch; public bool Locked;
            public string Path; public string Name; public Vector3 Pos; public Quaternion Rot; public bool Moving;
            public float RecvAt; public bool Runtime; public bool SpawnFailed;
        }
        readonly List<BindInfo> pendingBinds = new List<BindInfo>();
        public int Unresolved { get { return pendingBinds.Count; } }
        /// <summary>Unresolved binds except AI traffic (random spawns differ between machines).</summary>
        public int UnresolvedNonAi { get { int n = 0; foreach (var b in pendingBinds) if (b.Kind != ObjKind.Ai) n++; return n; } }
        public int Spawned;           // client: objects cloned because the host spawned something we didn't
        bool initialSyncDone;
        /// <summary>Grace period for our own copy of a host spawn (replicated shop FSM etc.) before we clone one.</summary>
        const float SpawnGrace = 4f;

        readonly int[] mismatchStreak = new int[Buckets];
        readonly float[] lastResyncReq = new float[Buckets];
        float nextScan, nextDigest;
        readonly List<NetObj> tmp = new List<NetObj>();

        public ObjectSync(Session session) { s = session; }

        ulong Me { get { return s.LocalId; } }
        static float Now { get { return Time.realtimeSinceStartup; } }

        public NetObj Find(GameObject go)
        {
            if (go == null) return null;
            NetObj o;
            return byInstance.TryGetValue(go.GetInstanceID(), out o) ? o : null;
        }

        public void Reset()
        {
            foreach (var o in ById.Values) if (o.Alive && o.RemoteActive) o.LeaveRemote();
            ById.Clear(); byInstance.Clear(); pendingBinds.Clear();
            breakingUntil.Clear();
            nextId = 1; WorldReady = false; initialSyncDone = false; ForceLocked.Clear();
            Corrections = ResyncRequests = RejectedPackets = Spawned = StaleRemoved = 0;
        }

        // ================================================================ discovery

        static readonly HashSet<string> NoPropRoots = new HashSet<string> { "PLAYER", "GUI", "Systems", "MSCCoop", "HUMANS" };
        static readonly HashSet<string> AiRoots = new HashSet<string> { "TRAFFIC", "NPC_CARS" };

        static bool HasRigidbodyAbove(Transform t)
        {
            for (var p = t.parent; p != null; p = p.parent) if (p.GetComponent<Rigidbody>() != null) return true;
            return false;
        }

        public static ObjKind? Classify(Rigidbody rb)
        {
            var go = rb.gameObject;
            string root = go.transform.root.name;
            bool car = go.GetComponent("CarDynamics") != null;
            if (AiRoots.Contains(root))
                return !rb.isKinematic && (car || !HasRigidbodyAbove(go.transform)) ? ObjKind.Ai : (ObjKind?)null;
            if (car) return ObjKind.Vehicle;
            if (go.CompareTag("PART") || go.CompareTag("ITEM")) return ObjKind.Item;
            // any other free physics body: boxes, firewood, junk, rolling things ...
            if (rb.isKinematic || NoPropRoots.Contains(root) || root.StartsWith("CoopPlayer")) return null;
            if (go.GetComponent<Joint>() != null || HasRigidbodyAbove(go.transform)) return null; // hinged / part of something
            if (ObjectSync.PathOf(go.transform).Contains("RagDoll")) return null;
            return ObjKind.Prop;
        }

        static void Collect(List<KeyValuePair<GameObject, ObjKind>> list)
        {
            list.Clear();
            foreach (var rb in Object.FindObjectsOfType<Rigidbody>())
            {
                var k = Classify(rb);
                if (k.HasValue) list.Add(new KeyValuePair<GameObject, ObjKind>(rb.gameObject, k.Value));
            }
        }

        public static string PathOf(Transform t)
        {
            var parts = new List<string>();
            while (t != null)
            {
                var p = t.parent;
                string n = t.name;
                if (p != null)
                {
                    int idx = 0;
                    for (int i = 0; i < p.childCount; i++)
                    {
                        var c = p.GetChild(i);
                        if (c == t) break;
                        if (c.name == n) idx++;
                    }
                    n += "#" + idx;
                }
                parts.Add(n);
                t = p;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        NetObj Register(uint id, GameObject go, ObjKind kind)
        {
            var o = new NetObj { Id = id, Go = go, Tr = go.transform, Kind = kind, Owner = s.IsClient ? s.HostId.m_SteamID : Me };
            if (kind == ObjKind.Ai) o.Locked = true; // host drives AI traffic, nobody can take it
            ById[id] = o;
            byInstance[go.GetInstanceID()] = o;
            return o;
        }

        readonly List<KeyValuePair<GameObject, ObjKind>> scanList = new List<KeyValuePair<GameObject, ObjKind>>();

        /// <summary>Host: register every new candidate, forget destroyed ones, tell clients.</summary>
        void HostScan(bool announce)
        {
            Collect(scanList);
            var fresh = new List<NetObj>();
            foreach (var kv in scanList)
            {
                if (byInstance.ContainsKey(kv.Key.GetInstanceID())) continue;
                fresh.Add(Register(nextId++, kv.Key, kv.Value));
            }

            tmp.Clear();
            foreach (var o in ById.Values) if (!o.Alive) tmp.Add(o);
            foreach (var o in tmp)
            {
                ById.Remove(o.Id);
                RemoveInstance(o);
                if (announce)
                {
                    var w = s.Begin(Msg.Unbind); w.U32(o.Id);
                    s.Broadcast(w, true);
                }
            }

            if (fresh.Count > 0)
            {
                Log.Dbg("Host registered " + fresh.Count + " objects (total " + ById.Count + ")");
                if (announce) SendBinds(fresh, null);
            }
        }

        void RemoveInstance(NetObj o)
        {
            int key = -1;
            foreach (var kv in byInstance) if (kv.Value == o) { key = kv.Key; break; }
            if (key != -1) byInstance.Remove(key);
        }

        public void OnWorldLoaded()
        {
            Reset();
            if (s.IsHost || !s.Active) HostScan(false);
            WorldReady = true;
            nextScan = Now + 2f;
            Log.Info("World ready, " + ById.Count + " objects registered (role " + s.Role + ")");
        }

        /// <summary>Session ended: everything is ours again, stop following remote streams.</summary>
        public void TakeEverythingBack()
        {
            foreach (var o in ById.Values)
            {
                o.Owner = Me; o.Locked = false; o.PendingClaim = false; o.HasRecvSeq = false;
                if (o.Alive && o.RemoteActive) o.LeaveRemote();
            }
        }

        // ================================================================ binds

        void SendBinds(List<NetObj> list, Peer only)
        {
            const int perMsg = 64;
            for (int start = 0; start < list.Count; start += perMsg)
            {
                int n = Mathf.Min(perMsg, list.Count - start);
                var w = s.Begin(Msg.Bind);
                w.U16((ushort)n);
                for (int i = start; i < start + n; i++)
                {
                    var o = list[i];
                    w.U32(o.Id); w.U8((byte)o.Kind); w.U64(o.Owner); w.U16(o.Epoch); w.Bool(o.Locked);
                    w.Str(o.Alive ? PathOf(o.Tr) : ""); w.Str(o.Alive ? o.Go.name : "");
                    w.Vec3(o.Alive ? o.Tr.position : Vector3.zero);
                    w.Quat(o.Alive ? o.Tr.rotation : Quaternion.identity);
                    w.Bool(o.RemoteActive || o.Streaming);
                }
                if (only != null) s.Send(only, w, true); else s.Broadcast(w, true);
            }
        }

        /// <summary>Host: full world handshake for a client that just finished loading.</summary>
        public void SendInitialSync(Peer p)
        {
            HostScan(true);
            var all = new List<NetObj>(ById.Values);
            SendBinds(all, p);
            var w = s.Begin(Msg.InitialSyncDone);
            w.U32((uint)all.Count);
            s.Send(p, w, true);
            Log.Info("Initial sync sent to " + p.Name + ": " + all.Count + " objects");
        }

        public void OnBind(NetReader r)
        {
            int n = r.U16();
            for (int i = 0; i < n; i++)
            {
                var b = new BindInfo
                {
                    Id = r.U32(), Kind = (ObjKind)r.U8(), Owner = r.U64(), Epoch = r.U16(), Locked = r.Bool(),
                    Path = r.Str(), Name = r.Str(), Pos = r.Vec3(), Rot = r.Quat(), Moving = r.Bool(),
                    RecvAt = Now, Runtime = initialSyncDone
                };
                if (!TryResolve(b)) pendingBinds.Add(b);
            }
        }

        // candidate index for resolution (unbound local objects only)
        readonly Dictionary<string, GameObject> candByPath = new Dictionary<string, GameObject>(); // null value = ambiguous
        readonly Dictionary<string, List<GameObject>> candByName = new Dictionary<string, List<GameObject>>();
        float candBuiltAt = -10;

        void BuildCandidates()
        {
            if (Now - candBuiltAt < 1f) return;
            candBuiltAt = Now;
            candByPath.Clear(); candByName.Clear();
            Collect(scanList);
            foreach (var kv in scanList)
            {
                var go = kv.Key;
                if (byInstance.ContainsKey(go.GetInstanceID())) continue;
                string path = PathOf(go.transform);
                // Root objects with equal names share a path; such a path proves nothing.
                if (candByPath.ContainsKey(path)) candByPath[path] = null;
                else candByPath[path] = go;
                List<GameObject> l;
                if (!candByName.TryGetValue(go.name, out l)) candByName[go.name] = l = new List<GameObject>();
                l.Add(go);
            }
        }

        /// <param name="loose">Second pass: accept the nearest same-named object at any distance
        /// (it moved since the host's last save). Only run after all strict matches are taken.</param>
        bool TryResolve(BindInfo b, bool loose = false)
        {
            NetObj existing;
            if (ById.TryGetValue(b.Id, out existing) && existing.Alive) { ApplyBind(existing, b); return true; }
            BuildCandidates();

            GameObject go;
            if (!candByPath.TryGetValue(b.Path, out go) || go == null || byInstance.ContainsKey(go.GetInstanceID()))
            {
                go = null;
                List<GameObject> l;
                if (candByName.TryGetValue(b.Name, out l))
                {
                    float best = loose ? float.MaxValue : (b.Kind == ObjKind.Vehicle ? 15f * 15f : b.Kind == ObjKind.Ai ? 60f * 60f : 3f * 3f);
                    bool hostLoose = b.Path.IndexOf('/') < 0;
                    foreach (var c in l)
                    {
                        if (c == null || byInstance.ContainsKey(c.GetInstanceID())) continue;
                        // a part lying loose on the host is not our copy that is still installed (or vice versa)
                        if (b.Kind == ObjKind.Item && hostLoose != (c.transform.parent == null))
                        {
                            if (hostLoose && initialSyncDone) BreakOff(c, b);
                            continue;
                        }
                        float d = (c.transform.position - b.Pos).sqrMagnitude;
                        if (d < best) { best = d; go = c; }
                    }
                }
            }
            if (go == null && b.Kind == ObjKind.Item && initialSyncDone && b.Path.IndexOf('/') < 0)
            {
                // came off on the host; our installed copy (jointed, not a candidate) is still on
                foreach (var j in Object.FindObjectsOfType<Joint>())
                    if (j != null && j.gameObject.name == b.Name && j.transform.parent != null && !byInstance.ContainsKey(j.gameObject.GetInstanceID())) { BreakOff(j.gameObject, b); break; }
            }
            // an installed part has no rigidbody (not a candidate): the exact hierarchy path still proves it
            if (go == null && b.Kind == ObjKind.Item && b.Path.IndexOf('/') > 0)
            {
                var t = FsmSync.FindRootPath(b.Path);
                if (t != null && t.name == b.Name && !byInstance.ContainsKey(t.gameObject.GetInstanceID())) go = t.gameObject;
            }
            if (go == null) return false;

            var o = Register(b.Id, go, b.Kind);
            ApplyBind(o, b);
            return true;
        }

        void ApplyBind(NetObj o, BindInfo b)
        {
            o.Owner = b.Owner; o.Epoch = b.Epoch; o.Locked = b.Locked;
            o.PendingClaim = false; o.HasRecvSeq = false;
            if (b.Owner == Me) return;
            if (b.Moving || b.Locked)
            {
                o.EnterRemote();
                o.Buf.Add(new Snapshot { Time = Now, Pos = b.Pos, Rot = b.Rot });
            }
            else o.Snap(b.Pos, b.Rot);
        }

        public void OnUnbind(NetReader r, NetObj held)
        {
            uint id = r.U32();
            NetObj o;
            if (!ById.TryGetValue(id, out o)) { pendingBinds.RemoveAll(b => b.Id == id); return; }
            ById.Remove(id);
            RemoveInstance(o);
            if (o.Alive && (o.Kind == ObjKind.Item || o.Kind == ObjKind.Prop) && o != held)
            {
                Log.Dbg("Destroying " + o.Go.name + " (destroyed on host)");
                Object.Destroy(o.Go);
            }
        }

        // ================================================================ ownership

        public void Claim(NetObj o, bool lockIt)
        {
            if (o == null || !o.Alive || o.Kind == ObjKind.Ai) return;
            if (o.Owner == Me && o.Locked == lockIt && !o.PendingClaim) return;
            if (s.IsHost) { o.ClaimSentAt = Now; HostGrant(o, Me, lockIt, null); return; }
            if (o.PendingClaim && o.PendingLock == lockIt && Now - o.ClaimSentAt < 1.5f) return;

            o.PendingClaim = true; o.PendingLock = lockIt; o.ClaimSentAt = Now;
            if (o.RemoteActive && lockIt) o.LeaveRemote(); // optimistic: start simulating in hand right away
            var w = s.Begin(Msg.OwnReq);
            w.U32(o.Id); w.U16(o.Epoch); w.Bool(lockIt);
            s.SendToHost(w, true);
        }

        public void ReleaseLock(NetObj o)
        {
            if (o == null || o.Owner != Me || !o.Locked) return;
            if (s.IsHost)
            {
                o.Locked = false;
                BroadcastOwn(o, null);
                return;
            }
            o.Locked = false;
            var w = s.Begin(Msg.Release);
            w.U32(o.Id); w.U16(o.Epoch);
            s.SendToHost(w, true);
        }

        bool HostGrant(NetObj o, ulong who, bool lockIt, Peer requester)
        {
            if (o.Owner != who)
            {
                bool ownerConnected = o.Owner == Me || s.Peers.ContainsKey(o.Owner);
                bool busy = ownerConnected && (o.Locked || (!lockIt && Now - o.LastOwnerActivity < 0.5f));
                if (busy)
                {
                    if (requester != null)
                    {
                        SendOwn(o, requester);
                        if (!o.RemoteActive && !o.Streaming && o.Alive) SendRest(o, requester);
                    }
                    return false;
                }
            }
            o.Owner = who; o.Locked = lockIt; o.Epoch++;
            o.HasRecvSeq = false;
            o.LastOwnerActivity = Now; // grace period: no ping-pong re-claims right after a grant
            if (who == Me) { o.PendingClaim = false; if (o.RemoteActive) o.LeaveRemote(); }
            else o.EnterRemote();
            BroadcastOwn(o, null);
            return true;
        }

        void WriteOwn(NetWriter w, NetObj o) { w.U32(o.Id); w.U64(o.Owner); w.U16(o.Epoch); w.Bool(o.Locked); }

        void BroadcastOwn(NetObj o, Peer except)
        {
            var w = s.Begin(Msg.OwnSet); WriteOwn(w, o);
            s.Broadcast(w, true, except);
        }

        void SendOwn(NetObj o, Peer p)
        {
            var w = s.Begin(Msg.OwnSet); WriteOwn(w, o);
            s.Send(p, w, true);
        }

        public void OnOwnReq(Peer from, NetReader r)
        {
            uint id = r.U32(); r.U16(); bool lockIt = r.Bool();
            NetObj o;
            if (!ById.TryGetValue(id, out o) || !o.Alive) return;
            HostGrant(o, from.Id.m_SteamID, lockIt, from);
        }

        public void OnRelease(Peer from, NetReader r)
        {
            uint id = r.U32(); ushort epoch = r.U16();
            NetObj o;
            if (!ById.TryGetValue(id, out o)) return;
            if (o.Owner != from.Id.m_SteamID || o.Epoch != epoch) return;
            o.Locked = false;
            if (o.RemoteActive && !o.Streaming && o.Buf.Count == 0) o.LeaveRemote();
            BroadcastOwn(o, null);
        }

        public void OnOwnSet(NetReader r)
        {
            uint id = r.U32(); ulong owner = r.U64(); ushort epoch = r.U16(); bool lockIt = r.Bool();
            NetObj o;
            if (!ById.TryGetValue(id, out o) || !o.Alive)
            {
                for (int i = 0; i < pendingBinds.Count; i++)
                {
                    if (pendingBinds[i].Id != id) continue;
                    var b = pendingBinds[i];
                    b.Owner = owner; b.Epoch = epoch; b.Locked = lockIt;
                    pendingBinds[i] = b;
                }
                return;
            }
            bool changed = o.Epoch != epoch;
            o.Owner = owner; o.Epoch = epoch; o.Locked = lockIt; o.PendingClaim = false;
            if (changed) { o.HasRecvSeq = false; o.LastOwnerActivity = Now; }
            if (owner == Me) { if (o.RemoteActive) o.LeaveRemote(); }
            else if (lockIt || changed) o.EnterRemote(); // new simulator elsewhere: stop simulating our copy
        }

        /// <summary>Host: a peer left - take back everything it owned.</summary>
        public void ReclaimFrom(ulong peer)
        {
            foreach (var o in ById.Values)
            {
                if (o.Owner != peer) continue;
                o.Owner = Me; o.Locked = false; o.Epoch++; o.HasRecvSeq = false;
                if (o.RemoteActive) o.LeaveRemote();
                BroadcastOwn(o, null);
            }
        }

        // ================================================================ states

        const int StateSize = 4 + 2 + 2 + 12 + 16 + 12;

        void AddStateToBatch(Peer p, NetObj o, Vector3 pos, Quaternion rot, Vector3 vel, ushort seq)
        {
            var w = p.UnreliableBatch;
            if (p.BatchCount > 0 && w.Length + StateSize > Protocol.MaxUnreliable)
            {
                s.Send(p, w, false);
                w.Reset(); p.BatchCount = 0;
            }
            if (p.BatchCount == 0) { w.U8((byte)Msg.ObjStates); }
            w.U32(o.Id); w.U16(o.Epoch); w.U16(seq); w.Vec3(pos); w.Quat(rot); w.Vec3(vel);
            p.BatchCount++;
        }

        void QueueState(NetObj o, Peer except)
        {
            var r = o.Rb;
            Vector3 vel = r != null ? r.velocity : Vector3.zero;
            foreach (var p in s.Peers.Values)
            {
                if (p == except || (s.IsHost && !p.Ready)) continue;
                AddStateToBatch(p, o, o.Tr.position, o.Tr.rotation, vel, o.Seq);
            }
        }

        void SendRest(NetObj o, Peer only, Peer except = null)
        {
            var w = s.Begin(Msg.RestState);
            w.U32(o.Id); w.U16(o.Epoch); w.U16(o.Seq); w.Vec3(o.Tr.position); w.Quat(o.Tr.rotation);
            if (only != null) s.Send(only, w, true);
            else s.Broadcast(w, true, except);
        }

        static bool SeqNewer(ushort a, ushort b) { return (short)(a - b) > 0; }

        bool AcceptFrom(NetObj o, Peer from, ushort epoch)
        {
            if (o.Epoch != epoch || o.Owner == Me || o.PendingClaim) return false;
            // host: only the current owner may write; client: everything arrives via host
            if (s.IsHost && o.Owner != from.Id.m_SteamID) return false;
            return true;
        }

        public void OnObjStates(Peer from, NetReader r)
        {
            while (r.Remaining >= StateSize)
            {
                uint id = r.U32(); ushort epoch = r.U16(); ushort seq = r.U16();
                Vector3 pos = r.Vec3(); Quaternion rot = r.Quat(); Vector3 vel = r.Vec3();
                NetObj o;
                if (!ById.TryGetValue(id, out o) || !o.Alive || o.Attached) continue;
                if (!AcceptFrom(o, from, epoch)) { RejectedPackets++; continue; }
                if (o.HasRecvSeq && !SeqNewer(seq, o.LastRecvSeq)) continue;
                o.LastRecvSeq = seq; o.HasRecvSeq = true;
                o.LastOwnerActivity = Now;
                o.EnterRemote();
                o.Buf.Add(new Snapshot { Time = Now, Pos = pos, Rot = rot, Vel = vel });
                if (s.IsHost)
                    foreach (var p in s.Peers.Values)
                        if (p != from && p.Ready) AddStateToBatch(p, o, pos, rot, vel, seq);
            }
        }

        public void OnRestState(Peer from, NetReader r)
        {
            uint id = r.U32(); ushort epoch = r.U16(); ushort seq = r.U16();
            Vector3 pos = r.Vec3(); Quaternion rot = r.Quat();
            NetObj o;
            if (!ById.TryGetValue(id, out o) || !o.Alive || o.Attached) return;
            if (!AcceptFrom(o, from, epoch)) { RejectedPackets++; return; }
            if (o.HasRecvSeq && SeqNewer(o.LastRecvSeq, seq)) return;
            o.LastRecvSeq = seq; o.HasRecvSeq = true;
            if (!s.IsHost && (o.Tr.position - pos).sqrMagnitude > 0.01f && !o.RemoteActive) Corrections++;
            o.Snap(pos, rot);
            if (s.IsHost)
            {
                o.Seq = seq;
                var w = s.Begin(Msg.RestState);
                w.U32(o.Id); w.U16(o.Epoch); w.U16(seq); w.Vec3(pos); w.Quat(rot);
                s.Broadcast(w, true, from);
            }
        }

        // ================================================================ per-frame

        public void Update(NetObj held, NetObj vehicle)
        {
            if (!WorldReady || !s.Active) return;
            float now = Now;

            if (now >= nextScan)
            {
                nextScan = now + 2f;
                if (s.IsHost) HostScan(true);
                else if (pendingBinds.Count > 0) RetryPending();
            }

            // What we hold / drive must be ours and locked. Retry after refusals or lost replies.
            EnsureLocked(held, now);
            EnsureLocked(vehicle, now);
            foreach (var id in ForceLocked) { NetObj f; if (ById.TryGetValue(id, out f)) EnsureLocked(f, now); }

            foreach (var o in ById.Values)
            {
                if (!o.Alive) continue;

                if (o.Attached)
                {
                    // installed on both machines by the replicated Assembly FSM: game logic owns it now
                    if (o.RemoteActive) o.LeaveRemote();
                    o.Streaming = false;
                    if (o.Owner == Me && o.Locked && o != held) ReleaseLock(o);
                    continue;
                }

                if (o.Owner == Me && !o.PendingClaim)
                {
                    // grant arrived after we already let go -> drop the stale lock
                    if (o.Locked && o != held && o != vehicle && o.Kind != ObjKind.Ai && !ForceLocked.Contains(o.Id)) ReleaseLock(o);
                    if (o.Kind == ObjKind.Ai && !o.Go.activeInHierarchy) continue; // pooled / despawned car
                    StreamOwned(o, now);
                    continue;
                }

                if (o.RemoteActive)
                {
                    o.ApplyInterpolated(now);
                    // owner went quiet without a rest state (e.g. disconnect) - give it back to physics awake
                    float lastHeard = o.Buf.Count > 0 ? o.Buf.LastTime : o.RemoteSince;
                    if (!o.Locked && now - lastHeard > 3f) o.LeaveRemote(false);
                    continue;
                }

                // Free object that our local physics started moving (we pushed / drove into it):
                // ask to become its simulator instead of letting two simulations diverge.
                if (!o.PendingClaim && !o.Locked && o != held && o != vehicle && o.IsMovingLocally())
                {
                    var rb = o.Rb;
                    if (rb.velocity.sqrMagnitude > 0.25f && CausedHere(o)) Claim(o, false);
                }
                else if (o.PendingClaim && now - o.ClaimSentAt > 3f)
                {
                    o.PendingClaim = false; // host never answered; reconcile will fix the pose
                }
            }

            if (s.IsHost && now >= nextDigest)
            {
                nextDigest = now + 2f;
                SendDigest();
            }
        }

        /// <summary>Local player whose actions can push things (contact claims happen only near it).</summary>
        public Transform LocalPlayer;

        /// <summary>
        /// A parked car that starts moving far from the local player was not pushed by us: our copy
        /// diverged (part installed on it, physics settling after load). Claiming it would make the
        /// other machines follow our drift and their kinematic copy rips bolted parts off its joints.
        /// </summary>
        bool CausedHere(NetObj o)
        {
            if (o.Kind != ObjKind.Vehicle || LocalPlayer == null) return true;
            return (o.Tr.position - LocalPlayer.position).sqrMagnitude < 15f * 15f;
        }

        void EnsureLocked(NetObj o, float now)
        {
            if (o == null || !o.Alive) return;
            if (o.Owner == Me && o.Locked) return;
            if (o.PendingClaim || now - o.ClaimSentAt < 1f) return;
            Claim(o, true);
        }

        void StreamOwned(NetObj o, float now)
        {
            bool moving = o.IsMovingLocally();
            bool active = moving || o.Locked;
            if (active)
            {
                o.Streaming = true;
                if (moving) o.StillSince = now;
                if (now >= o.NextSend)
                {
                    bool changed = (o.Tr.position - o.LastSentPos).sqrMagnitude > 1e-6f ||
                                   Quaternion.Angle(o.Tr.rotation, o.LastSentRot) > 0.1f;
                    float interval = changed ? 0.05f : 0.5f;
                    o.Seq++;
                    QueueState(o, null);
                    o.LastSentPos = o.Tr.position; o.LastSentRot = o.Tr.rotation;
                    o.NextSend = now + interval;
                    if (s.IsHost && moving) o.LastOwnerActivity = now;
                }
            }
            else if (o.Streaming && now - o.StillSince > 0.5f)
            {
                o.Streaming = false;
                o.Seq++;
                SendRest(o, null);
            }
        }

        void RetryPending()
        {
            ResolvePass(false);
            if (pendingBinds.Count > 0) ResolvePass(true);
            if (pendingBinds.Count > 0) SpawnMissing();
        }

        /// <summary>
        /// Client: the host created an object at runtime (shop purchase, spawner FSM ...) and our world
        /// produced no matching copy within the grace period. Clone a same-named local object so both
        /// worlds contain it. Only our temporary copy of the host's save is affected.
        /// </summary>
        void SpawnMissing()
        {
            float now = Now;
            for (int i = pendingBinds.Count - 1; i >= 0; i--)
            {
                var b = pendingBinds[i];
                if (!b.Runtime || b.SpawnFailed || b.Kind != ObjKind.Item || now - b.RecvAt < SpawnGrace) continue;
                float until;
                if (breakingUntil.TryGetValue(b.Id, out until) && now < until) continue;
                var tpl = FindTemplate(b.Name);
                if (tpl == null)
                {
                    b.SpawnFailed = true; pendingBinds[i] = b;
                    Log.Warn("No template to clone for host object " + b.Name + " (id " + b.Id + ")");
                    continue;
                }
                var go = (GameObject)Object.Instantiate(tpl, b.Pos, b.Rot);
                go.name = b.Name;
                if (!go.activeSelf) go.SetActive(true);
                var rb = go.GetComponent<Rigidbody>();
                if (rb != null) { rb.isKinematic = false; rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                pendingBinds.RemoveAt(i);
                var o = Register(b.Id, go, b.Kind);
                ApplyBind(o, b);
                Spawned++;
                Log.Info("Cloned " + b.Name + " for host object " + b.Id + " (template " + PathOf(tpl.transform) + ")");
            }
        }

        /// <summary>"spoiled macaron box(itemx)" / "macaron box(Clone)" -> "macaron box"</summary>
        static string BareName(string n)
        {
            int i = n.IndexOf('(');
            if (i > 0) n = n.Substring(0, i);
            n = n.Trim().ToLowerInvariant();
            if (n.StartsWith("spoiled ")) n = n.Substring(8);
            return n;
        }

        GameObject FindTemplate(string name)
        {
            Collect(scanList);
            string bare = BareName(name);
            GameObject best = null; int bestScore = -1;
            foreach (var kv in scanList)
            {
                var go = kv.Key;
                if (kv.Value != ObjKind.Item) continue;
                int score;
                if (go.name == name) score = 4;
                else
                {
                    string other = BareName(go.name);
                    if (other == bare) score = 2;
                    else if (bare.Length >= 4 && other.Length >= 4 && (other.Contains(bare) || bare.Contains(other))) score = 0;
                    else continue;
                }
                if (go.transform.parent == null) score += 2; // loose copy: not installed / not inside a box
                var o = Find(go);
                if (o == null || !o.RemoteActive) score += 1;
                if (score > bestScore) { bestScore = score; best = go; }
            }
            if (best != null) return best;
            // inside something closed (gift package, box): inactive, so not a candidate - any loose-able copy will do
            foreach (var rb in Resources.FindObjectsOfTypeAll<Rigidbody>())
            {
                if (rb == null || rb.hideFlags != HideFlags.None || rb.gameObject.hideFlags != HideFlags.None) continue;
                var go = rb.gameObject;
                if (go.transform.root.gameObject.hideFlags != HideFlags.None || go.GetComponent<Joint>() != null) continue;
                if (go.name != name && BareName(go.name) != bare) continue;
                if (!go.CompareTag("PART") && !go.CompareTag("ITEM")) continue;
                return go;
            }
            return null;
        }

        void ResolvePass(bool loose)
        {
            candBuiltAt = -10;
            var copy = pendingBinds.ToArray();
            pendingBinds.Clear();
            foreach (var b in copy)
            {
                if (!TryResolve(b, loose)) pendingBinds.Add(b);
                else candBuiltAt = -10; // a candidate was consumed
            }
        }

        /// <summary>
        /// Self-test: pretend to be a client and resolve every registered object from what the host
        /// would send. Returns counts of correct, wrong and unresolved bindings.
        /// </summary>
        public void SelfTestBinding(out int ok, out int wrong, out int unresolved, List<string> wrongPaths)
        {
            ok = wrong = unresolved = 0;
            var probe = new ObjectSync(s);
            foreach (var o in ById.Values)
            {
                if (!o.Alive) continue;
                var b = new BindInfo
                {
                    Id = o.Id, Kind = o.Kind, Owner = Me, Path = PathOf(o.Tr), Name = o.Go.name,
                    Pos = o.Tr.position, Rot = o.Tr.rotation
                };
                if (!probe.TryResolve(b)) probe.pendingBinds.Add(b);
            }
            probe.ResolvePass(true);
            foreach (var o in ById.Values)
            {
                if (!o.Alive) continue;
                NetObj p;
                if (!probe.ById.TryGetValue(o.Id, out p)) unresolved++;
                else if (p.Go == o.Go) ok++;
                else { wrong++; if (wrongPaths.Count < 20) wrongPaths.Add(PathOf(o.Tr) + " -> " + PathOf(p.Tr)); }
            }
        }

        /// <summary>Client: all binds received - match leftovers that moved since the save.</summary>
        public void OnInitialSyncDone()
        {
            initialSyncDone = true;
            if (pendingBinds.Count == 0) { RemoveStale(); return; }
            int before = pendingBinds.Count;
            ResolvePass(true);
            // what is still missing was created by the host after its last save (spawns, clones):
            // our world will never make it by itself, so clone it now instead of after the grace period
            for (int i = 0; i < pendingBinds.Count; i++)
            {
                var b = pendingBinds[i];
                if (b.Kind != ObjKind.Item) continue;
                b.Runtime = true; b.RecvAt = Now - SpawnGrace;
                pendingBinds[i] = b;
            }
            SpawnMissing(); // templates may be among the stale objects removed next
            Log.Info("Loose bind pass resolved " + (before - pendingBinds.Count) + ", still unresolved " + pendingBinds.Count);
            foreach (var b in pendingBinds) Log.Dbg("  unresolved: " + b.Path);
            RemoveStale();
        }

        public int StaleRemoved, BrokenOff;
        readonly Dictionary<uint, float> breakingUntil = new Dictionary<uint, float>();

        /// <summary>
        /// The host's copy of a bolted part tore off its joint (crash, hard landing) and now lies loose;
        /// ours is still on. Break our joint too: the game's own joint-break logic detaches it here,
        /// and the next bind pass matches the loose copies.
        /// </summary>
        void BreakOff(GameObject part, BindInfo b)
        {
            if ((part.transform.position - b.Pos).sqrMagnitude > 4f * 4f) return; // a different part of that name
            float until;
            if (breakingUntil.TryGetValue(b.Id, out until) && Now < until) return;
            // the part's own removal logic (unparents, frees the trigger, saves state); joints of a held
            // (kinematic) car would never feel the force to break
            PlayMakerFSM removal = null;
            foreach (var pm in part.GetComponents<PlayMakerFSM>())
                if (pm.FsmName == "Removal" && pm.Fsm.GetState("Remove part") != null) removal = pm;
            if (removal != null) FsmSync.ForceState(removal.Fsm, "Remove part");
            else
            {
                var joints = part.GetComponents<Joint>();
                if (joints.Length == 0) return;
                foreach (var j in joints) Object.Destroy(j);
                part.transform.parent = null;
            }
            BrokenOff++;
            breakingUntil[b.Id] = Now + 10f; // don't clone a copy while ours comes off
            Log.Info("Breaking off " + PathOf(part.transform) + ": it came off on the host");
        }

        /// <summary>
        /// Client, after the initial sync: loose items and props that exist in our copy of the save but
        /// not in the host's world were used up / destroyed on the host after it saved (opened gift
        /// package, eaten food, sold junk). Remove them so both worlds hold the same objects.
        /// </summary>
        void RemoveStale()
        {
            Collect(scanList);
            foreach (var kv in scanList)
            {
                if (kv.Value != ObjKind.Item && kv.Value != ObjKind.Prop) continue;
                var go = kv.Key;
                if (go == null || byInstance.ContainsKey(go.GetInstanceID())) continue;
                bool boundAbove = false; // e.g. a part inside a bound box: the box owns it
                for (var t = go.transform.parent; t != null && !boundAbove; t = t.parent) boundAbove = byInstance.ContainsKey(t.gameObject.GetInstanceID());
                if (boundAbove) continue;
                Log.Dbg("Removing " + PathOf(go.transform) + " (not in the host's world)");
                Object.Destroy(go);
                StaleRemoved++;
            }
            if (StaleRemoved > 0) Log.Info("Removed " + StaleRemoved + " objects the host no longer has");
        }

        // ================================================================ reconciliation

        bool AtRest(NetObj o)
        {
            if (!o.Alive || o.RemoteActive || o.Streaming || o.Locked || o.PendingClaim || o.Attached) return false;
            var r = o.Rb;
            if (r == null || r.isKinematic) return false;
            return !o.IsMovingLocally();
        }

        static uint Mix(uint h, int v)
        {
            unchecked { h ^= (uint)v; h *= 16777619u; return h; }
        }

        static uint ObjHash(NetObj o)
        {
            var p = o.Tr.position;
            var q = o.Tr.rotation;
            if (q.w < 0) { q.x = -q.x; q.y = -q.y; q.z = -q.z; q.w = -q.w; }
            uint h = 2166136261u;
            h = Mix(h, (int)o.Id);
            h = Mix(h, Mathf.RoundToInt(p.x * 5f));
            h = Mix(h, Mathf.RoundToInt(p.y * 5f));
            h = Mix(h, Mathf.RoundToInt(p.z * 5f));
            h = Mix(h, Mathf.RoundToInt(q.x * 10f));
            h = Mix(h, Mathf.RoundToInt(q.y * 10f));
            h = Mix(h, Mathf.RoundToInt(q.z * 10f));
            return h;
        }

        void ComputeDigest(uint[] hashes, ushort[] counts)
        {
            for (int i = 0; i < Buckets; i++) { hashes[i] = 0; counts[i] = 0; }
            foreach (var o in ById.Values)
            {
                if (!AtRest(o)) continue;
                int b = (int)(o.Id % Buckets);
                hashes[b] ^= ObjHash(o);
                counts[b]++;
            }
        }

        readonly bool[] unresolvedBucket = new bool[Buckets];
        readonly uint[] dh = new uint[Buckets];
        readonly ushort[] dc = new ushort[Buckets];

        void SendDigest()
        {
            ComputeDigest(dh, dc);
            var w = s.Begin(Msg.Digest);
            for (int i = 0; i < Buckets; i++) { w.U32(dh[i]); w.U16(dc[i]); }
            s.Broadcast(w, false);
        }

        public void OnDigest(NetReader r)
        {
            ComputeDigest(dh, dc);
            float now = Now;
            for (int i = 0; i < Buckets; i++) unresolvedBucket[i] = false;
            foreach (var b in pendingBinds) unresolvedBucket[b.Id % Buckets] = true;
            for (int i = 0; i < Buckets; i++)
            {
                uint h = r.U32(); ushort c = r.U16();
                if (unresolvedBucket[i]) continue; // can never match while an object there is unbound
                if (h == dh[i] && c == dc[i]) { mismatchStreak[i] = 0; continue; }
                if (++mismatchStreak[i] < 2 || now - lastResyncReq[i] < 5f) continue;
                lastResyncReq[i] = now;
                mismatchStreak[i] = 0;
                ResyncRequests++;
                var w = s.Begin(Msg.ResyncReq); w.U8((byte)i);
                s.SendToHost(w, true);
                // we are authoritative for what we own: push it to the host
                foreach (var o in ById.Values)
                    if (o.Id % Buckets == i && o.Owner == Me && AtRest(o)) { o.Seq++; SendRest(o, null); }
            }
        }

        public void OnResyncReq(Peer from, NetReader r)
        {
            int bucket = r.U8();
            if (bucket >= Buckets) return;
            int sent = 0;
            foreach (var o in ById.Values)
            {
                if (o.Id % Buckets != bucket || !o.Alive || o.Owner == from.Id.m_SteamID) continue;
                if (!AtRest(o)) continue;
                SendOwn(o, from);
                SendRest(o, from);
                sent++;
            }
            Log.Dbg("Resync bucket " + bucket + " for " + from.Name + ": " + sent + " objects");
        }
    }
}
