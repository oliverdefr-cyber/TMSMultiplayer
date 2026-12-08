using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Com.DeGenerals.TankMechanicSimulator;
using HarmonyLib;
using TMSMultiplayer.Net;
using TMSMultiplayer.Presence;
using TMSMultiplayer.World;
using UnityEngine;

namespace TMSMultiplayer.Coop
{
    /// <summary>
    /// Storage (free parts), money and reputation belong to the host.
    ///
    /// Host -> guests: a snapshot of the host's storage lists (in the game's own save format, via
    /// SaveManager.ElementInfoDataToString) plus money and reputation, sent whenever it changes. Guests
    /// replace their lists with it, the way the game's loader fills them.
    ///
    /// Guests -> host: part changes already arrive through PartSync. When a guest takes a part off, the
    /// host files it into its storage like the game does; when a guest mounts a part from storage, the
    /// guest says which storage slot it used, and the host takes that entry out of its storage.
    /// </summary>
    internal sealed class StorageSync : MonoBehaviour
    {
        public static StorageSync Instance { get; private set; }

        private const float SnapshotInterval = 1.5f;
        private const int MaxSnapshotChars = 400_000;
        public const string LooseKey = ""; // PlayerProfile.FreeElements, as opposed to a per-tank-model list

        private static readonly MethodInfo InfosToString = AccessTools.Method(typeof(SaveManager), "ElementInfoDataToString");
        private static readonly MethodInfo StringToInfos = AccessTools.Method(typeof(SaveManager), "StringToElementInfo");

        private float _nextSnapshot;
        private string _lastSnapshot;
        private readonly HashSet<ulong> _sentTo = new HashSet<ulong>();

        public bool Available => InfosToString != null && StringToInfos != null;

        private void Awake()
        {
            Instance = this;
            if (!Available) Plugin.Log.LogError("Storage sync disabled: SaveManager storage format methods not found.");
        }

        // ---- shared helpers ------------------------------------------------------------------------

        private static PlayerProfile Profile => SaveManager.Instance != null && SaveManager.Instance.HasSelectedProfile ? SaveManager.Instance.SelectedProfile : null;

