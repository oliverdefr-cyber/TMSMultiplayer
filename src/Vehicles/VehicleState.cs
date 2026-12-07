using System.IO;
using TMSMultiplayer.Net;
using UnityEngine;

namespace TMSMultiplayer.Vehicles
{
    /// <summary>Pose of a driven jeep/quad: body in world space, wheels + steering wheel in local space.</summary>
    internal sealed class VehicleState
    {
        public string Key;            // VehicleRig.KeyOf: "<type>:<prefab name>"
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3[] PartPositions; // local, same order as VehicleRig.CollectParts
        public Quaternion[] PartRotations;

        public void Write(BinaryWriter w)
        {
            w.Write(Key ?? string.Empty);
            w.WriteVector3(Position);
            WriteQuaternion(w, Rotation);
            int n = PartPositions?.Length ?? 0;
            w.Write((byte)n);
            for (int i = 0; i < n; i++)
            {
                w.WriteVector3(PartPositions[i]);
                WriteQuaternion(w, PartRotations[i]);
            }
        }

        public static VehicleState Read(BinaryReader r)
        {
            var s = new VehicleState { Key = r.ReadString(), Position = r.ReadVector3(), Rotation = ReadQuaternion(r) };
            int n = r.ReadByte();
            s.PartPositions = new Vector3[n];
            s.PartRotations = new Quaternion[n];
            for (int i = 0; i < n; i++)
            {
                s.PartPositions[i] = r.ReadVector3();
                s.PartRotations[i] = ReadQuaternion(r);
            }
            return s;
        }

        /// <summary>Interpolates between two poses of the same vehicle; otherwise returns b.</summary>
        public static VehicleState Lerp(VehicleState a, VehicleState b, float k)
        {
            if (a == null || b == null || a.Key != b.Key) return b;
            if ((b.Position - a.Position).sqrMagnitude > 100f) return b; // respawn / tow: snap
            int n = b.PartPositions.Length;
            if (a.PartPositions.Length != n) return b;

            var s = new VehicleState
            {
                Key = b.Key,
                Position = Vector3.Lerp(a.Position, b.Position, k),
                Rotation = Quaternion.Slerp(a.Rotation, b.Rotation, k),
                PartPositions = new Vector3[n],
                PartRotations = new Quaternion[n],
            };
            for (int i = 0; i < n; i++)
            {
                s.PartPositions[i] = Vector3.Lerp(a.PartPositions[i], b.PartPositions[i], k);
                s.PartRotations[i] = Quaternion.Slerp(a.PartRotations[i], b.PartRotations[i], k);
            }
            return s;
        }

        private static void WriteQuaternion(BinaryWriter w, Quaternion q)
        {
            w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
        }

        private static Quaternion ReadQuaternion(BinaryReader r)
        {
            return new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        }
    }
}
