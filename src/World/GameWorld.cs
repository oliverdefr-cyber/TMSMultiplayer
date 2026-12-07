using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using Com.DeGenerals.TankMechanicSimulator;
using MEC;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TMSMultiplayer.World
{
    /// <summary>
    /// Everything that touches the game's save/profile system for the world handoff.
    ///
    /// The game keeps the whole world in SaveManager.SaveDictionary (string -> object) and writes it with
    /// BinaryFormatter to Profiles/&lt;id&gt;_&lt;name&gt;/Saves/&lt;slot&gt;_&lt;type&gt;.sav. Selecting a profile loads its newest
    /// .sav into that dictionary; entering the hangar builds the level from it. So a client "joins" the
    /// host's world by getting the host's dictionary written into a separate profile (never the player's
    /// own) and selecting it.
    /// </summary>
    internal static class GameWorld
    {
        public const string SessionProfileName = "Multiplayer"; // no '_': the game splits folder names on it
        private const string MarkerFile = ".tmsmp_session";     // marks the folder as ours; we only ever wipe that one
        private const string SessionSaveFile = "5_QuickSave.sav"; // an existing slot (id 5, QuickSave)

        private static readonly FieldInfo IsLoadingField = typeof(SaveManager).GetField("_IsLoading", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo IsSavingField = typeof(SaveManager).GetField("_IsSaving", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo SelectProfileCoroutine = typeof(SaveManager).GetMethod("_SelectProfile", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo GameVersionField = typeof(GameManager).GetField("GameVersion", BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static bool IsCompatible => IsLoadingField != null && IsSavingField != null && SelectProfileCoroutine != null;

        public static string ProfilesDir => Path.Combine(Application.streamingAssetsPath, "Profiles");

        public static bool InMenu => SceneManager.GetActiveScene().name == LevelNames.MainMenu;
        public static bool InGarage => SceneManager.GetActiveScene().name == LevelNames.Warehouse;

        public static string GameVersion
        {
            get
            {
                try
                {
                    if (GameVersionField == null) return "";
                    object owner = GameVersionField.IsStatic ? null : GameManager.Instance;
                    if (!GameVersionField.IsStatic && owner == null) return "";
                    return GameVersionField.GetValue(owner) as string ?? "";
                }
                catch { return ""; }
            }
        }

        public static bool SaveSystemBusy
        {
            get
            {
                var sm = SaveManager.Instance;
                if (sm == null) return true;
                return (bool)IsLoadingField.GetValue(sm) || (bool)IsSavingField.GetValue(sm);
            }
        }

        /// <summary>Main menu is up, a profile is selected and nothing is loading.</summary>
        public static bool MenuReady
        {
            get
            {
                if (!InMenu) return false;
                var sm = SaveManager.Instance;
                if (sm == null || !sm.HasSelectedProfile || SaveSystemBusy) return false;
                return UnityEngine.Object.FindObjectOfType<MainMenuGUIManager>() != null;
            }
        }

        // ---- host --------------------------------------------------------------------------------

        /// <summary>
        /// Flushes the live world into SaveDictionary (the same pass a manual save runs, minus the disk
        /// write) and packs it with the profile's decals and fog maps.
        /// </summary>
        public static IEnumerator CaptureHostWorld(Action<byte[], string> done)
        {
            var sm = SaveManager.Instance;
            if (sm == null || !sm.HasSelectedProfile) { done(null, "the host has no profile loaded"); yield break; }

            float waitUntil = Time.unscaledTime + 20f;
            while (SaveSystemBusy && Time.unscaledTime < waitUntil) yield return null;

            var handle = Timing.RunCoroutine(sm._SaveCurrentProfile());
            while (handle.IsRunning) yield return null;

            byte[] packed;
            try
            {
                var profile = sm.SelectedProfile;
                var pkg = new WorldPackage
                {
                    HostProfileName = profile.Name,
                    HostProfileId = profile.ID,
                    GameVersion = GameVersion,
                };

                // Only this profile's entries; global ones (key bindings, settings) stay each player's own.
                string prefix = WorldPackage.KeyPrefix(profile.ID);
                int skipped = 0;
                foreach (var kv in sm.SaveDictionary)
                {
                    if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (kv.Value is string s) pkg.Entries.Add(new KeyValuePair<string, string>(kv.Key, s));
                    else skipped++;
                }
                if (pkg.Entries.Count == 0) throw new InvalidOperationException($"no save entries with prefix {prefix}");
                if (skipped > 0) Plugin.Log.LogWarning($"Skipped {skipped} non-text save entries.");

                pkg.AddFolder(profile.DecalsFolderPath, WorldPackage.DecalsDir);
                pkg.AddFolder(profile.FOGFolderPath, WorldPackage.FogDir);
                packed = pkg.Pack();
                Plugin.Log.LogInfo($"Captured world of profile {profile.ID}_{profile.Name}: {pkg.Entries.Count} entries, {pkg.Files.Count} pictures, {packed.Length} bytes packed.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError(e);
                done(null, "saving the world failed (see host's BepInEx log)");
                yield break;
            }

            if (packed.Length > WorldPackage.MaxPackedBytes) { done(null, "the world is too large to send"); yield break; }
            done(packed, null);
        }

        // ---- client ------------------------------------------------------------------------------

        /// <summary>Finds our session profile folder; returns its id or -1.</summary>
        public static int FindSessionFolder(out string folder)
        {
            folder = null;
            if (!Directory.Exists(ProfilesDir)) return -1;
            foreach (var dir in Directory.GetDirectories(ProfilesDir))
            {
                if (!File.Exists(Path.Combine(dir, MarkerFile))) continue;
                var parts = Path.GetFileName(dir).Split('_');
                if (parts.Length == 2 && parts[1] == SessionProfileName && int.TryParse(parts[0], out int id))
                {
                    folder = dir;
                    return id;
                }
            }
            return -1;
        }

        public static bool IsSessionProfile(PlayerProfile p)
        {
            if (p == null || p.Name != SessionProfileName) return false;
            return FindSessionFolder(out _) == p.ID;
        }

        /// <summary>Writes the host's world into our session profile folder and registers the profile.</summary>
        public static PlayerProfile Install(WorldPackage pkg)
        {
            var sm = SaveManager.Instance;
            int id = FindSessionFolder(out string folder);
            if (id < 0)
            {
                id = NextFreeProfileId(sm);
                folder = Path.Combine(ProfilesDir, id + "_" + SessionProfileName);
                if (Directory.Exists(folder)) throw new IOException("profile folder already exists: " + folder);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, MarkerFile),
                    "Created by TMS Multiplayer: a copy of the host's world. Overwritten on every join; safe to delete.");
            }

            var saves = Path.Combine(folder, RegistryManager.SavesFolderName);
            Directory.CreateDirectory(saves);
            foreach (var old in Directory.GetFiles(saves, "*" + RegistryManager.SavesFileExtension)) File.Delete(old);
            ResetDir(Path.Combine(folder, WorldPackage.DecalsDir));
            ResetDir(Path.Combine(folder, WorldPackage.FogDir));

            // Save keys start with the owning profile's id: renumber the host's to our profile, and keep
            // this player's own global entries (key bindings, settings) from the save loaded right now.
            var dict = new Dictionary<string, object>();
            foreach (var kv in sm.SaveDictionary)
                if (!StartsWithProfileId(kv.Key)) dict[kv.Key] = kv.Value;
            string hostPrefix = WorldPackage.KeyPrefix(pkg.HostProfileId);
            string ourPrefix = WorldPackage.KeyPrefix(id);
            foreach (var e in pkg.Entries)
                dict[ourPrefix + e.Key.Substring(hostPrefix.Length)] = e.Value;

            var savePath = Path.Combine(saves, SessionSaveFile);
            RegistryManager.Serialize(savePath, dict);
            if (!File.Exists(savePath)) throw new IOException("the game could not write " + savePath);

            string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            string hostFogPrefix = pkg.HostProfileName + "_";
            foreach (var f in pkg.Files)
            {
                var rel = f.Key;
                // Fog maps are named <profile name>_<n>_fow.png.
                if (rel.StartsWith(WorldPackage.FogDir + "/"))
                {
                    var name = rel.Substring(WorldPackage.FogDir.Length + 1);
                    if (pkg.HostProfileName.Length > 0 && name.StartsWith(hostFogPrefix))
                        rel = WorldPackage.FogDir + "/" + SessionProfileName + "_" + name.Substring(hostFogPrefix.Length);
                }
                var dest = Path.GetFullPath(Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("rejected path " + rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                File.WriteAllBytes(dest, f.Value);
            }

            var profile = sm.RegisteredProfiles.Find(p => p.ID == id);
            if (profile == null)
            {
                profile = new PlayerProfile(id, SessionProfileName);
                sm.RegisteredProfiles.Add(profile);
            }
            return profile;
        }

        private static bool StartsWithProfileId(string key)
        {
            int i = 0;
            while (i < key.Length && key[i] >= '0' && key[i] <= '9') i++;
            return i > 0 && i < key.Length && key[i] == '_';
        }

        private static int NextFreeProfileId(SaveManager sm)
        {
            int max = 0;
            foreach (var p in sm.RegisteredProfiles) max = Math.Max(max, p.ID);
            foreach (var dir in Directory.GetDirectories(ProfilesDir))
            {
                var parts = Path.GetFileName(dir).Split('_');
                if (int.TryParse(parts[0], out int id)) max = Math.Max(max, id);
            }
            return max + 1;
        }

        private static void ResetDir(string dir)
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
        }

        /// <summary>Runs the game's own profile switch (loads that profile's newest save) and waits for it.</summary>
        public static IEnumerator SelectProfile(PlayerProfile profile)
        {
            var sm = SaveManager.Instance;
            var routine = (IEnumerator<float>)SelectProfileCoroutine.Invoke(sm, new object[] { profile });
            var handle = Timing.RunCoroutine(routine);
            while (handle.IsRunning) yield return null;
        }

        public static void EnterGarage()
        {
            var menu = UnityEngine.Object.FindObjectOfType<MainMenuGUIManager>();
            if (menu != null) menu.OnClickhHangar();
        }

        /// <summary>Leaves the current level for the main menu the way the pause menu does (saves first).</summary>
        public static bool GoToMenu()
        {
            var gm = GameManager.Instance;
            if (gm == null || InMenu || gm.IsBeingSavedOrLoaded) return false;
            gm.BackToMenuCalled();
            return true;
        }
    }
}
