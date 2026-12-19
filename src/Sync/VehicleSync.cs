using System;
using System.Collections.Generic;
using System.Reflection;
using Harmony;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Engine and wheel state of cars driven by someone else. Their copy here is kinematic (it
    /// follows the owner's pose), so its own drivetrain would idle and its wheels would not turn.
    /// The owner streams rpm / gear / pedals / steering / wheel spin; Harmony postfixes on the
    /// game's own FixedUpdate methods overwrite the locally computed values, so engine sound,
    /// gauges, steering wheel and wheel rotation follow the real driver.
    /// </summary>
    sealed class VehicleSync
    {
        static VehicleSync I;
        public static bool HookInstalled;
        public static string HookError = "";

        readonly Session s;
        readonly ObjectSync objs;

        public sealed class Car
        {
            public NetObj O;
            public Drivetrain Dt;
            public CarController Cc;
            public Wheel[] Wheels;
            // received
            public float RecvAt = -10, Rpm, Throttle, Brake, Steer;
            public int Gear;
            public float[] WheelAv, WheelSteer;
            public float LastSentAv, LastSentAt; // dev diagnostics
            public string LastRecv = "";
            public ushort Seq; public bool HasSeq;
            // sending
            public float NextSend;
            public ushort SendSeq;
            public float TestRpm = -1; // devtest override of what we report
        }

        readonly List<Car> cars = new List<Car>();
        readonly Dictionary<int, Car> byComponent = new Dictionary<int, Car>();
        readonly Dictionary<int, KeyValuePair<Car, int>> byWheel = new Dictionary<int, KeyValuePair<Car, int>>();
        public int Received, Sent;

        public VehicleSync(Session session, ObjectSync objectSync) { s = session; objs = objectSync; I = this; }

        public static void Install()
        {
            if (HookInstalled) return;
            try
            {
                var h = HarmonyInstance.Create("msccoop.vehicle");
                const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                h.Patch(typeof(Drivetrain).GetMethod("FixedUpdate", any), null, new HarmonyMethod(typeof(VehicleSync).GetMethod("DrivetrainPost", BindingFlags.Static | BindingFlags.NonPublic)), null);
                h.Patch(typeof(Wheel).GetMethod("FixedUpdate", any), null, new HarmonyMethod(typeof(VehicleSync).GetMethod("WheelPost", BindingFlags.Static | BindingFlags.NonPublic)), null);
                h.Patch(typeof(CarController).GetMethod("FixedUpdate", any), null, new HarmonyMethod(typeof(VehicleSync).GetMethod("ControllerPost", BindingFlags.Static | BindingFlags.NonPublic)), null);
                h.Patch(typeof(CarController).GetMethod("Update", any), null, new HarmonyMethod(typeof(VehicleSync).GetMethod("ControllerPost", BindingFlags.Static | BindingFlags.NonPublic)), null);
                HookInstalled = true;
                Log.Info("Vehicle hooks installed");
            }
            catch (Exception e)
            {
                HookError = e.Message;
                Log.Error("Vehicle hooks failed: " + e);
            }
        }

        // ------------------------------------------------------------ hooks

        bool Following(Car c)
        {
            return c.O.Alive && c.O.Owner != s.LocalId && s.Active && Time.realtimeSinceStartup - c.RecvAt < 1.5f;
        }

        static Car Lookup(Component comp)
        {
            if (I == null || comp == null) return null;
            Car c;
            return I.byComponent.TryGetValue(comp.GetInstanceID(), out c) && I.Following(c) ? c : null;
        }

        static void DrivetrainPost(Drivetrain __instance)
        {
            var c = Lookup(__instance);
            if (c == null) return;
            __instance.rpm = c.Rpm;
            __instance.gear = c.Gear;
            __instance.throttle = c.Throttle;
        }

        static void WheelPost(Wheel __instance)
        {
            if (I == null || __instance == null) return;
            KeyValuePair<Car, int> e;
            if (!I.byWheel.TryGetValue(__instance.GetInstanceID(), out e) || !I.Following(e.Key)) return;
            var c = e.Key; int i = e.Value;
            if (c.WheelAv == null || i >= c.WheelAv.Length) return;
            __instance.angularVelocity = c.WheelAv[i];
            __instance.steering = c.WheelSteer[i];
        }

        static void ControllerPost(CarController __instance)
        {
            var c = Lookup(__instance);
            if (c == null) return;
            __instance.steering = c.Steer;
            __instance.throttle = c.Throttle;
            __instance.brake = c.Brake;
        }

        // ------------------------------------------------------------ registry

        public void OnWorldLoaded()
        {
            cars.Clear(); byComponent.Clear(); byWheel.Clear();
            foreach (var o in objs.ById.Values)
                if ((o.Kind == ObjKind.Vehicle || o.Kind == ObjKind.Ai) && o.Alive) Add(o);
            Log.Info("Vehicle sync: " + cars.Count + " cars with drivetrain");
        }

        /// <summary>Client: vehicles get bound after OnWorldLoaded - pick up any we don't know yet.</summary>
        void Refresh()
        {
            foreach (var o in objs.ById.Values)
            {
                if ((o.Kind != ObjKind.Vehicle && o.Kind != ObjKind.Ai) || !o.Alive) continue;
                bool known = false;
                foreach (var c in cars) if (c.O == o) { known = true; break; }
                if (!known) Add(o);
            }
        }

        void Add(NetObj o)
        {
            var dts = o.Go.GetComponentsInChildren<Drivetrain>(true);
            var ccs = o.Go.GetComponentsInChildren<CarController>(true);
            var car = new Car
            {
                O = o,
                Dt = dts.Length > 0 ? dts[0] : null,
                Cc = ccs.Length > 0 ? ccs[0] : null,
                Wheels = o.Go.GetComponentsInChildren<Wheel>(true)
            };
            if (car.Dt == null && car.Wheels.Length == 0) return;
            car.WheelAv = new float[car.Wheels.Length];
            car.WheelSteer = new float[car.Wheels.Length];
            cars.Add(car);
            if (car.Dt != null) byComponent[car.Dt.GetInstanceID()] = car;
            if (car.Cc != null) byComponent[car.Cc.GetInstanceID()] = car;
            for (int i = 0; i < car.Wheels.Length; i++) byWheel[car.Wheels[i].GetInstanceID()] = new KeyValuePair<Car, int>(car, i);
        }

        public static bool DevDiag;
        public int CountWithId(uint id) { int n = 0; foreach (var c in cars) if (c.O.Id == id) n++; return n; }

        public Car Get(uint id)
        {
            foreach (var c in cars) if (c.O.Id == id) return c;
            return null;
        }

        // ------------------------------------------------------------ send

        float nextRefresh;

        public void Update()
        {
            if (!s.Active) return;
            float now = Time.realtimeSinceStartup;
            if (now >= nextRefresh) { nextRefresh = now + 3f; Refresh(); }
            foreach (var c in cars)
            {
                // the car's own scripts may be disabled here (not driven / far away): apply directly too
                if (Following(c))
                {
                    if (c.Dt != null) { c.Dt.rpm = c.Rpm; c.Dt.gear = c.Gear; c.Dt.throttle = c.Throttle; }
                    if (c.Cc != null) { c.Cc.steering = c.Steer; c.Cc.throttle = c.Throttle; c.Cc.brake = c.Brake; }
                    continue;
                }
                if (!c.O.Alive || c.O.Owner != s.LocalId || now < c.NextSend) continue;
                float rpm = c.TestRpm >= 0 ? c.TestRpm : (c.Dt != null ? c.Dt.rpm : 0f);
                if (!c.O.Go.activeInHierarchy) { c.NextSend = now + 0.5f; continue; }
                // AI cars are always "locked" to the host: only a moving or running one needs a stream
                bool active = rpm > 1f || c.O.IsMovingLocally() || (c.O.Locked && c.O.Kind != ObjKind.Ai);
                if (!active) { c.NextSend = now + 0.5f; continue; }
                c.NextSend = now + 0.1f;
                var w = s.Begin(Msg.VehState);
                w.U32(c.O.Id); w.U16(++c.SendSeq);
                w.F32(rpm);
                w.U8((byte)(sbyte)(c.Dt != null ? c.Dt.gear : 0));
                w.F32(c.Dt != null ? c.Dt.throttle : 0f);
                w.F32(c.Cc != null ? c.Cc.brake : 0f);
                w.F32(c.Cc != null ? c.Cc.steering : 0f);
                w.U8((byte)c.Wheels.Length);
                c.LastSentAv = 0; c.LastSentAt = now;
                for (int i = 0; i < c.Wheels.Length; i++)
                {
                    var wh = c.Wheels[i];
                    if (wh != null) c.LastSentAv += Mathf.Abs(wh.angularVelocity) / c.Wheels.Length;
                    w.F32(wh != null ? wh.angularVelocity : 0f);
                    w.F32(wh != null ? wh.steering : 0f);
                }
                if (s.IsHost) s.Broadcast(w, false); else s.SendToHost(w, false);
                Sent++;
            }
        }

        // ------------------------------------------------------------ receive

        public void OnVehState(Peer from, NetReader r)
        {
            uint id = r.U32(); ushort seq = r.U16();
            float rpm = r.F32(); int gear = (sbyte)r.U8();
            float thr = r.F32(), brk = r.F32(), steer = r.F32();
            int n = r.U8();
            var av = new float[n]; var st = new float[n];
            for (int i = 0; i < n; i++) { av[i] = r.F32(); st[i] = r.F32(); }

            var c = Get(id);
            if (c == null || !c.O.Alive) return;
            if (s.IsHost && c.O.Owner != from.Id.m_SteamID) return; // only the driver may report
            // a new driver starts its own sequence: only order packets within one live stream
            if (c.HasSeq && Time.realtimeSinceStartup - c.RecvAt < 1f && (short)(seq - c.Seq) <= 0) return;
            c.Seq = seq; c.HasSeq = true;
            c.Rpm = rpm; c.Gear = gear; c.Throttle = thr; c.Brake = brk; c.Steer = steer;
            for (int i = 0; i < n && i < c.WheelAv.Length; i++) { c.WheelAv[i] = av[i]; c.WheelSteer[i] = st[i]; }
            if (DevDiag) { var sb = new System.Text.StringBuilder("seq=" + seq + " n=" + n + " len=" + c.WheelAv.Length + " av="); for (int i = 0; i < n; i++) sb.Append(av[i].ToString("F1")).Append(','); c.LastRecv = sb.ToString(); }
            c.RecvAt = Time.realtimeSinceStartup;
            Received++;

            if (s.IsHost)
            {
                var w = s.Begin(Msg.VehState);
                w.U32(id); w.U16(seq); w.F32(rpm); w.U8((byte)(sbyte)gear); w.F32(thr); w.F32(brk); w.F32(steer);
                w.U8((byte)n);
                for (int i = 0; i < n; i++) { w.F32(av[i]); w.F32(st[i]); }
                s.Broadcast(w, false, from);
            }
        }

        /// <summary>
        /// After the game's own Update/FSMs ran: engine FSMs write the drivetrain directly (e.g. rpm 0
        /// while their copy thinks the engine is off), so the driver's values must be applied last.
        /// </summary>
        public void LateUpdate()
        {
            if (!s.Active) return;
            foreach (var c in cars)
            {
                if (!Following(c)) continue;
                if (c.Dt != null) { c.Dt.rpm = c.Rpm; c.Dt.gear = c.Gear; c.Dt.throttle = c.Throttle; }
                if (c.Cc != null) { c.Cc.steering = c.Steer; c.Cc.throttle = c.Throttle; c.Cc.brake = c.Brake; }
                for (int i = 0; i < c.Wheels.Length && i < c.WheelAv.Length; i++)
                    if (c.Wheels[i] != null) { c.Wheels[i].angularVelocity = c.WheelAv[i]; c.Wheels[i].steering = c.WheelSteer[i]; }
            }
        }

        public void Reset() { cars.Clear(); byComponent.Clear(); byWheel.Clear(); }
    }
}
