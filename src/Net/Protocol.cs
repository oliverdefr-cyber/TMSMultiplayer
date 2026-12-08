using System.IO;
using System.Text;
using UnityEngine;

namespace TMSMultiplayer.Net
{
    internal enum MsgType : byte
    {
        Hello = 1, // reliable: mod version handshake
        State = 2, // unreliable: player presence snapshot
        Chat = 3,  // reliable: chat line

        // World handoff (all reliable). Client asks the lobby owner for its world; the owner streams a
        // packed save in chunks, gated by acks so Steam's send buffer never overflows.
        WorldRequest = 4, // client -> host: (empty)
        WorldBegin = 5,   // host -> client: transferId:int, totalBytes:int, chunkCount:int
        WorldChunk = 6,   // host -> client: transferId:int, index:int, length:int, bytes
        WorldAck = 7,     // client -> host: transferId:int, received:int (chunks received so far)
        WorldDeny = 8,    // host -> client: reason:string (client retries later)

        // Shared repair (reliable, everyone -> everyone in the same world).
        PartState = 9,    // kind:byte, tankId:int, tankMark:string, index:int, decimalSep:char, data:string
        UpgradeUnlocked = 10, // host -> guests: upgradeId:int, groupType:int
        StorageState = 11, // host -> guests: decimalSep:char, snapshot:string (money, reputation, storage lists)
    }

    /// <summary>
    /// Wire format: [protocol version:byte][MsgType:byte][payload].
    /// Bump Version whenever any payload layout changes; lobbies refuse mismatched clients.
    /// </summary>
    internal static class Protocol
    {
        public const byte Version = 4; // 2: PlayerState carries an optional VehicleState. 3: world handoff. 4: part sync
        public const int MaxChatLength = 200;

        public static byte[] Build(MsgType type, System.Action<BinaryWriter> payload)
        {
            using (var ms = new MemoryStream(64))
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(Version);
                w.Write((byte)type);
                payload?.Invoke(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        public static void WriteVector3(this BinaryWriter w, Vector3 v)
        {
            w.Write(v.x);
            w.Write(v.y);
            w.Write(v.z);
        }

        public static Vector3 ReadVector3(this BinaryReader r)
        {
            return new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        }
    }

    [System.Flags]
    internal enum PlayerFlags : byte
    {
        None = 0,
        InsideTank = 1,
        InVehicle = 2,
        Flashlight = 4,
    }

    /// <summary>One presence snapshot of a player.</summary>
    internal struct PlayerState
    {
        public string Scene;
        public bool HasBody;   // false in menus / loading screens
        public Vector3 Feet;   // world position of the bottom of the character controller
        public float Height;   // character controller height (changes with posture)
        public float Yaw;      // degrees
        public float Pitch;    // degrees, signed (-90 up .. 90 down)
        public byte Posture;   // PlayerPostureMode
        public PlayerFlags Flags;
        public Vehicles.VehicleState Vehicle; // set while driving a jeep/quad

        public void Write(BinaryWriter w)
        {
            w.Write(Scene ?? string.Empty);
            w.Write(HasBody);
            if (!HasBody) return;
            w.WriteVector3(Feet);
            w.Write(Height);
            w.Write(Yaw);
            w.Write(Pitch);
            w.Write(Posture);
            w.Write((byte)Flags);
            w.Write(Vehicle != null);
            Vehicle?.Write(w);
        }

        public static PlayerState Read(BinaryReader r)
        {
            var s = new PlayerState { Scene = r.ReadString(), HasBody = r.ReadBoolean() };
            if (!s.HasBody) return s;
            s.Feet = r.ReadVector3();
            s.Height = r.ReadSingle();
            s.Yaw = r.ReadSingle();
            s.Pitch = r.ReadSingle();
            s.Posture = r.ReadByte();
            s.Flags = (PlayerFlags)r.ReadByte();
            if (r.ReadBoolean()) s.Vehicle = Vehicles.VehicleState.Read(r);
            return s;
        }
    }
}
