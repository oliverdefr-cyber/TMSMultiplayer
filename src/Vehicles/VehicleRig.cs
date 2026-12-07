using System.Collections.Generic;
using System.Text;
using UnityEngine;
using NwhWheel = NWH.WheelController3D.WheelController;

namespace TMSMultiplayer.Vehicles
{
    /// <summary>
    /// Finds the animated parts of a jeep/quad. Sender (live vehicle) and receiver (template built from its
    /// own copy of the same prefab) run the same code, so part indices line up on both sides.
    /// </summary>
    internal static class VehicleRig
    {
        public static string KeyOf(global::VehicleController vc)
        {
            return (int)vc.VehicleType + ":" + CleanName(vc.gameObject.name);
        }

        public static string CleanName(string name)
        {
            int i = name.IndexOf("(Clone)", System.StringComparison.Ordinal);
            return (i >= 0 ? name.Substring(0, i) : name).Trim();
        }

        /// <summary>Wheel meshes (game's WheelHelper, then NWH wheel visuals) and the steering wheel.</summary>
        public static List<Transform> CollectParts(global::VehicleController vc)
        {
            var root = vc.transform;
            var parts = new List<Transform>();
            var seen = new HashSet<Transform>();

            void Add(Transform t)
            {
                if (t != null && t != root && t.IsChildOf(root) && seen.Add(t)) parts.Add(t);
            }

            if (vc.WheelHelperArray != null)
                foreach (var wh in vc.WheelHelperArray)
                    if (wh != null) Add(wh.WheelMeshParent);

            foreach (var wc in vc.GetComponentsInChildren<NwhWheel>(true))
                if (wc != null && wc.wheel != null && wc.wheel.visual != null) Add(wc.wheel.visual.transform);

            Add(vc.SteeringWheelTransform);
            return parts;
        }

        public static VehicleState Capture(global::VehicleController vc, List<Transform> parts)
        {
            var t = vc.transform;
            var s = new VehicleState
            {
                Key = KeyOf(vc),
                Position = t.position,
                Rotation = t.rotation,
                PartPositions = new Vector3[parts.Count],
                PartRotations = new Quaternion[parts.Count],
            };
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p == null) continue;
                s.PartPositions[i] = p.localPosition;
                s.PartRotations[i] = p.localRotation;
            }
            return s;
        }

        public static string PathOf(Transform t, Transform root)
        {
            if (t == null || !t.IsChildOf(root)) return null;
            var names = new List<string>();
            for (var cur = t; cur != root; cur = cur.parent) names.Add(cur.name);
            names.Reverse();
            var sb = new StringBuilder();
            for (int i = 0; i < names.Count; i++)
            {
                if (i > 0) sb.Append('/');
                sb.Append(names[i]);
            }
            return sb.ToString();
        }
    }
}
