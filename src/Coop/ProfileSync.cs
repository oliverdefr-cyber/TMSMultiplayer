using System;
using System.IO;
using Com.DeGenerals.TankMechanicSimulator;
using HarmonyLib;
using TMSMultiplayer.Net;
using TMSMultiplayer.Presence;
using TMSMultiplayer.World;

namespace TMSMultiplayer.Coop
{
    /// <summary>
    /// Host-side progression mirrored to guests while playing. Upgrades: the host unlocks one, every guest
    /// unlocks the same one through the game's own PlayerProfile.OnUpgradeUnlocked (tools, rooms and
    /// passive bonuses all hang off that). Guests can't unlock upgrades themselves (see HostOnly).
    /// </summary>
    internal static class ProfileSync
    {
        private static bool _applying;

        public static void Patch()
        {
            var target = AccessTools.Method(typeof(PlayerProfile), "OnUpgradeUnlocked");
            if (target == null) { Plugin.Log.LogWarning("Upgrade sync: PlayerProfile.OnUpgradeUnlocked not found."); return; }
            try
            {
                new Harmony(Plugin.Guid + ".profilesync").Patch(target, postfix: new HarmonyMethod(typeof(ProfileSync), nameof(UpgradeUnlockedPostfix)));
                Plugin.Log.LogInfo("Upgrade sync hook installed.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Upgrade sync: patch failed: " + e.Message);
            }
        }

        private static void UpgradeUnlockedPostfix(UpgradeInfo unlockedUpgrade)
        {
            var s = Session.Instance;
            if (_applying || unlockedUpgrade == null || s == null || !s.Ready || !s.Lobby.InLobby || !s.Lobby.IsHost) return;
            if (!GameWorld.InGarage || s.Remotes.Count == 0) return;

            var msg = Protocol.Build(MsgType.UpgradeUnlocked, w =>
            {
                w.Write(unlockedUpgrade.ID);
                w.Write((int)unlockedUpgrade.GroupType);
            });
            foreach (var r in s.Remotes.Values) s.SendTo(r.Id, msg, true);
            Plugin.Log.LogInfo($"Upgrade sync: sent {unlockedUpgrade.GroupType} #{unlockedUpgrade.ID}");
        }

        public static void OnUpgradeMessage(RemotePlayer from, BinaryReader r)
        {
            int id = r.ReadInt32();
            var group = (UpgradeGroupType)r.ReadInt32();

            var s = Session.Instance;
            if (!HostOnly.IsGuest || from.Id != s.Lobby.Owner || !GameWorld.InGarage) return;

            var profile = SaveManager.Instance?.SelectedProfile;
            if (profile?.AllUpgrades == null) return;
            var info = Array.Find(profile.AllUpgrades, u => u != null && u.ID == id && u.GroupType == group);
            if (info == null) { Plugin.Log.LogWarning($"Upgrade sync: unknown upgrade {group} #{id}"); return; }
            if (profile.CheckUpgradeUnlocked(id, group) != null) return; // already have it

            _applying = true;
            try
            {
                profile.OnUpgradeUnlocked(info);
                s.AddSystemLine($"{from.Name} unlocked an upgrade.");
                Plugin.Log.LogInfo($"Upgrade sync: unlocked {group} #{id} from {from.Name}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Upgrade sync: unlocking {group} #{id} failed: {e}");
            }
            finally
            {
                _applying = false;
            }
        }
    }
}
