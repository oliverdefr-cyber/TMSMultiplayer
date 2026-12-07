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
        public const string Version = "0.1.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<KeyCode> MenuKey;
        internal static ConfigEntry<int> MaxPlayers;
        internal static ConfigEntry<float> SendRate;
        internal static ConfigEntry<bool> ShowNameTags;

        private void Awake()
        {
            Log = Logger;

            MenuKey = Config.Bind("General", "MenuKey", KeyCode.F7,
                "Key that opens the multiplayer window.");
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

            Log.LogInfo($"{Name} {Version} loaded. Press {MenuKey.Value} in game to open the multiplayer window.");
        }
    }
}
