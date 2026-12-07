using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using TMSMultiplayer.UI;
using UnityEngine;

namespace TMSMultiplayer
{
    [BepInPlugin(Guid, Name, Version)]
    [BepInProcess("TankMechanicSimulator.exe")]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "tmsmp.multiplayer";
        public const string Name = "TMS Multiplayer";
        public const string Version = "0.1.3";

        internal static ManualLogSource Log;
        internal static ConfigEntry<KeyCode> MenuKey;
        internal static ConfigEntry<int> MaxPlayers;
        internal static ConfigEntry<float> SendRate;
        internal static ConfigEntry<bool> ShowNameTags;
        internal static ConfigEntry<bool> AutoUpdate;
        internal static ConfigEntry<string> UpdateRepo;

        private void Awake()
        {
            Log = Logger;

            MenuKey = Config.Bind("General", "MenuKey", KeyCode.F7,
                "Key that opens the multiplayer window.");
            AutoUpdate = Config.Bind("Updates", "AutoUpdate", true,
                "On game start, download the latest release from GitHub if it is newer. Applies on the next start.");
            UpdateRepo = Config.Bind("Updates", "Repository", "oliverdefr-cyber/TMSMultiplayer",
                "GitHub owner/repo whose latest release is used for updates.");
            ShowNameTags = Config.Bind("General", "ShowNameTags", true,
                "Show Steam names above other players.");
            MaxPlayers = Config.Bind("Lobby", "MaxPlayers", 4,
                new ConfigDescription("Lobby size when hosting.", new AcceptableValueRange<int>(2, 8)));
            SendRate = Config.Bind("Network", "SendRate", 20f,
                new ConfigDescription("Player position updates sent per second.", new AcceptableValueRange<float>(5f, 60f)));

            // Own root object so scene loads and BepInEx's manager object can't take us down.
            var root = new GameObject("TMSMultiplayer");
            DontDestroyOnLoad(root);
            root.hideFlags = HideFlags.HideAndDontSave;
            root.AddComponent<Session>();
            root.AddComponent<MultiplayerUI>();
            root.AddComponent<GameFixes>();
            root.AddComponent<Updater>().PluginPath = Info.Location;

            Log.LogInfo($"{Name} {Version} loaded. Press {MenuKey.Value} in game to open the multiplayer window.");
        }
    }
}
