using System;
using System.Reflection;
using Com.DeGenerals.TankMechanicSimulator;
using HarmonyLib;
using TMSMultiplayer.World;

namespace TMSMultiplayer.Coop
{
    /// <summary>
    /// In a host's world, everything that spends or earns money, changes storage, or moves tanks is the
    /// host's call. On a client those buttons do nothing but explain why. Only UI entry points are
    /// blocked, never the game's internal methods, so loading and syncing still work.
    /// </summary>
    internal static class HostOnly
    {
        private static readonly (Type type, string method, string what)[] Actions =
        {
            // Shop
            (typeof(ShopManager), "OnClickAcceptCart", "buying parts"),
            (typeof(ShopManager), "OnClickAcceptTankSummary", "buying tanks"),
            (typeof(ShopManager), "OnClickBuyNewTank", "buying tanks"),
            (typeof(ShopManager), "OnClickBuyBlueprint", "buying blueprints"),
            (typeof(ShopManager), "_OrderMissingPartsCalled", "ordering parts"),
            (typeof(CollectablesShopUIManager), "OnClickCheckoutAccept", "buying collectables"),
            (typeof(Com.DeGenerals.TankMechanicSimulator.UI.Locations.LocationsUIManager), "OnClickFindTankAccept", "finding tanks"),
            (typeof(Com.DeGenerals.TankMechanicSimulator.UI.Locations.LocationsUIManager), "OnClickOrderSpecificVehicle", "ordering vehicles"),

            // Storage, crafting, props
            (typeof(StorageManager), "OnClickSell", "selling parts"),
            (typeof(StorageManager), "OnClickRecycle", "recycling parts"),
            (typeof(StorageManager), "OnClickOutsourceRepairs", "paying for repairs"),
            (typeof(StorageManager), "OnClickProceed", "paying for repairs"),
            (typeof(CraftingUIManager), "OnClickCraftElements", "crafting"),
            (typeof(CraftingUIManager), "OnClickBuildTankSummaryAccept", "crafting"),
            (typeof(PropUIManager), "OnClickSellItem", "selling items"),
            (typeof(PropUIManager), "OnClickSellCategory", "selling items"),
            (typeof(PropUIManager), "OnClickSellCategoryAll", "selling items"),
            (typeof(PropUIManager), "OnClickSummaryAccept", "selling items"),
            (typeof(PropCategoryGUIItem), "OnClickSellAll", "selling items"),

            // Upgrades (reputation)
            (typeof(UpgradeUIManager), "OnClickUnlockUpgrade", "unlocking upgrades"),

            // Money and contracts
            (typeof(BankManager), "OnClickTakeLoan", "taking loans"),
            (typeof(BankManager), "OnClickPayOffLoan", "paying off loans"),
            (typeof(EmailManager), "OnClickJobAccept", "accepting jobs"),
            (typeof(DesktopManager), "OnClickSearchContract", "searching contracts"),
            (typeof(OrganizerManager), "OnClickAcceptFailingJob", "handing in jobs"),

            // Tanks
            (typeof(TankAnalisysUIManager), "OnClickBuy", "buying tanks"),
            (typeof(TankAnalisysUIManager), "OnClickSell", "selling tanks"),
            (typeof(TankAnalisysUIManager), "OnClickOrderMissingParts", "ordering parts"),
            (typeof(TankAnalisysUIManager), "OnClickSummaryAccept", "buying or selling tanks"),
            (typeof(TankManager), "OnClickMoveTank", "moving tanks"),
            (typeof(TankManager), "OnClickSell", "selling tanks"),
            (typeof(TankManager), "OnClickSummaryAccept", "moving or selling tanks"),
            (typeof(TankManagerSlotGUIItem), "OnClickTankMoveTo", "moving tanks"),
            (typeof(WarehouseManager), "OnRadialMenuTankMoveToSelected", "moving tanks"),
            (typeof(WarehouseManager), "OnRadialMenuTankSwitchPosition", "moving tanks"),
            (typeof(WarehouseManager), "OnRadialMenuSlotSelected", "moving tanks"),
        };

        private static readonly System.Collections.Generic.Dictionary<MethodBase, string> What =
            new System.Collections.Generic.Dictionary<MethodBase, string>();

        /// <summary>A client playing in someone else's world.</summary>
        public static bool IsGuest
        {
            get
            {
                var s = Session.Instance;
                return s != null && s.Ready && s.Lobby.InLobby && !s.Lobby.IsHost && WorldSync.InHostWorld;
            }
        }

        public static void Patch()
        {
            var harmony = new Harmony(Plugin.Guid + ".hostonly");
            var prefix = new HarmonyMethod(typeof(HostOnly), nameof(Prefix));
            int ok = 0;
            foreach (var (type, name, what) in Actions)
            {
                var method = AccessTools.Method(type, name);
                if (method == null) { Plugin.Log.LogWarning($"Host-only: {type.Name}.{name} not found (game changed?)"); continue; }
                try
                {
                    harmony.Patch(method, prefix: prefix);
                    What[method] = what;
                    ok++;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Host-only: patching {type.Name}.{name} failed: {e.Message}");
                }
            }
            Plugin.Log.LogInfo($"Host-only actions guarded: {ok}/{Actions.Length}.");
        }

        private static bool Prefix(MethodBase __originalMethod)
        {
            if (!IsGuest) return true;
            What.TryGetValue(__originalMethod, out var what);
            UI.MultiplayerUI.ShowNotice($"Only the host can do that ({what ?? "host action"}).");
            Plugin.Log.LogInfo($"Host-only: blocked {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}");
            return false;
        }
    }
}
