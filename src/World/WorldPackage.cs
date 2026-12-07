using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace TMSMultiplayer.World
{
    /// <summary>
    /// The host's world as one gzipped blob: the profile's save entries (key -> string, keys still carrying
    /// the host's "&lt;profileId&gt;_" prefix) plus its decal and fog-of-war pictures. Plain strings only, so the
    /// client never deserializes BinaryFormatter data from another machine. Everything is size-capped and
    /// paths are strictly validated on unpack.
    /// </summary>
    internal sealed class WorldPackage
    {
        private const int FormatVersion = 2;
        public const int MaxPackedBytes = 64 * 1024 * 1024;
        private const long MaxUnpackedBytes = 256L * 1024 * 1024;
        private const int MaxFiles = 2000;
        private const int MaxEntries = 500000;

        public const string DecalsDir = "SavedDecals";
        public const string FogDir = "SavedFOG";

        public string HostProfileName;
        public int HostProfileId;
        public string GameVersion;
        public readonly List<KeyValuePair<string, string>> Entries = new List<KeyValuePair<string, string>>();
        public readonly List<KeyValuePair<string, byte[]>> Files = new List<KeyValuePair<string, byte[]>>();

        /// <summary>Save keys of one profile all start with "&lt;id&gt;_" (e.g. "2_1_Stats").</summary>
        public static string KeyPrefix(int profileId) => profileId + "_";

        // SavedDecals/<Nation>/<file>.png or SavedFOG/<file>.png, nothing else.
        private static readonly Regex AllowedPath = new Regex(
            @"^(SavedDecals/[A-Za-z0-9 ]{1,32}/[A-Za-z0-9 ._()-]{1,96}\.png|SavedFOG/[A-Za-z0-9 ._()-]{1,96}\.png)$",
            RegexOptions.CultureInvariant);

        public static bool IsAllowedPath(string rel) => rel != null && !rel.Contains("..") && AllowedPath.IsMatch(rel);

        /// <summary>Adds every .png under <paramref name="dir"/> as <paramref name="prefix"/>/relative/path.</summary>
        public void AddFolder(string dir, string prefix)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir, "*.png", SearchOption.AllDirectories))
            {
                var rel = prefix + "/" + file.Substring(dir.Length).TrimStart('\\', '/').Replace('\\', '/');
                if (!IsAllowedPath(rel)) { Plugin.Log.LogDebug("World pack skipped " + rel); continue; }
                Files.Add(new KeyValuePair<string, byte[]>(rel, File.ReadAllBytes(file)));
            }
        }

        public byte[] Pack()
        {
            using (var ms = new MemoryStream())
            {
                using (var gz = new GZipStream(ms, CompressionMode.Compress, true))
                using (var w = new BinaryWriter(gz, Encoding.UTF8))
                {
                    w.Write(FormatVersion);
                    w.Write(HostProfileName ?? "");
                    w.Write(HostProfileId);
                    w.Write(GameVersion ?? "");
                    w.Write(Entries.Count);
                    foreach (var e in Entries)
                    {
                        w.Write(e.Key);
                        w.Write(e.Value);
                    }
                    w.Write(Files.Count);
                    foreach (var f in Files)
                    {
                        w.Write(f.Key);
                        w.Write(f.Value.Length);
                        w.Write(f.Value);
                    }
                }
                return ms.ToArray();
            }
        }

        public static WorldPackage Unpack(byte[] packed)
        {
            long budget = MaxUnpackedBytes;
            using (var gz = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
            using (var r = new BinaryReader(gz, Encoding.UTF8))
            {
                if (r.ReadInt32() != FormatVersion) throw new InvalidDataException("unknown world format");
                var p = new WorldPackage { HostProfileName = r.ReadString(), HostProfileId = r.ReadInt32(), GameVersion = r.ReadString() };
                string prefix = KeyPrefix(p.HostProfileId);

                int entries = r.ReadInt32();
                if (entries <= 0 || entries > MaxEntries) throw new InvalidDataException("bad save entry count");
                for (int i = 0; i < entries; i++)
                {
                    var key = r.ReadString();
                    var value = r.ReadString();
                    budget -= 2L * (key.Length + value.Length);
                    if (budget < 0) throw new InvalidDataException("world data too large");
                    if (!key.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("foreign save key " + key);
                    p.Entries.Add(new KeyValuePair<string, string>(key, value));
                }

                int count = r.ReadInt32();
                if (count < 0 || count > MaxFiles) throw new InvalidDataException("too many files");
                for (int i = 0; i < count; i++)
                {
                    var rel = r.ReadString();
                    var data = ReadBlob(r, ref budget);
                    if (!IsAllowedPath(rel)) throw new InvalidDataException("rejected path " + rel);
                    p.Files.Add(new KeyValuePair<string, byte[]>(rel, data));
                }
                return p;
            }
        }

        private static byte[] ReadBlob(BinaryReader r, ref long budget)
        {
            int len = r.ReadInt32();
            if (len < 0 || len > budget) throw new InvalidDataException("world data too large");
            budget -= len;
            var data = r.ReadBytes(len);
            if (data.Length != len) throw new EndOfStreamException();
            return data;
        }
    }
}
