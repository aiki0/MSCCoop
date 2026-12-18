using System;
using System.Collections.Generic;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Passenger seats and riding on the tractor trailer (mod-level, the game has no passenger seats).
    /// The local PLAYER is frozen (CharacterController + movement scripts off) and moved with the
    /// vehicle every LateUpdate; mouse look keeps working. Others see it through the normal player
    /// state: while riding, the head is sent relative to the vehicle (same path as a driver).
    /// The rider never claims the vehicle: the driver (or whoever simulates it) keeps ownership.
    /// </summary>
    sealed class Ride
    {
        public const KeyCode Key = KeyCode.Y; // free in MSC's default bindings (F = Use, Return = DrivingMode)
        const float SeatReach = 2.2f;

        readonly LocalPlayer lp;
        readonly ObjectSync objs;

        public NetObj Vehicle;       // what we ride (null = not riding)
        public bool Seated;          // seat (true) or standing on a deck (false)
        public Vector3 LocalPos;     // PLAYER root position in the vehicle's local space
        Quaternion lastVehRot;
        CharacterController cc;
        readonly List<Behaviour> disabled = new List<Behaviour>();
        bool ccWasEnabled;
        float feetOffset = 1f;
        string hint;
        NetObj candidate; bool candidateSeat; Vector3 candidateFeet;
        static bool loggedComponents;

        public Ride(LocalPlayer local, ObjectSync objectSync) { lp = local; objs = objectSync; }

        public bool Active { get { return Vehicle != null; } }
        public string Hint { get { return hint; } }
        public float FeetOffset { get { return feetOffset; } }

        // ------------------------------------------------------------ anchors

        static readonly Dictionary<int, Vector3> seatCache = new Dictionary<int, Vector3>();

        public static bool IsTrailer(NetObj o) { return o != null && o.Go != null && o.Go.name.StartsWith("FLATBED", StringComparison.Ordinal); }

        static Transform FindDeep(Transform t, string name)
        {
            if (t.name == name) return t;
            for (int i = 0; i < t.childCount; i++)
            {
                var r = FindDeep(t.GetChild(i), name);
                if (r != null) return r;
            }
            return null;
        }

        /// <summary>Passenger head position in the vehicle's local space (identical on every machine).</summary>
        public static Vector3 SeatHeadLocal(NetObj v)
        {
            Vector3 p;
            int key = v.Go.GetInstanceID();
            if (seatCache.TryGetValue(key, out p)) return p;
            var pivot = FindDeep(v.Tr, "DriverHeadPivot");
            if (pivot != null)
            {
                var d = v.Tr.InverseTransformPoint(pivot.position);
                string n = v.Go.name.ToUpperInvariant();
                if (Mathf.Abs(d.x) > 0.2f) p = new Vector3(-d.x, d.y, d.z);                    // car: mirror the driver
                else if (n.Contains("JONNEZ")) p = new Vector3(d.x, d.y + 0.05f, d.z - 0.55f); // moped: behind the rider
                else p = new Vector3(d.x + 0.6f, d.y - 0.05f, d.z + 0.15f);                     // tractor: on the right fender
            }
            else
            {
                var b = LocalBounds(v);
                p = new Vector3(b.center.x + b.extents.x * 0.35f, b.center.y + b.extents.y * 0.4f, b.center.z);
            }
            seatCache[key] = p;
            return p;
        }

        /// <summary>Forward direction of the driver's seat in the vehicle's local space.</summary>
        public static Vector3 SeatForwardLocal(NetObj v)
        {
            var pivot = FindDeep(v.Tr, "DriverHeadPivot");
            return pivot != null ? v.Tr.InverseTransformDirection(pivot.forward) : Vector3.forward;
        }

        /// <summary>Diagnostics: the driver pivot tree (local positions in vehicle space).</summary>
        public static string Describe(NetObj v)
        {
            var pivot = FindDeep(v.Tr, "DriverHeadPivot");
            if (pivot == null) return v.Go.name + ": no DriverHeadPivot";
            var sb = new System.Text.StringBuilder(v.Go.name + ":");
            Describe(v, pivot, 0, sb);
            foreach (var n in new[] { "pivot_seat_driver", "pivot_seat_passenger", "PlayerTrigger", "DriveTrigger" })
            {
                var t = FindDeep(v.Tr, n);
                if (t != null) sb.Append(" | ").Append(n).Append(' ').Append(v.Tr.InverseTransformPoint(t.position).ToString("F2"));
            }
            return sb.ToString();
        }

        static void Describe(NetObj v, Transform t, int depth, System.Text.StringBuilder sb)
        {
            sb.Append(" ").Append(new string('>', depth)).Append(t.name).Append(v.Tr.InverseTransformPoint(t.position).ToString("F2"))
              .Append(" fwd").Append(v.Tr.InverseTransformDirection(t.forward).ToString("F1"));
            if (depth >= 4) return;
            for (int i = 0; i < t.childCount && i < 6; i++) Describe(v, t.GetChild(i), depth + 1, sb);
        }

        /// <summary>Solid colliders of the vehicle in its local space.</summary>
        public static Bounds LocalBounds(NetObj v)
        {
            bool any = false; var b = new Bounds();
            foreach (var c in v.Go.GetComponentsInChildren<Collider>())
            {
                if (c.isTrigger || !c.enabled) continue;
                var wb = c.bounds;
                for (int i = 0; i < 8; i++)
                {
                    var corner = wb.center + Vector3.Scale(wb.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    var lc = v.Tr.InverseTransformPoint(corner);
                    if (!any) { b = new Bounds(lc, Vector3.zero); any = true; } else b.Encapsulate(lc);
                }
            }
            if (!any) b = new Bounds(Vector3.up, new Vector3(1.6f, 1.4f, 3.5f));
            return b;
        }

        // ------------------------------------------------------------ update

        public void Update(NetObj driving, bool active, bool menuOpen)
        {
            hint = null; candidate = null;
            if (!lp.Valid || !lp.Player.activeInHierarchy) { if (Active) End(false); return; }
            if (Active)
            {
                if (!active || !Vehicle.Alive) { End(Vehicle.Alive); return; }
                if (driving != null) { End(false); return; }           // the game seated us as a driver
                hint = "[" + Key + "] Poistu kyydistä";
                if (!menuOpen && Input.GetKeyDown(Key)) End(true);
                return;
            }
            if (!active || driving != null) return;
            FindCandidate();
            if (candidate == null) return;
            hint = "[" + Key + "] " + (candidateSeat ? "Istu kyytiin" : "Nouse kärryyn");
            if (!menuOpen && Input.GetKeyDown(Key))
            {
                if (candidateSeat) StartSeat(candidate); else StartStanding(candidate, candidateFeet);
            }
        }

        void FindCandidate()
        {
            Vector3 head = lp.Head.position;
            // standing on the trailer deck?
            // (Unity 5.0 raycasts also hit triggers: take the nearest solid hit)
            float nearest = float.MaxValue; RaycastHit floor = new RaycastHit(); bool any = false;
            var playerRoot = lp.Player.transform.root;
            foreach (var h in Physics.RaycastAll(lp.Player.transform.position + Vector3.up * 0.2f, Vector3.down, 2.5f))
            {
                if (h.collider.isTrigger || h.collider.transform.root == playerRoot) continue;
                if (h.distance < nearest) { nearest = h.distance; floor = h; any = true; }
            }
            if (any)
            {
                var o = objs.Find(floor.collider.transform.root.gameObject);
                if (IsTrailer(o)) { candidate = o; candidateSeat = false; candidateFeet = floor.point; return; }
            }
            float best = SeatReach;
            foreach (var o in objs.ById.Values)
            {
                if (o.Kind != ObjKind.Vehicle || !o.Alive || IsTrailer(o) || !o.Go.activeInHierarchy) continue;
                float d = (o.Tr.TransformPoint(SeatHeadLocal(o)) - head).magnitude;
                if (d < best) { best = d; candidate = o; candidateSeat = true; }
            }
        }

        public void StartSeat(NetObj v)
        {
            if (Active) End(false);
            Freeze();
            // face where the driver faces (SATSUMA's model points -Z, the other cars +Z)
            var fwd = Vector3.ProjectOnPlane(v.Tr.TransformDirection(SeatForwardLocal(v)), Vector3.up);
            if (fwd.sqrMagnitude > 1e-4f) lp.Player.transform.rotation = Quaternion.LookRotation(fwd.normalized);
            var headOffset = lp.Head.position - lp.Player.transform.position;
            Vector3 seatHead = v.Tr.TransformPoint(SeatHeadLocal(v));
            Begin(v, true, v.Tr.InverseTransformPoint(seatHead - headOffset));
        }

        /// <summary>Stand on a deck at <paramref name="feet"/> (world point on its surface).</summary>
        public void StartStanding(NetObj v, Vector3 feet)
        {
            if (Active) End(false);
            Freeze();
            Begin(v, false, v.Tr.InverseTransformPoint(feet + Vector3.up * (feetOffset + 0.02f)));
        }

        /// <summary>Resume a stored ride (rejoin): PLAYER root at <paramref name="local"/> in the vehicle.</summary>
        public void StartAt(NetObj v, bool seated, Vector3 local)
        {
            if (Active) End(false);
            Freeze();
            Begin(v, seated, local);
        }

        void Begin(NetObj v, bool seated, Vector3 local)
        {
            Vehicle = v; Seated = seated; LocalPos = local;
            lastVehRot = v.Tr.rotation;
            Apply();
            Log.Info("Ride: " + (seated ? "seat in " : "standing on ") + v.Go.name + " (id " + v.Id + ") local " + local);
        }

        void Freeze()
        {
            var pl = lp.Player;
            cc = pl.GetComponent<CharacterController>();
            ccWasEnabled = cc != null && cc.enabled;
            if (cc != null && cc.enabled) feetOffset = pl.transform.position.y - cc.bounds.min.y;
            if (feetOffset < 0.2f || feetOffset > 2.5f) feetOffset = 1f;
            disabled.Clear();
            var names = new List<string>();
            foreach (var b in pl.GetComponents<Behaviour>())
            {
                if (b == null) continue;
                string n = b.GetType().Name;
                names.Add(n);
                if (!b.enabled) continue;
                if (n.IndexOf("Motor", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("InputController", StringComparison.OrdinalIgnoreCase) >= 0)
                { b.enabled = false; disabled.Add(b); }
            }
            if (!loggedComponents) { loggedComponents = true; Log.Info("Ride: PLAYER components " + string.Join(", ", names.ToArray()) + " feetOffset " + feetOffset); }
            if (cc != null) cc.enabled = false;
        }

        void Unfreeze()
        {
            if (cc != null && ccWasEnabled) cc.enabled = true;
            foreach (var b in disabled) if (b != null) b.enabled = true;
            disabled.Clear();
            cc = null;
        }

        /// <summary>Keep the player on its spot; turn the view with the vehicle (yaw only, stays upright).</summary>
        void Apply()
        {
            var t = lp.Player.transform;
            var rot = Vehicle.Tr.rotation;
            float dy = (rot * Quaternion.Inverse(lastVehRot)).eulerAngles.y;
            lastVehRot = rot;
            if (Mathf.Abs(dy) > 0.001f) t.rotation = Quaternion.Euler(0, dy, 0) * t.rotation;
            t.position = Vehicle.Tr.TransformPoint(LocalPos);
            if (Seated && lp.Head != null)
            {
                // the camera sits off the body's axis: keep the head itself on the seat whichever way we look
                t.position += Vehicle.Tr.TransformPoint(SeatHeadLocal(Vehicle)) - lp.Head.position;
                LocalPos = Vehicle.Tr.InverseTransformPoint(t.position);
            }
        }

        public void LateUpdate()
        {
            if (!Active) return;
            if (!lp.Valid || !Vehicle.Alive) { End(false); return; }
            Apply();
        }

        /// <summary>Leave the vehicle; with <paramref name="place"/> step out beside it onto the ground.</summary>
        public void End(bool place)
        {
            var v = Vehicle;
            Vehicle = null;
            if (lp.Player == null) { disabled.Clear(); cc = null; return; }
            if (place && v != null && v.Alive) PlaceBeside(v);
            var e = lp.Player.transform.eulerAngles;
            lp.Player.transform.rotation = Quaternion.Euler(0, e.y, 0);
            Unfreeze();
            Log.Info("Ride ended" + (v != null && v.Go != null ? " (" + v.Go.name + ")" : ""));
        }

        void PlaceBeside(NetObj v)
        {
            var b = LocalBounds(v);
            Vector3 lpPos = LocalPos;
            float side = lpPos.x >= b.center.x ? 1f : -1f;
            var tryLocal = new[]
            {
                new Vector3(side > 0 ? b.max.x + 0.6f : b.min.x - 0.6f, lpPos.y, lpPos.z),
                new Vector3(side > 0 ? b.min.x - 0.6f : b.max.x + 0.6f, lpPos.y, lpPos.z),
                new Vector3(lpPos.x, lpPos.y, b.min.z - 0.8f),
                new Vector3(lpPos.x, lpPos.y, b.max.z + 0.8f),
            };
            foreach (var l in tryLocal)
            {
                Vector3 w = v.Tr.TransformPoint(l);
                float y;
                // start well above: a car that sank into the terrain must still find the surface
                if (!GroundBelow(new Vector3(w.x, v.Tr.TransformPoint(b.center).y + b.extents.y + 40f, w.z), v.Go.transform, out y)) continue;
                lp.Player.transform.position = new Vector3(w.x, y + feetOffset + 0.05f, w.z);
                return;
            }
            // nothing solid around (e.g. far terrain not loaded): stand on top of the vehicle
            lp.Player.transform.position = v.Tr.TransformPoint(new Vector3(lpPos.x, b.max.y, lpPos.z)) + Vector3.up * (feetOffset + 0.1f);
        }

        /// <summary>Highest solid surface below <paramref name="from"/>, ignoring <paramref name="skipRoot"/> and the player.</summary>
        public bool GroundBelow(Vector3 from, Transform skipRoot, out float y)
        {
            y = float.MinValue; bool found = false;
            foreach (var h in Physics.RaycastAll(from, Vector3.down, 100f))
            {
                if (h.collider.isTrigger) continue;
                var r = h.collider.transform.root;
                if ((skipRoot != null && r == skipRoot) || (lp.Player != null && r == lp.Player.transform.root)) continue;
                if (h.point.y > y) { y = h.point.y; found = true; }
            }
            return found;
        }

        public void Reset() { Vehicle = null; disabled.Clear(); cc = null; hint = null; seatCache.Clear(); }

        static GUIStyle style;
        public void OnGUI()
        {
            if (string.IsNullOrEmpty(hint)) return;
            if (style == null) style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 16, fontStyle = FontStyle.Bold };
            var r = new Rect(Screen.width / 2f - 150, Screen.height * 0.62f, 300, 26);
            var prev = GUI.color;
            GUI.color = Color.black; GUI.Label(new Rect(r.x + 1, r.y + 1, r.width, r.height), hint, style);
            GUI.color = Color.white; GUI.Label(r, hint, style);
            GUI.color = prev;
        }
    }
}
