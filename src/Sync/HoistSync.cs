using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Motor hoist arm. Pumping runs the handle FSM ("Usage": Up / Down states add to "Angle" every
    /// frame and rotate motorhoist_arm) only while the pumping player holds the mouse button near the
    /// handle, so replaying its transitions elsewhere does nothing useful (the other player's distance
    /// check ends it at once). Instead whoever pumps sends the arm angle; everyone else sets it.
    /// Hooking / bolting the engine follows from the Hook / BoltCheck FSM variables (FsmVarSync) and
    /// the replicated bolt transitions.
    /// </summary>
    sealed class HoistSync
    {
        readonly Session s;
        readonly ObjectSync objs;

        public sealed class Hoist
        {
            public PlayMakerFSM Usage;
            public FsmFloat Angle;
            public Transform Arm;
            public NetObj Base;
            public float Last;
        }

        public readonly List<Hoist> List = new List<Hoist>();
        float nextFind;
        public int Sent, Applied;

        public HoistSync(Session session, ObjectSync objectSync) { s = session; objs = objectSync; }

        public void Reset() { List.Clear(); nextFind = 0; FsmSync.NoReplicate.Clear(); }

        void Find()
        {
            List.Clear();
            foreach (var pm in Object.FindObjectsOfType<PlayMakerFSM>())
            {
                if (pm.FsmName != "Usage") continue;
                var angle = pm.FsmVariables.FindFsmFloat("Angle");
                if (angle == null) continue;
                Transform root = pm.transform;
                while (root.parent != null && !root.name.StartsWith("motor hoist")) root = root.parent;
                if (!root.name.StartsWith("motor hoist")) continue;
                var arm = root.Find("motorhoist_arm");
                var o = objs.Find(root.gameObject);
                if (arm == null || o == null) continue;
                List.Add(new Hoist { Usage = pm, Angle = angle, Arm = arm, Base = o, Last = angle.Value });
                FsmSync.NoReplicate.Add(pm.Fsm);
            }
        }

        public void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= nextFind) { nextFind = now + 10f; Find(); }
            foreach (var h in List)
            {
                if (h.Usage == null || h.Base == null || !h.Base.Alive) continue;
                float a = h.Angle.Value;
                if (Mathf.Abs(a - h.Last) < 0.01f) continue;
                h.Last = a;
                var w = s.Begin(Msg.HoistAngle);
                w.U32(h.Base.Id); w.F32(a);
                if (s.IsHost) s.Broadcast(w, true); else s.SendToHost(w, true);
                Sent++;
            }
        }

        public void OnHoistAngle(Peer from, NetReader r)
        {
            uint id = r.U32(); float a = r.F32();
            if (s.IsHost)
            {
                var w = s.Begin(Msg.HoistAngle); w.U32(id); w.F32(a);
                s.Broadcast(w, true, from);
            }
            foreach (var h in List)
            {
                if (h.Base == null || h.Base.Id != id || h.Usage == null) continue;
                h.Angle.Value = a; h.Last = a;
                var e = h.Arm.localEulerAngles; e.x = a; h.Arm.localEulerAngles = e; // = the FSM's SetRotation (x only, Self)
                Applied++;
            }
        }
    }
}
