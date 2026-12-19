using System.Collections.Generic;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Item: PART/ITEM tagged loose object. Vehicle: drivable car. Ai: AI traffic / NPC car, always
    /// simulated by the host and followed by clients. Prop: any other loose physics object.
    /// </summary>
    enum ObjKind : byte { Item = 1, Vehicle = 2, Ai = 3, Prop = 4 }

    struct Snapshot
    {
        public float Time;      // local receive time
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
    }

    /// <summary>Snapshot interpolation buffer rendered a fixed delay behind real time.</summary>
    sealed class InterpBuffer
    {
        readonly List<Snapshot> snaps = new List<Snapshot>(32);
        public const float Delay = 0.1f;
        const float MaxExtrapolate = 0.25f;

        public int Count { get { return snaps.Count; } }
        public float LastTime { get { return snaps.Count == 0 ? -1 : snaps[snaps.Count - 1].Time; } }
        public void Clear() { snaps.Clear(); }

        public void Add(Snapshot s)
        {
            snaps.Add(s);
            if (snaps.Count > 32) snaps.RemoveAt(0);
        }

        public bool Sample(float now, out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero; rot = Quaternion.identity;
            if (snaps.Count == 0) return false;
            float t = now - Delay;

            // drop samples that are fully in the past (keep one before t)
            while (snaps.Count >= 2 && snaps[1].Time <= t) snaps.RemoveAt(0);

            var a = snaps[0];
            if (snaps.Count == 1 || t <= a.Time)
            {
                if (t > a.Time)
                {
                    float dt = Mathf.Min(t - a.Time, MaxExtrapolate);
                    pos = a.Pos + a.Vel * dt;
                }
                else pos = a.Pos;
                rot = a.Rot;
                return true;
            }
            var b = snaps[1];
            float span = b.Time - a.Time;
            float k = span > 1e-4f ? Mathf.Clamp01((t - a.Time) / span) : 1f;
            pos = Vector3.Lerp(a.Pos, b.Pos, k);
            rot = Quaternion.Slerp(a.Rot, b.Rot, k);
            return true;
        }
    }

    /// <summary>
    /// One networked physics object. Exactly one peer (Owner) simulates it at any time;
    /// everyone else either leaves it asleep at the agreed rest pose or follows the owner's
    /// stream kinematically. Epoch increases on every ownership change so stale packets from
    /// a previous owner can never be applied (prevents the "two peers fight over an object" desync).
    /// </summary>
    sealed class NetObj
    {
        public uint Id;
        public ObjKind Kind;
        public GameObject Go;
        public Transform Tr;

        // ownership (authoritative copy lives on host)
        public ulong Owner;
        public ushort Epoch;
        public bool Locked;           // held / driven: cannot be stolen by contact
        public bool PendingClaim;     // we asked host for ownership, not answered yet
        public float ClaimSentAt;
        public bool PendingLock;

        // remote following
        public bool RemoteActive;
        public readonly InterpBuffer Buf = new InterpBuffer();
        public ushort LastRecvSeq;
        public bool HasRecvSeq;
        bool forcedKinematic;
        bool savedKinematic;
        Rigidbody forcedRb;
        Transform forcedParent;
        public float RemoteSince;

        // local sending
        public ushort Seq;
        public float NextSend;
        public bool Streaming;        // we've been sending moving states
        public float StillSince;
        public Vector3 LastSentPos;
        public Quaternion LastSentRot;
        public float LastOwnerActivity; // host: last time owner streamed a moving state

        Rigidbody rb;
        public Rigidbody Rb
        {
            get
            {
                if (rb == null && Go != null) rb = Go.GetComponent<Rigidbody>();
                return rb;
            }
        }

        public bool Alive { get { return Go != null; } }

        /// <summary>
        /// Loose part/item that the game has installed onto something (car, engine, fuse box).
        /// The game drives its transform from then on; we must not stream, follow or snap it.
        /// Installed parts lose their PART tag and get a parent; detaching restores both.
        /// </summary>
        public bool Attached
        {
            get
            {
                return Kind == ObjKind.Item && Tr != null && Tr.parent != null &&
                       !Go.CompareTag("PART") && !Go.CompareTag("ITEM");
            }
        }

        public bool IsMovingLocally()
        {
            var r = Rb;
            if (r == null || r.isKinematic || r.IsSleeping()) return false;
            return r.velocity.sqrMagnitude > 0.0025f || r.angularVelocity.sqrMagnitude > 0.01f;
        }

        public void EnterRemote()
        {
            if (RemoteActive) return;
            RemoteActive = true;
            RemoteSince = Time.realtimeSinceStartup;
            var r = Rb;
            if (r != null && !forcedKinematic)
            {
                savedKinematic = r.isKinematic;
                forcedRb = r;
                forcedParent = Tr != null ? Tr.parent : null;
                r.isKinematic = true;
                forcedKinematic = true;
            }
            HoldJoints();
        }

        // A followed car is moved kinematically: its bolted parts (joints with a break force) would be
        // torn off by the teleport-like motion. Only the simulating owner may break them.
        Joint[] heldJoints; float[] heldForce, heldTorque;

        void HoldJoints()
        {
            if (Kind != ObjKind.Vehicle || Go == null || heldJoints != null) return;
            heldJoints = Go.GetComponentsInChildren<Joint>(true);
            heldForce = new float[heldJoints.Length]; heldTorque = new float[heldJoints.Length];
            for (int i = 0; i < heldJoints.Length; i++)
            {
                var j = heldJoints[i];
                heldForce[i] = j.breakForce; heldTorque[i] = j.breakTorque;
                j.breakForce = Mathf.Infinity; j.breakTorque = Mathf.Infinity;
            }
        }

        void ReleaseJoints()
        {
            if (heldJoints == null) return;
            for (int i = 0; i < heldJoints.Length; i++)
            {
                var j = heldJoints[i];
                if (j == null || float.IsInfinity(j.breakForce) == false) continue; // replaced / changed by the game
                j.breakForce = heldForce[i]; j.breakTorque = heldTorque[i];
            }
            heldJoints = null;
        }

        /// <param name="settle">true: we are at an agreed rest pose, stop and sleep.
        /// false: owner vanished mid-motion, hand the object back to physics awake.</param>
        public void LeaveRemote(bool settle = true)
        {
            RemoteActive = false;
            Buf.Clear();
            ReleaseJoints();
            var r = Rb;
            // Only restore if the game did not swap the rigidbody or re-parent the object
            // (part installed/detached) while we were following it - otherwise our saved flag is stale.
            bool sameBody = r != null && r == forcedRb && Tr != null && Tr.parent == forcedParent;
            if (forcedKinematic && sameBody)
            {
                r.isKinematic = savedKinematic;
                if (!r.isKinematic)
                {
                    if (settle)
                    {
                        r.velocity = Vector3.zero;
                        r.angularVelocity = Vector3.zero;
                        r.Sleep();
                    }
                    else r.WakeUp();
                }
            }
            forcedKinematic = false;
            forcedRb = null;
            forcedParent = null;
        }

        /// <summary>Hard-set the agreed pose (used for rest states and resyncs).</summary>
        public void Snap(Vector3 pos, Quaternion rot)
        {
            if (RemoteActive) LeaveRemote();
            if (Tr == null || Attached) return;
            var r = Rb;
            if (Tr.parent != null && (r == null || r.isKinematic)) return; // installed / attached part: game owns its transform
            Tr.position = pos;
            Tr.rotation = rot;
            if (r != null && !r.isKinematic)
            {
                r.velocity = Vector3.zero;
                r.angularVelocity = Vector3.zero;
                r.Sleep();
            }
        }

        public void ApplyInterpolated(float now)
        {
            Vector3 p; Quaternion q;
            if (Tr != null && Buf.Sample(now, out p, out q))
            {
                Tr.position = p;
                Tr.rotation = q;
            }
        }
    }
}