        /// <summary>Every storage list with its key, in a stable order.</summary>
        private static IEnumerable<KeyValuePair<string, List<ElementInfo>>> Lists(PlayerProfile p)
        {
            if (p.FreeElements != null) yield return new KeyValuePair<string, List<ElementInfo>>(LooseKey, p.FreeElements);
            if (p.FreeElementsSave == null) yield break;
            var keys = new List<string>(p.FreeElementsSave.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (var k in keys)
            {
                var save = p.FreeElementsSave[k];
                if (save?.InfoList != null) yield return new KeyValuePair<string, List<ElementInfo>>(k, save.InfoList);
            }
        }

        /// <summary>Which storage list and slot holds this entry (guest side, before mounting it).</summary>
        public static bool Locate(ElementInfo info, out string key, out int index)
        {
            key = null; index = -1;
            var p = Profile;
            if (p == null || info == null) return false;
            foreach (var kv in Lists(p))
            {
                int i = kv.Value.IndexOf(info);
                if (i >= 0) { key = kv.Key; index = i; return true; }
            }
            return false;
        }

        private static List<ElementInfo> ListFor(PlayerProfile p, string key)
        {
            if (key == LooseKey) return p.FreeElements;
            return p.FreeElementsSave != null && p.FreeElementsSave.TryGetValue(key, out var save) ? save?.InfoList : null;
        }

        private static char DecimalSeparator => CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator is string s && s.Length == 1 ? s[0] : '.';

        // ---- host: a guest changed a part -----------------------------------------------------------

        /// <summary>Host side, right after applying a guest's part change: mirror what the game does with storage.</summary>
        public void HostOnGuestPartChange(Element el, ElementState before, string fromKey, int fromIndex, string fromName, string guest)
        {
            var p = Profile;
            if (p == null || el == null) return;
            var now = el.CurrentState;

            if (before == ElementState.Assembled && now == ElementState.Disassembled)
            {
                // Element.SwitchElementState: new ElementInfo(Info) { NameModifier = NameModifier } -> OnElementDisassembled.
                var info = new ElementInfo(el.Info) { NameModifier = el.NameModifier };
                p.OnElementDisassembled(info, false);
                Plugin.Log.LogInfo($"Storage sync: {guest} took off {el.name}; added to storage.");
                _nextSnapshot = 0f;
            }
            else if (before == ElementState.Disassembled && now == ElementState.Assembled)
            {
                var info = FindStored(p, fromKey, fromIndex, fromName, el);
                if (info == null)
                {
                    Plugin.Log.LogWarning($"Storage sync: {guest} mounted {el.name} but no matching part is in storage.");
                    return;
                }
                p.OnElementAssembled(info, false);
                Plugin.Log.LogInfo($"Storage sync: {guest} mounted {el.name}; removed it from storage.");
                _nextSnapshot = 0f;
            }
        }

        private static ElementInfo FindStored(PlayerProfile p, string key, int index, string name, Element el)
        {
            // The slot the guest named, if it still holds the same kind of part (the guest's lists mirror ours).
            if (key != null)
            {
                var list = ListFor(p, key);
                if (list != null && index >= 0 && index < list.Count && list[index] != null && list[index].GameObjectName == name)
                    return list[index];
            }
            // Otherwise any stored part of the same kind for the same tank model.
            string want = name ?? el.name;
            foreach (var kv in Lists(p))
                foreach (var info in kv.Value)
                    if (info != null && info.GameObjectName == want && (el.TankReference == null || info.TankMarkString == el.TankReference.TankMarkString))
                        return info;
            return null;
        }

        // ---- host: snapshots --------------------------------------------------------------------------

        private void Update()
        {
            var s = Session.Instance;
            if (!Available || s == null || !s.Ready || !s.Lobby.InLobby || !s.Lobby.IsHost || !GameWorld.InGarage || s.Remotes.Count == 0)
            {
                _sentTo.Clear();
                _lastSnapshot = null;
                return;
            }
            if (Time.unscaledTime < _nextSnapshot) return;
            _nextSnapshot = Time.unscaledTime + SnapshotInterval;

            string snapshot = BuildSnapshot();
            if (snapshot == null) return;
            bool changed = snapshot != _lastSnapshot;
            if (changed) _sentTo.Clear();

            byte[] msg = null;
            foreach (var r in s.Remotes.Values)
            {
                if (_sentTo.Contains(r.Id.m_SteamID)) continue;
                if (msg == null) msg = Protocol.Build(MsgType.StorageState, w => { w.Write(DecimalSeparator); w.Write(snapshot); });
                if (s.SendTo(r.Id, msg, true)) _sentTo.Add(r.Id.m_SteamID);
            }
            if (changed && msg != null) Plugin.Log.LogInfo($"Storage sync: sent storage ({snapshot.Length} chars).");
            _lastSnapshot = snapshot;
        }

        /// <summary>money \n reputation \n listCount \n (key \n data \n)*</summary>
        private static string BuildSnapshot()
        {
            var p = Profile;
            var sm = SaveManager.Instance;
            if (p == null) return null;
            var sb = new StringBuilder();
            sb.Append(p.Money).Append('\n').Append(p.Reputation).Append('\n');
            var lists = new List<KeyValuePair<string, List<ElementInfo>>>(Lists(p));
            sb.Append(lists.Count).Append('\n');
            foreach (var kv in lists)
            {
                string data;
                try { data = (string)InfosToString.Invoke(sm, new object[] { kv.Value }) ?? ""; }
                catch (Exception e) { Plugin.Log.LogWarning($"Storage sync: packing list '{kv.Key}' failed: {e.InnerException?.Message ?? e.Message}"); return null; }
                if (data.IndexOf('\n') >= 0) data = data.Replace("\n", "");
                sb.Append(kv.Key).Append('\n').Append(data).Append('\n');
            }
            if (sb.Length > MaxSnapshotChars) { Plugin.Log.LogWarning("Storage sync: storage too large to send."); return null; }
            return sb.ToString();
        }

        // ---- guest: apply a snapshot ---------------------------------------------------------------------

        public void OnSnapshot(RemotePlayer from, BinaryReader r)
        {
            char sep = r.ReadChar();
            string snapshot = r.ReadString();

            var s = Session.Instance;
            if (!Available || !HostOnly.IsGuest || from.Id != s.Lobby.Owner || !GameWorld.InGarage) return;
            var p = Profile;
            var sm = SaveManager.Instance;
            if (p == null || snapshot.Length > MaxSnapshotChars) return;

            char mine = DecimalSeparator;
            if (sep != mine && (sep == ',' || sep == '.') && (mine == ',' || mine == '.')) snapshot = snapshot.Replace(sep, mine);

            try
            {
                var lines = snapshot.Split('\n');
                int money = int.Parse(lines[0], CultureInfo.InvariantCulture);
                int reputation = int.Parse(lines[1], CultureInfo.InvariantCulture);
                int count = int.Parse(lines[2], CultureInfo.InvariantCulture);
                if (count < 0 || 3 + count * 2 > lines.Length) throw new InvalidDataException("bad list count");

                var parsed = new List<KeyValuePair<string, List<ElementInfo>>>();
                for (int i = 0; i < count; i++)
                {
                    string key = lines[3 + i * 2];
                    string data = lines[4 + i * 2];
                    var infos = data.Length == 0 ? new List<ElementInfo>() : (List<ElementInfo>)StringToInfos.Invoke(sm, new object[] { data });
                    parsed.Add(new KeyValuePair<string, List<ElementInfo>>(key, infos ?? new List<ElementInfo>()));
                }

                // Replace contents in place: the game keeps references to these lists.
                var seen = new HashSet<string>();
                foreach (var kv in parsed)
                {
                    seen.Add(kv.Key);
                    List<ElementInfo> list;
                    if (kv.Key == LooseKey) list = p.FreeElements;
                    else
                    {
                        if (p.FreeElementsSave == null) continue;
                        if (!p.FreeElementsSave.TryGetValue(kv.Key, out var save) || save == null)
                            p.FreeElementsSave[kv.Key] = save = new ElementInfoSave();
                        if (save.InfoList == null) save.InfoList = new List<ElementInfo>();
                        list = save.InfoList;
                    }
                    if (list == null) continue;
                    list.Clear();
                    list.AddRange(kv.Value);
                }
                foreach (var kv in Lists(p))
                    if (!seen.Contains(kv.Key)) kv.Value.Clear();

                // As the game's loader does after filling storage: rebuild the repair queues per tank model.
                var storage = GUIManager.Instance != null ? GUIManager.Instance.StorageManagerReference : null;
                if (storage != null && p.FreeElementsSave != null)
                    foreach (var key in p.FreeElementsSave.Keys)
                        try { storage.InitRepairs(key); } catch { }

                if (p.Money != money) p.Money = money;
                if (p.Reputation != reputation) p.Reputation = reputation;
                Plugin.Log.LogInfo($"Storage sync: got host storage ({parsed.Count} lists), money {money}.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Storage sync: applying host storage failed: " + (e.InnerException?.Message ?? e.Message));
            }
        }
    }
}
