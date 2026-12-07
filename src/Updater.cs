using System;
using System.Collections;
using System.IO;
using System.Security.Cryptography;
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
        [Serializable] private class Release { public string tag_name; public bool draft; public bool prerelease; public Asset[] assets; }
        [Serializable] private class Asset { public string name; public string browser_download_url; public long size; public string digest; }
#pragma warning restore 0649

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
            var api = $"https://api.github.com/repos/{Plugin.UpdateRepo.Value}/releases/latest";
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
                try { release = JsonUtility.FromJson<Release>(req.downloadHandler.text); }
                catch (Exception e) { Plugin.Log.LogWarning($"Update check: bad response ({e.Message})"); yield break; }
            }

            if (release == null || release.draft || release.prerelease || !TryParseVersion(release.tag_name, out var latest))
                yield break;
            if (!TryParseVersion(Plugin.Version, out var current) || latest <= current)
            {
                Plugin.Log.LogInfo($"Up to date ({Plugin.Version}, latest release {release.tag_name}).");
                yield break;
            }

            var asset = Array.Find(release.assets ?? new Asset[0], a => a.name == AssetName);
            if (asset == null || asset.size <= 0 || asset.size > MaxAssetBytes)
            {
                Plugin.Log.LogWarning($"Release {release.tag_name} has no usable {AssetName} asset.");
                yield break;
            }
            if (string.IsNullOrEmpty(asset.digest) || !asset.digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                Plugin.Log.LogWarning($"Release {release.tag_name}: GitHub reported no SHA-256 digest, not installing.");
                yield break;
            }

            SetNotice($"TMS Multiplayer: downloading update {release.tag_name}...");

            byte[] bytes;
            using (var req = UnityWebRequest.Get(asset.browser_download_url))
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

            string expected = asset.digest.Substring("sha256:".Length).ToLowerInvariant();
            string actual = Sha256Hex(bytes);
            if (bytes.Length != asset.size || actual != expected || bytes.Length < 2 || bytes[0] != 'M' || bytes[1] != 'Z')
            {
                SetNotice("TMS Multiplayer: update failed verification and was not installed.");
                Plugin.Log.LogWarning($"Expected sha256 {expected} / {asset.size} bytes, got {actual} / {bytes.Length} bytes.");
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
