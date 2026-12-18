using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>Reads what the local player is doing from the game (position, held object, vehicle).</summary>
    sealed class LocalPlayer
    {
        public GameObject Player;
        public Transform Head;
        FsmGameObject pickedObject;
        FsmString currentVehicle;
        string lastVehicleName = null;
        NetObj cachedVehicle;

        public bool Valid { get { return Player != null && Head != null; } }
        public void ResetVehicleCache() { lastVehicleName = null; cachedVehicle = null; }

        public void Find()
        {
            Player = GameObject.Find("PLAYER");
            if (Player == null) { Log.Warn("PLAYER not found"); return; }
            Head = Player.transform.Find("Pivot/AnimPivot/Camera/FPSCamera");
            if (Head == null && Camera.main != null) Head = Camera.main.transform;

            pickedObject = null;
            foreach (var fsm in Player.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (fsm.FsmName != "PickUp") continue;
                var v = fsm.FsmVariables.FindFsmGameObject("PickedObject");
                if (v != null) { pickedObject = v; break; }
            }
            if (pickedObject == null) Log.Warn("PickUp/PickedObject FSM variable not found - held-item ownership disabled");

            currentVehicle = PlayMakerGlobals.Instance.Variables.FindFsmString("PlayerCurrentVehicle");
            if (currentVehicle == null) Log.Warn("Global PlayerCurrentVehicle not found - vehicle ownership by proximity disabled");
            Log.Info("Local player found, head=" + (Head != null ? Head.name : "null"));
        }

        public GameObject Held
        {
            get { return pickedObject != null ? pickedObject.Value : null; }
        }

        /// <summary>Vehicle root the player is driving, matched from the game's global vehicle name.</summary>
        public NetObj CurrentVehicle(ObjectSync objs)
        {
            if (currentVehicle == null) return null;
            string v = currentVehicle.Value;
            if (v == lastVehicleName && (cachedVehicle == null || cachedVehicle.Alive)) return cachedVehicle;
            if (v != lastVehicleName) Log.Dbg("PlayerCurrentVehicle = '" + v + "'");
            lastVehicleName = v;
            cachedVehicle = null;
            if (string.IsNullOrEmpty(v)) return null;
            string key = v.ToUpperInvariant();
            foreach (var o in objs.ById.Values)
                if (o.Kind == ObjKind.Vehicle && o.Alive && o.Go.name.ToUpperInvariant().Contains(key)) { cachedVehicle = o; break; }
            return cachedVehicle;
        }
    }

    sealed class RemotePlayer
    {
        public ulong Id;
        public string Name;
        public GameObject Root;
        Transform head;
        readonly InterpBuffer buf = new InterpBuffer();
        public uint VehicleId;
        public PlayerModel.Body Body;
        Vector3 localHead; float localYaw;
        public float LastRecv;
        ushort lastSeq; bool hasSeq;

        static readonly Color[] Palette =
        {
            new Color(0.9f, 0.3f, 0.3f), new Color(0.3f, 0.6f, 0.95f), new Color(0.35f, 0.85f, 0.4f),
            new Color(0.95f, 0.8f, 0.25f), new Color(0.75f, 0.4f, 0.9f), new Color(0.95f, 0.55f, 0.2f)
        };

        public RemotePlayer(ulong id, string name)
        {
            Id = id; Name = name;
            Root = new GameObject("CoopPlayer_" + id);
            Body = PlayerModel.Create(Root.transform);
            if (Body != null)
            {
                head = new GameObject("Head").transform;
                head.SetParent(Root.transform, false);
                return;
            }
            Log.Warn("No MSC character model found, using a simple avatar for " + name);
            var color = Palette[(int)(id % (ulong)Palette.Length)];
            var shader = Shader.Find("Diffuse") ?? Shader.Find("Legacy Shaders/Diffuse") ?? Shader.Find("Standard");
            Material mat = null;
            if (shader != null) mat = new Material(shader) { color = color };

            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            Object.Destroy(body.GetComponent<Collider>());
            body.transform.SetParent(Root.transform, false);
            body.transform.localScale = new Vector3(0.45f, 0.8f, 0.45f);
            body.transform.localPosition = new Vector3(0, -0.85f, 0);
            if (mat != null) body.GetComponent<Renderer>().material = mat;

            var h = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            Object.Destroy(h.GetComponent<Collider>());
            h.transform.SetParent(Root.transform, false);
            h.transform.localScale = Vector3.one * 0.25f;
            if (mat != null) h.GetComponent<Renderer>().material = mat;
            head = h.transform;

            var nose = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.Destroy(nose.GetComponent<Collider>());
            nose.transform.SetParent(h.transform, false);
            nose.transform.localScale = new Vector3(0.3f, 0.3f, 0.6f);
            nose.transform.localPosition = new Vector3(0, 0, 0.5f);
            if (mat != null) nose.GetComponent<Renderer>().material = mat;
        }

        public void OnState(ushort seq, Vector3 headPos, float yaw, float pitch, uint vehicleId)
        {
            if (hasSeq && (short)(seq - lastSeq) <= 0) return;
            lastSeq = seq; hasSeq = true;
            LastRecv = Time.realtimeSinceStartup;
            if (vehicleId != VehicleId) buf.Clear();
            VehicleId = vehicleId;
            if (vehicleId != 0) { localHead = headPos; localYaw = yaw; }
            else buf.Add(new Snapshot { Time = Time.realtimeSinceStartup, Pos = headPos, Rot = Quaternion.Euler(0, yaw, 0) });
            head.localRotation = Quaternion.Euler(pitch, 0, 0);
        }

        public void Update(ObjectSync objs)
        {
            Move(objs);
            if (Body != null) Body.Animate(Root.transform.position, VehicleId != 0);
        }

        void Move(ObjectSync objs)
        {
            if (VehicleId != 0)
            {
                NetObj v;
                if (objs.ById.TryGetValue(VehicleId, out v) && v.Alive)
                {
                    // ride along with our view of the vehicle so driver and car never drift apart
                    Root.transform.position = v.Tr.TransformPoint(localHead);
                    Root.transform.rotation = v.Tr.rotation * Quaternion.Euler(0, localYaw, 0);
                    return;
                }
            }
            Vector3 p; Quaternion q;
            if (buf.Sample(Time.realtimeSinceStartup, out p, out q))
            {
                Root.transform.position = p;
                Root.transform.rotation = q;
            }
        }

        public void Destroy() { if (Root != null) Object.Destroy(Root); }

        public Vector3 TagPosition { get { return Root.transform.position + Vector3.up * 0.35f; } }
    }

    /// <summary>Player state exchange + avatars.</summary>
    sealed class Players
    {
        readonly Session s;
        public readonly LocalPlayer Local = new LocalPlayer();
        public readonly Dictionary<ulong, RemotePlayer> Remote = new Dictionary<ulong, RemotePlayer>();
        float nextSend;
        ushort seq;

        public Players(Session session) { s = session; }

        public void Clear()
        {
            foreach (var p in Remote.Values) p.Destroy();
            Remote.Clear();
        }

        public void Remove(ulong id)
        {
            RemotePlayer p;
            if (Remote.TryGetValue(id, out p)) { p.Destroy(); Remote.Remove(id); }
        }

        readonly List<ulong> stale = new List<ulong>();

        public void Update(ObjectSync objs, NetObj vehicle)
        {
            float t = Time.realtimeSinceStartup;
            stale.Clear();
            foreach (var p in Remote.Values)
            {
                if (t - p.LastRecv > 5f) stale.Add(p.Id); // left, or late packet resurrected a ghost
                else p.Update(objs);
            }
            foreach (var id in stale) Remove(id);
            if (!s.Active || !Local.Valid) return;

            float now = Time.realtimeSinceStartup;
            if (now < nextSend) return;
            nextSend = now + 1f / 15f;

            Vector3 head = Local.Head.position;
            float yaw = Local.Head.eulerAngles.y;
            float pitch = Local.Head.eulerAngles.x;
            uint vid = 0;
            if (vehicle != null && vehicle.Alive)
            {
                vid = vehicle.Id;
                head = vehicle.Tr.InverseTransformPoint(head);
                yaw = (Quaternion.Inverse(vehicle.Tr.rotation) * Local.Head.rotation).eulerAngles.y;
            }
            var w = s.Begin(Msg.PlayerState);
            w.U64(s.LocalId); w.U16(++seq); w.Vec3(head); w.F32(yaw); w.F32(pitch); w.U32(vid);
            if (s.IsHost) s.Broadcast(w, false);
            else s.SendToHost(w, false);
        }

        public void OnPlayerState(Peer from, NetReader r)
        {
            ulong id = r.U64();
            if (s.IsHost) id = from.Id.m_SteamID; // never trust the claimed id
            ushort sq = r.U16(); Vector3 head = r.Vec3(); float yaw = r.F32(); float pitch = r.F32(); uint vid = r.U32();
            if (id == s.LocalId) return;

            RemotePlayer p;
            if (!Remote.TryGetValue(id, out p))
            {
                string name = s.NameOf(id);
                p = new RemotePlayer(id, name);
                Remote[id] = p;
                Log.Info("Avatar created for " + name);
            }
            p.OnState(sq, head, yaw, pitch, vid);

            if (s.IsHost)
            {
                var w = s.Begin(Msg.PlayerState);
                w.U64(id); w.U16(sq); w.Vec3(head); w.F32(yaw); w.F32(pitch); w.U32(vid);
                s.Broadcast(w, false, from);
            }
        }

        public void OnGUI()
        {
            var cam = Camera.main;
            if (cam == null) return;
            foreach (var p in Remote.Values)
            {
                if (p.Root == null) continue;
                Vector3 sp = cam.WorldToScreenPoint(p.TagPosition);
                if (sp.z <= 0 || sp.z > 150f) continue;
                var rect = new Rect(sp.x - 75, Screen.height - sp.y - 20, 150, 20);
                GUI.Label(rect, p.Name, nameStyle ?? (nameStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold }));
            }
        }

        static GUIStyle nameStyle;
    }
}
