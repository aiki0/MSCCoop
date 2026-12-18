using System.Collections.Generic;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Host-authoritative NPC people (walkers, villagers, shop keepers ...). They are not physics
    /// objects: their FSMs move a chain of transforms (Walker / Pivot / Char). The host streams the
    /// local pose and active flag of every transform in that chain; clients override their own
    /// copies every LateUpdate so all players see the same people in the same places.
    /// </summary>
    sealed class NpcSync
    {
        readonly Session s;

        // where NPC people live (AI drivers inside TRAFFIC cars ride along with the car sync)
        static readonly string[] Roots = { "HUMANS", "STORE", "JOBS", "PERAJARVI", "DANCEHALL", "INSPECTION", "REPAIRSHOP", "YARD", "COPS" };

        sealed class Node
        {
            public Transform T; public string Path;
            public Vector3 LastPos; public Quaternion LastRot; public bool LastActive;
            // client
            public bool Has; public Vector3 Pos; public Quaternion Rot; public bool Active; public float RecvAt;
        }

        readonly List<Node> nodes = new List<Node>();
        readonly Dictionary<string, Node> byPath = new Dictionary<string, Node>();
        float nextSend, nextRebuild, nextFull;
        public int Tracked, Sent, Applied, Missing;

        public NpcSync(Session session) { s = session; }

        public void Reset() { nodes.Clear(); byPath.Clear(); nextRebuild = 0; }

        /// <summary>Add NPC transforms that appeared, drop destroyed ones; existing nodes keep their received pose.</summary>
        void Rebuild()
        {
            nodes.RemoveAll(n => n.T == null);
            byPath.Clear();
            foreach (var n in nodes) byPath[n.Path] = n;
            var roots = new HashSet<string>(Roots);
            var seen = new HashSet<Transform>();
            foreach (var smr in Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>())
            {
                if (smr == null || smr.hideFlags != HideFlags.None || smr.sharedMesh == null) continue;
                if (!smr.sharedMesh.name.StartsWith("bodymesh")) continue;
                var root = smr.transform.root;
                if (!roots.Contains(root.name) || root.gameObject.hideFlags != HideFlags.None) continue;
                if (ObjectSync.PathOf(smr.transform).Contains("RagDoll")) continue;
                // the chain from the body up to (not including) the scene root
                for (var t = smr.transform.parent; t != null && t != root; t = t.parent)
                {
                    if (!seen.Add(t)) break;
                    string p = ObjectSync.PathOf(t);
                    if (byPath.ContainsKey(p)) continue;
                    var n = new Node { T = t, Path = p, LastActive = t.gameObject.activeSelf };
                    n.LastPos = t.localPosition; n.LastRot = t.localRotation;
                    if (byPath.ContainsKey(n.Path)) continue; // ambiguous duplicate names: skip
                    nodes.Add(n); byPath[n.Path] = n;
                }
            }
            Tracked = nodes.Count;
        }

        // ------------------------------------------------------------ host

        public void Update()
        {
            if (!s.Active) return;
            float now = Time.realtimeSinceStartup;
            if (now >= nextRebuild) { nextRebuild = now + 15f; Rebuild(); }
            if (!s.IsHost || now < nextSend) return;
            nextSend = now + 0.1f;
            // every few seconds everything: standing NPCs and anything a delta missed get corrected
            bool full = now >= nextFull;
            if (full) nextFull = now + 3f;

            var w = s.Begin(Msg.NpcStates);
            int countPos = w.Length; w.U16(0);
            int count = 0;
            foreach (var n in nodes)
            {
                if (n.T == null) continue;
                bool act = n.T.gameObject.activeSelf;
                var p = n.T.localPosition; var r = n.T.localRotation;
                if (!full && act == n.LastActive && (p - n.LastPos).sqrMagnitude < 1e-4f && Quaternion.Angle(r, n.LastRot) < 0.5f) continue;
                if (w.Length + n.Path.Length + 40 > 60 * 1024) break; // next round
                n.LastActive = act; n.LastPos = p; n.LastRot = r;
                w.Str(n.Path); w.Bool(act); w.Vec3(p); w.Quat(r);
                count++;
            }
            if (count == 0) return;
            w.Buffer[countPos] = (byte)count; w.Buffer[countPos + 1] = (byte)(count >> 8);
            s.Broadcast(w, true);
            Sent += count;
        }

        /// <summary>Host: everything, for a client that just joined.</summary>
        public void SendFull(Peer p)
        {
            Rebuild();
            int i = 0;
            while (i < nodes.Count)
            {
                var w = s.Begin(Msg.NpcStates);
                int countPos = w.Length; w.U16(0);
                int count = 0;
                for (; i < nodes.Count && w.Length < 32 * 1024; i++)
                {
                    var n = nodes[i];
                    if (n.T == null) continue;
                    w.Str(n.Path); w.Bool(n.T.gameObject.activeSelf); w.Vec3(n.T.localPosition); w.Quat(n.T.localRotation);
                    count++;
                }
                w.Buffer[countPos] = (byte)count; w.Buffer[countPos + 1] = (byte)(count >> 8);
                s.Send(p, w, true);
            }
        }

        // ------------------------------------------------------------ client

        public void OnNpcStates(NetReader r)
        {
            int n = r.U16();
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < n; i++)
            {
                string path = r.Str(); bool act = r.Bool(); var p = r.Vec3(); var q = r.Quat();
                Node node;
                if (!byPath.TryGetValue(path, out node)) { Missing++; continue; }
                node.Has = true; node.Active = act; node.Pos = p; node.Rot = q; node.RecvAt = now;
                Applied++;
            }
        }

        /// <summary>Client: after the NPC FSMs / animations moved our copies, put them where the host has them.</summary>
        public void LateUpdate()
        {
            if (!s.IsClient) return;
            float k = Mathf.Clamp01(Time.deltaTime * 12f);
            foreach (var n in nodes)
            {
                if (!n.Has || n.T == null) continue;
                if (n.T.gameObject.activeSelf != n.Active) n.T.gameObject.SetActive(n.Active);
                if ((n.T.localPosition - n.Pos).sqrMagnitude > 4f) n.T.localPosition = n.Pos; // teleport
                else n.T.localPosition = Vector3.Lerp(n.T.localPosition, n.Pos, k);
                n.T.localRotation = Quaternion.Slerp(n.T.localRotation, n.Rot, k);
            }
        }

        public Transform FindMoving(out string path)
        {
            path = null;
            foreach (var n in nodes)
                if (n.T != null && n.T.gameObject.activeInHierarchy && (n.T.localPosition - n.LastPos).sqrMagnitude >= 0f && n.T.name != "Char")
                { path = n.Path; return n.T; }
            return null;
        }

        public Transform Find(string path) { Node n; return byPath.TryGetValue(path, out n) ? n.T : null; }
    }
}
