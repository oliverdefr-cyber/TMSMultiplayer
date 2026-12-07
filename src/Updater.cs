using System;
using System.Collections;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;

namespace TMSMultiplayer
{
    /// <summary>
    /// On game start, checks the latest GitHub release. If it is newer than this build, downloads the
    /// release asset "TMSMultiplayer.dll", verifies its SHA-256 against the digest GitHub reports, and
    /// swaps it in next to the running DLL. The new version loads on the next game start.
    /// </summary>
    internal sealed class Updater : MonoBehaviour
    {
        private const string AssetName = "TMSMultiplayer.dll";
        private const long MaxAssetBytes = 5 * 1024 * 1024;
        private const float NoticeSeconds = 20f;

        /// <summary>Last update message, shown on screen and in the multiplayer window.</summary>
        public static string Notice { get; private set; }
        public static float NoticeTime { get; private set; } = -999f;
        public static bool NoticeVisible => Notice != null && Time.unscaledTime - NoticeTime < NoticeSeconds;

        public string PluginPath;

#pragma warning disable 0649 // fields are filled by JsonUtility
        [Serializable] private class Release { public string tag_name; public bool draft; public bool prerelease; }
#pragma warning restore 0649

        private sealed class Asset { public string Url; public long Size; public string Digest; }

        // JsonUtility silently returns no assets[] for this runtime-loaded assembly, so the asset is read
        // from the raw JSON. In GitHub's asset object, size and digest sit between "name" and
        // "browser_download_url" (only the nested uploader object is in between, which has neither).
        private static Asset FindAsset(string json, string repo, string tag)
        {
            var m = Regex.Match(json,
                "\"name\"\\s*:\\s*\"" + Regex.Escape(AssetName) + "\"(?<body>.*?)\"browser_download_url\"\\s*:\\s*\"(?<url>[^\"]+)\"",
                RegexOptions.Singleline);
            if (!m.Success) return null;

            var body = m.Groups["body"].Value;
            var size = Regex.Match(body, "\"size\"\\s*:\\s*(\\d+)");
            var digest = Regex.Match(body, "\"digest\"\\s*:\\s*\"sha256:([0-9a-fA-F]{64})\"");
            var url = m.Groups["url"].Value;

            // Only ever download this repo's own release asset.
            var expectedPrefix = $"https://github.com/{repo}/releases/download/{tag}/";
            if (!url.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)) return null;

            return new Asset
            {
                Url = url,
                Size = size.Success ? long.Parse(size.Groups[1].Value) : 0,
                Digest = digest.Success ? digest.Groups[1].Value.ToLowerInvariant() : null,
            };
        }

        private static void SetNotice(string text)
        {
            Notice = text;
            NoticeTime = Time.unscaledTime;
            Plugin.Log.LogInfo(text);
        }

        private IEnumerator Start()
        {
            CleanupLeftovers();
            if (!Plugin.AutoUpdate.Value || string.IsNullOrEmpty(PluginPath)) yield break;

            // Let the game finish booting first; nothing here is urgent.
            yield return new WaitForSecondsRealtime(3f);

            Release release = null;
            string json = null;
            var repo = Plugin.UpdateRepo.Value;
            var api = $"https://api.github.com/repos/{repo}/releases/latest";
            using (var req = UnityWebRequest.Get(api))
            {
                req.SetRequestHeader("User-Agent", "TMSMultiplayer-Updater");
                req.SetRequestHeader("Accept", "application/vnd.github+json");
                req.timeout = 15;
                yield return req.SendWebRequest();

                if (req.responseCode == 404)
                {
                    Plugin.Log.LogInfo("Update check: no releases published yet.");
                    yield break;
                }
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log.LogWarning($"Update check failed: {req.error}");
                    yield break;
                }
                json = req.downloadHandler.text;
                try { release = JsonUtility.FromJson<Release>(json); }
                catch (Exception e) { Plugin.Log.LogWarning($"Update check: bad response ({e.Message})"); yield break; }
            }

            if (release == null || release.draft || release.prerelease || !TryParseVersion(release.tag_name, out var latest))
                yield break;
            if (!TryParseVersion(Plugin.Version, out var current) || latest <= current)
            {
                Plugin.Log.LogInfo($"Up to date ({Plugin.Version}, latest release {release.tag_name}).");
                yield break;
            }

            var asset = FindAsset(json, repo, release.tag_name);
            if (asset == null || asset.Size <= 0 || asset.Size > MaxAssetBytes)
            {
                Plugin.Log.LogWarning($"Release {release.tag_name} has no usable {AssetName} asset.");
                yield break;
            }
            if (asset.Digest == null)
            {
                Plugin.Log.LogWarning($"Release {release.tag_name}: GitHub reported no SHA-256 digest, not installing.");
                yield break;
            }

            SetNotice($"TMS Multiplayer: downloading update {release.tag_name}...");

            byte[] bytes;
            using (var req = UnityWebRequest.Get(asset.Url))
            {
                req.SetRequestHeader("User-Agent", "TMSMultiplayer-Updater");
                req.timeout = 60;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    SetNotice($"TMS Multiplayer: update download failed ({req.error}).");
                    yield break;
                }
                bytes = req.downloadHandler.data;
            }

            string expected = asset.Digest;
            string actual = Sha256Hex(bytes);
            if (bytes.Length != asset.Size || actual != expected || bytes.Length < 2 || bytes[0] != 'M' || bytes[1] != 'Z')
            {
                SetNotice("TMS Multiplayer: update failed verification and was not installed.");
                Plugin.Log.LogWarning($"Expected sha256 {expected} / {asset.Size} bytes, got {actual} / {bytes.Length} bytes.");
                yield break;
            }

            Install(bytes, release.tag_name);
        }

        private void Install(byte[] bytes, string tag)
        {
            string staged = PluginPath + ".new";
            string backup = PluginPath + ".old";
            try
            {
                File.WriteAllBytes(staged, bytes);
                if (File.Exists(backup)) File.Delete(backup);
                // Windows allows renaming a loaded DLL, not overwriting it: move the running one aside first.
                File.Move(PluginPath, backup);
                File.Move(staged, PluginPath);
                SetNotice($"TMS Multiplayer updated to {tag}. Restart the game to use it.");
            }
            catch (Exception e)
            {
                if (!File.Exists(PluginPath) && File.Exists(backup))
                {
                    try { File.Move(backup, PluginPath); } catch { /* leave .old; next start restores nothing, log says why */ }
                }
                SetNotice($"TMS Multiplayer: update {tag} could not be installed ({e.GetType().Name}). See BepInEx log.");
                Plugin.Log.LogError(e);
            }
        }

        private void CleanupLeftovers()
        {
            if (string.IsNullOrEmpty(PluginPath)) return;
            foreach (var path in new[] { PluginPath + ".old", PluginPath + ".new" })
            {
                try { if (File.Exists(path)) File.Delete(path); }
                catch (Exception e) { Plugin.Log.LogDebug($"Could not delete {path}: {e.Message}"); }
            }
        }

        private static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            if (string.IsNullOrEmpty(text)) return false;
            text = text.Trim().TrimStart('v', 'V');
            int dash = text.IndexOf('-');
            if (dash >= 0) text = text.Substring(0, dash);
            return Version.TryParse(text, out version);
        }

        private static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(data);
                var sb = new System.Text.StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
