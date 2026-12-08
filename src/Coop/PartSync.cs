using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using Com.DeGenerals.TankMechanicSimulator;
using HarmonyLib;
using TMSMultiplayer.Net;
using TMSMultiplayer.Presence;
using TMSMultiplayer.World;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TMSMultiplayer.Coop
{
    /// <summary>
    /// Shared repair: every part change one player makes shows up for everyone in the same world.
    ///
    /// The game already serializes a part's whole state into one save line whenever it changes
    /// (Element.SaveThisElement -> SaveManager.SaveData), e.g. "Assembled_PaintToCamo_100_0_0_0_...=screws=prop".
    /// We catch that line, send it, and the receiver feeds it to the game's own loader
    /// (Element.LoadData + SetLoadedData), the same path a save load takes. Finishing a screw doesn't save
    /// the part, so that triggers a save of its parent part ourselves. Hull pieces (UnInteractableElement:
    /// cleaning stages) are sent in their own save format.
    ///
    /// Parts are addressed by tank id + mark + index in the tank's arrays, which are identical on every
    /// machine because everyone loaded the same world.
    /// </summary>
    internal sealed class PartSync : MonoBehaviour
    {
        public static PartSync Instance { get; private set; }

        private const byte KindElement = 1;
        private const byte KindUnInteractable = 2;
        private const float SettleAfterSceneLoad = 8f; // the level's own init flips thousands of states

        /// <summary>True while applying a remote change: nothing we do then is sent back out.</summary>
        private static bool _applying;
        private static Element _savingElement;

        private static readonly MethodInfo SaveOneElement = AccessTools.Method(typeof(SaveManager), "SaveOneElement");

        private readonly Dictionary<Element, string> _pendingElements = new Dictionary<Element, string>();
        private readonly HashSet<Element> _screwDirty = new HashSet<Element>();
        private readonly HashSet<UnInteractableElement> _hullDirty = new HashSet<UnInteractableElement>();
        private readonly HashSet<TankModule> _moduleDirty = new HashSet<TankModule>();
        private const byte KindModule = 3;
        private readonly List<Tank> _tanks = new List<Tank>();
        private float _sceneLoadedAt;
        private bool _patched;

        public int Sent { get; private set; }
        public int Applied { get; private set; }

        private void Awake()
        {
            Instance = this;
            SceneManager.sceneLoaded += (s, m) => { _sceneLoadedAt = Time.unscaledTime; _tanks.Clear(); ClearPending(); };
            Patch();
        }

        // ---- Harmony hooks ------------------------------------------------------------------------

        private void Patch()
        {
            var harmony = new Harmony(Plugin.Guid + ".partsync");
            int ok = 0;
            ok += TryPatch(harmony, AccessTools.Method(typeof(Element), "SaveThisElement"), nameof(SaveThisElementPrefix), nameof(SaveThisElementPostfix));
            ok += TryPatch(harmony, AccessTools.Method(typeof(SaveManager), "SaveData"), null, nameof(SaveDataPostfix));
            ok += TryPatch(harmony, AccessTools.Method(typeof(Screw), "FinishInteraction"), null, nameof(ScrewFinishedPostfix));
            ok += TryPatch(harmony, AccessTools.Method(typeof(UnInteractableElement), "SwitchState"), null, nameof(HullChangedPostfix));
            ok += TryPatch(harmony, AccessTools.Method(typeof(UnInteractableElement), "SwitchDirtState"), null, nameof(HullChangedPostfix));
            ok += TryPatch(harmony, AccessTools.Method(typeof(TankModule), "OnManageStand"), nameof(ModuleStandPrefix), nameof(ModuleStandPostfix));
            _patched = ok == 6 && SaveOneElement != null;
            if (_patched) Plugin.Log.LogInfo("Part sync hooks installed.");
            else Plugin.Log.LogError($"Part sync disabled: only {ok}/6 hooks installed (game version changed?).");

            // Optional: which storage slot a mounted part came from, so the host can take it out of its storage.
            if (TryPatch(harmony, AccessTools.Method(typeof(PlayerProfile), "OnElementAssembled"), nameof(ElementAssembledPrefix), null) == 0)
                Plugin.Log.LogWarning("Part sync: storage slot tracking unavailable; the host will match mounted parts by name.");
        }

        /// <summary>Storage slot a part was mounted from: list key ("" = loose parts), index, part name.</summary>
        private sealed class StorageSource { public string Key; public int Index; public string Name; }

        private static StorageSource _mountStash;
        private readonly Dictionary<Element, StorageSource> _mountFrom = new Dictionary<Element, StorageSource>();

        // Element.SwitchElementState(Assembled, informProfile) calls this, then SaveThisElement on the same part.
        private static void ElementAssembledPrefix(ElementInfo __0)
        {
            _mountStash = null;
            if (_applying || Instance == null || !Instance.Capturing || __0 == null) return;
            if (StorageSync.Locate(__0, out var key, out var index))
                _mountStash = new StorageSource { Key = key, Index = index, Name = __0.GameObjectName };
        }

        // Engine/turret to a stand and back. OnManageStand calls itself for the turret interior; only the
        // outermost call is sent, the receiver's game repeats the nested one on its own.
        private static int _standDepth;

        private static void ModuleStandPrefix() => _standDepth++;

        private static void ModuleStandPostfix(TankModule __instance)
        {
            _standDepth--;
            if (_standDepth > 0 || _applying || Instance == null || !Instance.Capturing || __instance == null) return;
            Instance._moduleDirty.Add(__instance);
        }

        private static int TryPatch(Harmony h, MethodInfo target, string prefix, string postfix)
        {
            if (target == null) return 0;
            try
            {
                h.Patch(target,
                    prefix: prefix == null ? null : new HarmonyMethod(typeof(PartSync), prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(typeof(PartSync), postfix));
                return 1;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Patching {target.DeclaringType?.Name}.{target.Name} failed: {e.Message}");
                return 0;
            }
        }

        private static void SaveThisElementPrefix(Element __instance)
        {
            if (!_applying && Instance != null && Instance.Capturing)
            {
                _savingElement = __instance;
                if (_mountStash != null) { Instance._mountFrom[__instance] = _mountStash; _mountStash = null; }
            }
        }

        private static void SaveThisElementPostfix() => _savingElement = null;

        private static void SaveDataPostfix(string key, string dataToSave)
        {
            if (_savingElement != null && dataToSave != null) Instance._pendingElements[_savingElement] = dataToSave;
        }

        private static void ScrewFinishedPostfix(Screw __instance)
        {
            if (_applying || Instance == null || !Instance.Capturing) return;
            var el = __instance.ParentElementReference;
            if (el != null) Instance._screwDirty.Add(el);
        }

        private static void HullChangedPostfix(UnInteractableElement __instance)
        {
            if (_applying || Instance == null || !Instance.Capturing) return;
            Instance._hullDirty.Add(__instance);
        }

        // ---- when to sync -------------------------------------------------------------------------

        /// <summary>We are in a shared world: the host's own, or the host's copy on a client.</summary>
        private static bool InSharedWorld
        {
            get
            {
                var s = Session.Instance;
                if (s == null || !s.Ready || !s.Lobby.InLobby || !GameWorld.InGarage) return false;
                return s.Lobby.IsHost || WorldSync.InHostWorld;
            }
        }

        /// <summary>Echo test: our own changes loop back through the apply path.</summary>
        private static bool Loopback => Session.Instance != null && Session.Instance.EchoEnabled && GameWorld.InGarage;

        private bool Capturing => _patched && ((InSharedWorld && Session.Instance.Remotes.Count > 0) || Loopback)
                                  && Time.unscaledTime - _sceneLoadedAt > SettleAfterSceneLoad
                                  && !(GameManager.Instance != null && GameManager.Instance.IsBeingSavedOrLoaded);

        private void ClearPending()
        {
            _pendingElements.Clear();
            _screwDirty.Clear();
            _hullDirty.Clear();
            _moduleDirty.Clear();
            _mountFrom.Clear();
            _mountStash = null;
        }

        // ---- sending ------------------------------------------------------------------------------

        private void LateUpdate()
        {
            if (!Capturing) { ClearPending(); return; }

            // A finished screw: save its part ourselves (in memory only) so the hook above catches the line.
            if (_screwDirty.Count > 0)
            {
                var sm = SaveManager.Instance;
                foreach (var el in _screwDirty)
                {
                    if (el == null || _pendingElements.ContainsKey(el) || sm == null) continue;
                    _savingElement = el;
                    try { SaveOneElement.Invoke(sm, new object[] { el, false }); }
                    catch (Exception e) { Plugin.Log.LogWarning("Saving part for sync failed: " + e.Message); }
                    finally { _savingElement = null; }
                }
                _screwDirty.Clear();
            }

            foreach (var kv in _pendingElements)
            {
                var el = kv.Key;
                if (el == null) continue;
                var tank = el.TankReference;
                int index = tank != null ? Array.IndexOf(tank.ElementArray, el) : -1;
                if (index < 0) continue;
                _mountFrom.TryGetValue(el, out var source);
                Send(KindElement, tank, index, kv.Value, el.name, source);
            }
            _pendingElements.Clear();
            _mountFrom.Clear();

            foreach (var hull in _hullDirty)
            {
                if (hull == null) continue;
                var tank = hull.TankReference;
                int index = tank != null ? Array.IndexOf(tank.UnInteractablesArray, hull) : -1;
                if (index < 0) continue;
                // Same layout as the game's own save line for these: state_dirtState_dirtProgress.
                string data = hull.State + "_" + hull.CurrentDirtState + "_" + hull.DirtProgress.ToString(CultureInfo.CurrentCulture);
                Send(KindUnInteractable, tank, index, data, hull.name);
            }
            _hullDirty.Clear();

            foreach (var module in _moduleDirty)
            {
                if (module == null) continue;
                var tank = module.ParentTankReference;
                int index = tank != null ? Array.IndexOf(tank.TankModuleArray, module) : -1;
                if (index < 0) continue;
                // Final placement: "OnStand_<standId>" or "Inside_-1".
                var stand = module.OccupiedStand;
                bool onStand = module.CurrentState == ModuleState.OnStand && stand != null;
                string data = (onStand ? ModuleState.OnStand : ModuleState.Inside) + "_" + (onStand ? stand.ID : -1);
                Send(KindModule, tank, index, data, module.name);
            }
            _moduleDirty.Clear();
        }

        private void Send(byte kind, Tank tank, int index, string data, string what, StorageSource source = null)
        {
            var s = Session.Instance;
            char sep = DecimalSeparator;
            var msg = Protocol.Build(MsgType.PartState, w =>
            {
                w.Write(kind);
                w.Write(tank.ID);
                w.Write(tank.TankMarkString ?? "");
                w.Write(index);
                w.Write(sep);
                w.Write(data);
                // Optional trailer (older versions stop reading before it): the storage slot a part was mounted from.
                if (source != null)
                {
                    w.Write(source.Key ?? "");
                    w.Write(source.Index);
                    w.Write(source.Name ?? "");
                }
            });
            if (InSharedWorld) foreach (var r in s.Remotes.Values) s.SendTo(r.Id, msg, true);
            Sent++;
            Plugin.Log.LogInfo($"Part sync: sent {tank.TankMarkString}#{tank.ID} {what} = {data}");

            if (Loopback)
            {
                using (var r = new BinaryReader(new MemoryStream(msg), System.Text.Encoding.UTF8))
                {
                    r.ReadByte(); r.ReadByte(); // version, type
                    Receive("Echo", r, loopback: true);
                }
            }
        }

        private static char DecimalSeparator => CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator is string s && s.Length == 1 ? s[0] : '.';

        // ---- receiving ----------------------------------------------------------------------------

        public void OnMessage(RemotePlayer from, BinaryReader r) => Receive(from.Name, r, loopback: false);

        private void Receive(string fromName, BinaryReader r, bool loopback)
        {
            byte kind = r.ReadByte();
            int tankId = r.ReadInt32();
            string mark = r.ReadString();
            int index = r.ReadInt32();
            char sep = r.ReadChar();
            string data = r.ReadString();
            string srcKey = null, srcName = null;
            int srcIndex = -1;
            if (r.BaseStream.Position < r.BaseStream.Length)
            {
                srcKey = r.ReadString();
                srcIndex = r.ReadInt32();
                srcName = r.ReadString();
            }

            if (!_patched || !(loopback || InSharedWorld) || data.Length > 15000) return;

            // Floats in these lines are written in the sender's locale ("0,5" vs "0.5"); the game parses with ours.
            char mine = DecimalSeparator;
            if (sep != mine && (sep == ',' || sep == '.') && (mine == ',' || mine == '.')) data = data.Replace(sep, mine);

            var tank = FindTank(tankId, mark);
            if (tank == null) { Plugin.Log.LogWarning($"Part sync: no tank {mark}#{tankId} here (from {fromName})."); return; }

            _applying = true;
            try
            {
                if (kind == KindElement)
                {
                    if (tank.ElementArray == null || index < 0 || index >= tank.ElementArray.Length) return;
                    var el = tank.ElementArray[index];
                    if (el == null) return;
                    var before = el.CurrentState;
                    el.LoadData(data);
                    el.SetLoadedData();
                    SaveOneElement.Invoke(SaveManager.Instance, new object[] { el, false }); // keep our save in step
                    Plugin.Log.LogInfo($"Part sync: {fromName} changed {mark}#{tankId} {el.name} = {data}");

                    // Storage is the host's: a part a guest took off goes into it, one a guest mounted comes out.
                    var s = Session.Instance;
                    if (!loopback && s != null && s.Lobby.IsHost)
                        StorageSync.Instance?.HostOnGuestPartChange(el, before, srcKey, srcIndex, srcName, fromName);
                }
                else if (kind == KindUnInteractable)
                {
                    if (tank.UnInteractablesArray == null || index < 0 || index >= tank.UnInteractablesArray.Length) return;
                    var hull = tank.UnInteractablesArray[index];
                    if (hull == null) return;
                    hull.LoadData(data);
                    SaveManager.Instance.SaveUnInteractable(hull);
                    Plugin.Log.LogInfo($"Part sync: {fromName} changed {mark}#{tankId} {hull.name} = {data}");
                }
                else if (kind == KindModule)
                {
                    if (tank.TankModuleArray == null || index < 0 || index >= tank.TankModuleArray.Length) return;
                    var module = tank.TankModuleArray[index];
                    if (module == null || !ApplyModule(module, data)) return;
                    Plugin.Log.LogInfo($"Part sync: {fromName} moved {mark}#{tankId} {module.name} = {data}");
                }
                else return;
                Applied++;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Part sync: applying {mark}#{tankId}[{index}] from {fromName} failed: {e}");
            }
            finally
            {
                _applying = false;
            }
        }

        /// <summary>Puts a module where the sender has it, the same calls the game makes (load / freeing a stand).</summary>
        private static bool ApplyModule(TankModule module, string data)
        {
            var parts = data.Split('_');
            if (parts.Length != 2 || !int.TryParse(parts[1], out int standId)) return false;
            bool toStand = parts[0] == ModuleState.OnStand.ToString();

            if (toStand)
            {
                var wm = WarehouseManager.Instance;
                if (wm == null) return false;
                var stand = wm.GetStandByID(module.IsEngine ? WarehouseStandType.Engine : WarehouseStandType.Turret, standId);
                if (stand == null) { Plugin.Log.LogWarning($"Part sync: stand {standId} not found for {module.name}."); return false; }
                if (module.CurrentState == ModuleState.OnStand && module.OccupiedStand == stand) return true;
                module.OnManageStand(false, stand, true, true);
            }
            else
            {
                if (module.CurrentState != ModuleState.OnStand) return true;
                module.OnManageStand(true, null, false, true);
            }
            SaveManager.Instance.SaveTankModule(module);

            // What WarehouseManager._RepositionCoroutine does right after its own OnManageStand: without the
            // occlusion rebuild the module's parts stay culled at their old spot (invisible until hovered).
            try { GameManager.Instance?.DamageManagerReference?.UpdateBulletMark(); }
            catch (Exception e) { Plugin.Log.LogDebug("UpdateBulletMark after module move failed: " + e.Message); }
            try { OcclusionCulling.ReInit(); }
            catch (Exception e) { Plugin.Log.LogWarning("Occlusion rebuild after module move failed: " + e.Message); }
            return true;
        }

        private Tank FindTank(int id, string mark)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var t in _tanks)
                    if (t != null && t.ID == id && t.TankMarkString == mark) return t;
                if (pass == 0)
                {
                    _tanks.Clear();
                    _tanks.AddRange(FindObjectsOfType<Tank>());
                }
            }
            return null;
        }
    }
}
