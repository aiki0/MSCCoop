using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Remote-player bodies built from the game's own NPC character: every MSC human shares one rig
    /// ("Char" = skinned "bodymesh" + "skeleton" with pelvis / thig_* / knee_* / shoulder_* bones).
    /// We clone only that part, strip all logic, and animate walking procedurally on the bones,
    /// so players look like MSC people without shipping any assets.
    /// </summary>
    static class PlayerModel
    {
        static GameObject template;
        static bool searched;
        public static string TemplateInfo = "(not searched)";

        /// <summary>Tunables (also used by the devtest pose renders).</summary>
        public static float YawOffset = 270f;     // model's forward vs. our +Z
        public static float LegSwing = 25f, KneeBend = 40f, ArmSwing = 18f;

        public static void ResetTemplate() { template = null; searched = false; }

        static GameObject FindTemplate()
        {
            if (searched) return template;
            searched = true;
            GameObject best = null; int bestScore = -1;
            foreach (var smr in Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>())
            {
                if (smr == null || smr.hideFlags != HideFlags.None || smr.sharedMesh == null) continue;
                if (smr.sharedMesh.name != "bodymesh") continue;
                var ch = smr.transform.parent;
                if (ch == null || ch.Find("skeleton") == null) continue;
                if (smr.rootBone == null || !smr.rootBone.IsChildOf(ch)) continue;
                var root = ch.root;
                if (root.gameObject.hideFlags != HideFlags.None || root.name == "PLAYER" || root.name.StartsWith("CoopPlayer")) continue;
                string path = ObjectSync.PathOf(ch);
                int score = 0;
                if (ch.name == "Char") score += 2;
                if (path.Contains("Walkers")) score += 4;
                if (root.name == "HUMANS") score += 2;
                if (ch.gameObject.activeInHierarchy) score += 1;
                if (score > bestScore) { bestScore = score; best = ch.gameObject; }
            }
            template = best;
            TemplateInfo = best != null ? ObjectSync.PathOf(best.transform) : "none found";
            Log.Info("Player model template: " + TemplateInfo);
            return template;
        }

        public static Body Create(Transform parent)
        {
            GameObject tpl;
            try { tpl = FindTemplate(); }
            catch (Exception e) { Log.Warn("Player model search failed: " + e.Message); return null; }
            if (tpl == null) return null;

            var go = (GameObject)UnityEngine.Object.Instantiate(tpl);
            go.name = "Body";
            go.SetActive(false);
            Strip(go);
            go.transform.SetParent(parent, false);
            go.transform.localRotation = Quaternion.Euler(0, YawOffset, 0);
            go.transform.localScale = tpl.transform.lossyScale;
            go.transform.localPosition = Vector3.zero;
            go.SetActive(true);

            var b = new Body(go);
            // Char's origin is at the hips, not the feet: align the top of the head just above the
            // remote camera position (parent origin) using the skinned mesh bounds.
            float top = float.MinValue;
            foreach (var r in go.GetComponentsInChildren<Renderer>(true)) top = Mathf.Max(top, r.bounds.max.y);
            float shift = top > float.MinValue ? (top - parent.position.y) - 0.12f : 0.8f;
            go.transform.localPosition = new Vector3(0, -shift, 0);
            int inside = 0, total = 0;
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (smr.bones != null) foreach (var bone in smr.bones) { total++; if (bone != null && bone.IsChildOf(go.transform)) inside++; }
            Log.Info("Player model bones: " + b.BoneReport + "| skin bones in clone " + inside + "/" + total);
            b.CaptureRest();
            return b;
        }

        static void Strip(GameObject go)
        {
            // keep only the skinned body and its skeleton
            for (int i = go.transform.childCount - 1; i >= 0; i--)
            {
                var c = go.transform.GetChild(i);
                bool keep = c.name == "skeleton" || c.GetComponent<SkinnedMeshRenderer>() != null;
                if (!keep) UnityEngine.Object.DestroyImmediate(c.gameObject);
            }
            foreach (var j in go.GetComponentsInChildren<Joint>(true)) UnityEngine.Object.DestroyImmediate(j);
            foreach (var c in go.GetComponentsInChildren<Component>(true))
            {
                if (c == null || c is Transform || c is SkinnedMeshRenderer) continue;
                UnityEngine.Object.DestroyImmediate(c);
            }
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                smr.enabled = true;
                smr.updateWhenOffscreen = true;
            }
        }

        public sealed class Body
        {
            public readonly GameObject Go;
            public readonly Transform Head;
            readonly Transform thighL, thighR, kneeL, kneeR, shoulderL, shoulderR, armL, armR;
            readonly Transform[] posed;
            readonly Quaternion[] rest;
            Vector3 lastPos; bool hasLast;
            float speed, phase, sitBlend;
            public float Speed { get { return speed; } }

            public Body(GameObject go)
            {
                Go = go;
                var all = go.GetComponentsInChildren<Transform>(true);
                Head = FindBone(all, "head");
                thighL = FindBone(all, "thig_left"); thighR = FindBone(all, "thig_right");
                kneeL = FindBone(all, "knee_left"); kneeR = FindBone(all, "knee_right");
                shoulderL = FindBone(all, "shoulder_left"); shoulderR = FindBone(all, "shoulder_right");
                armL = FindBone(all, "arm_left"); armR = FindBone(all, "arm_right");
                posed = new[] { thighL, thighR, kneeL, kneeR, shoulderL, shoulderR, armL, armR };
                rest = new Quaternion[posed.Length];
            }

            static Transform FindBone(Transform[] all, string name)
            {
                foreach (var t in all) if (t.name == name) return t;
                // rig variants: thig_/thigh(..), knee_/leg(..), shoulder_/shoulder(..)
                string side = name.EndsWith("left") ? "left" : name.EndsWith("right") ? "right" : null;
                string stem = name.Split('_')[0];
                foreach (var t in all)
                {
                    string n = t.name.ToLowerInvariant();
                    if (!n.StartsWith(stem)) continue;
                    if (side == null || n.Contains(side)) return t;
                }
                return null;
            }

            public string BoneReport
            {
                get
                {
                    var sb = new StringBuilder(Head != null ? "head " : "MISSING-head ");
                    foreach (var t in posed) sb.Append(t != null ? t.name : "MISSING").Append(' ');
                    return sb.ToString();
                }
            }

            /// <summary>Bones point along their local -X (child offset (-len,0,0)).</summary>
            static void PointAlong(Transform t, Vector3 dir)
            {
                if (t == null) return;
                Vector3 cur = t.TransformDirection(Vector3.left);
                t.rotation = Quaternion.FromToRotation(cur, dir) * t.rotation;
            }

            /// <summary>
            /// The NPC was cloned mid-animation (often mid-stride): straighten legs and arms into a
            /// neutral standing pose and remember it as the rest pose for procedural animation.
            /// </summary>
            public void CaptureRest()
            {
                var root = Go.transform.parent != null ? Go.transform.parent : Go.transform;
                Vector3 down = -root.up, outL = -root.right, outR = root.right, fwd = root.forward;
                PointAlong(thighL, down); PointAlong(kneeL, down);
                PointAlong(thighR, down); PointAlong(kneeR, down);
                PointAlong(shoulderL, (down * 6f + outL).normalized); PointAlong(armL, (down * 8f + outL + fwd * 0.5f).normalized);
                PointAlong(shoulderR, (down * 6f + outR).normalized); PointAlong(armR, (down * 8f + outR + fwd * 0.5f).normalized);
                for (int i = 0; i < posed.Length; i++) if (posed[i] != null) rest[i] = posed[i].localRotation;
            }

            void Bend(int i, float deg, Vector3 axis)
            {
                var t = posed[i];
                if (t == null) return;
                t.localRotation = rest[i];
                if (deg != 0) t.Rotate(axis, deg, Space.World);
            }

            /// <summary>
            /// Walk cycle phase (radians), stride 0..1, sit 0..1. Rotations are about the body's
            /// right axis in world space so left and right (mirrored) bones bend the same way.
            /// Negative = swing forward.
            /// </summary>
            public void Pose(float ph, float stride, float sit)
            {
                if (Go == null) return; // avatar was destroyed (player left / recreated)
                var root = Go.transform.parent != null ? Go.transform.parent : Go.transform;
                Vector3 ax = root.right;
                float s = Mathf.Sin(ph) * stride;
                float kL = Mathf.Max(0, Mathf.Sin(ph + 1.2f)) * stride, kR = Mathf.Max(0, -Mathf.Sin(ph + 1.2f)) * stride;
                // parents before children: thigh then knee, shoulder then arm
                Bend(0, -LegSwing * s - 85f * sit, ax);
                Bend(1, LegSwing * s - 85f * sit, ax);
                Bend(2, KneeBend * kL + 85f * sit, ax);
                Bend(3, KneeBend * kR + 85f * sit, ax);
                Bend(4, ArmSwing * s - 35f * sit, ax);
                Bend(5, -ArmSwing * s - 35f * sit, ax);
                Bend(6, -10f * stride - 40f * sit, ax);
                Bend(7, -10f * stride - 40f * sit, ax);
            }

            public void Animate(Vector3 rootPos, bool inVehicle)
            {
                float dt = Time.deltaTime;
                if (hasLast && dt > 0)
                {
                    Vector3 d = rootPos - lastPos; d.y = 0;
                    float v = inVehicle ? 0 : d.magnitude / dt;
                    if (v > 20f) v = 0; // teleport / resync
                    speed = Mathf.Lerp(speed, v, Mathf.Clamp01(dt * 6f));
                }
                lastPos = rootPos; hasLast = true;
                sitBlend = Mathf.MoveTowards(sitBlend, inVehicle ? 1f : 0f, dt * 3f);
                float stride = Mathf.Clamp01(speed / 1.2f);
                // about 1.5 steps per second at walking speed, faster when running
                phase += dt * Mathf.Clamp(speed * 4.5f, 0f, 14f);
                if (stride < 0.05f) phase = 0;
                Pose(phase, stride, sitBlend);
            }
        }

        // ------------------------------------------------------------ dev info

        public static void DumpCandidates(StringBuilder sb)
        {
            sb.AppendLine("== PLAYER MODEL template: " + TemplateInfo);
            sb.AppendLine("== HUMAN BODIES (bodymesh)");
            foreach (var smr in Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>())
            {
                if (smr == null || smr.hideFlags != HideFlags.None || smr.sharedMesh == null || smr.sharedMesh.name != "bodymesh") continue;
                var mats = new List<string>();
                foreach (var m in smr.sharedMaterials) mats.Add(m != null ? m.name : "null");
                sb.AppendLine("  " + ObjectSync.PathOf(smr.transform) + " active=" + smr.gameObject.activeInHierarchy +
                              " mats=[" + string.Join(",", mats.ToArray()) + "]");
            }
        }
    }
}
