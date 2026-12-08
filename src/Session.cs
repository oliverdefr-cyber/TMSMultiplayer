using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Steamworks;
using GameSteamManager = Com.DeGenerals.TankMechanicSimulator.SteamManager;
using TMSMultiplayer.Net;
using TMSMultiplayer.Presence;
using UnityEngine;

namespace TMSMultiplayer
{
    internal struct ChatLine
    {
        public string Author; // null for system messages
        public string Text;
        public float Time;
    }

    /// <summary>
    /// Ties lobby, transport and presence together. Topology is a full mesh: every member sends its
    /// own presence to every other member, so nothing breaks when the lobby owner leaves.
    /// </summary>
    internal sealed class Session : MonoBehaviour
    {
        public static Session Instance { get; private set; }

        public LobbyManager Lobby { get; private set; }
        public bool Ready { get; private set; }
        public string Status { get; private set; } = "Waiting for Steam...";
        public readonly Dictionary<ulong, RemotePlayer> Remotes = new Dictionary<ulong, RemotePlayer>();
        public readonly List<ChatLine> Chat = new List<ChatLine>();

        private SteamTransport _transport;
        private float _nextSend;
        private bool _initFailed;

        private void Awake()
        {
            Instance = this;
        }

        private void Update()
        {
            if (!Ready)
            {
                TryInit();
                return;
            }

            _transport.Poll();

            float now = Time.unscaledTime;
            bool due = now >= _nextSend;
            if (due) _nextSend = now + 1f / Plugin.SendRate.Value;

            if (Lobby.InLobby && Remotes.Count > 0 && due) BroadcastState();
            if (_echo != null && due) PushEcho(now);

            if (Remotes.Count == 0 && _echo == null) return;
            var scene = LocalPlayer.SceneName;
            var cam = LocalPlayer.Camera;
            foreach (var r in Remotes.Values) r.Tick(now, scene, cam);
            _echo?.Tick(now, scene, cam);
        }

        // Never call SteamManager.Initialized / _Instance: if the game's SteamManager doesn't exist yet,
        // that getter creates one, and the real one (on the game's managers object) then destroys its
        // whole GameObject as a "duplicate", which wipes out the main menu. Read the fields instead.
        private static readonly FieldInfo SteamInstanceField =
            typeof(GameSteamManager).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo SteamInitializedField =
            typeof(GameSteamManager).GetField("_Initialized", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static bool IsGameSteamReady()
        {
            if (SteamInstanceField == null || SteamInitializedField == null) return false;
            var instance = SteamInstanceField.GetValue(null) as UnityEngine.Object;
            return instance != null && (bool)SteamInitializedField.GetValue(instance);
        }

        private void TryInit()
        {
            if (_initFailed) return;
            if (SteamInstanceField == null || SteamInitializedField == null)
            {
                _initFailed = true;
                Status = "Incompatible game version (SteamManager changed)";
                Plugin.Log.LogError("SteamManager.s_instance/_Initialized not found; multiplayer disabled.");
                return;
            }
            if (!IsGameSteamReady()) return;
            try
            {
                Lobby = new LobbyManager();
                Lobby.StatusChanged += s => { Status = s; Plugin.Log.LogInfo(s); };
                Lobby.SystemMessage += AddSystemLine;
                Lobby.MembersChanged += OnMembersChanged;
                Lobby.Left += ClearRemotes;
                Lobby.Left += () => World.WorldSync.Instance?.OnLeftLobby();

                _transport = new SteamTransport(id => Lobby.IsMember(id));
                _transport.Received += OnReceived;

                Ready = true;
                Status = "Not in a lobby";
                Plugin.Log.LogInfo("Steam ready, multiplayer available.");
                Lobby.CheckCommandLine();
            }
            catch (Exception e)
            {
                _initFailed = true;
                Status = "Steam networking unavailable (see BepInEx log)";
                Plugin.Log.LogError(e);
            }
        }

        // ---- actions (called by UI) -------------------------------------------------------------

        public void Host() => Lobby?.Host(Plugin.MaxPlayers.Value);
        public void Leave() => Lobby?.Leave();
        public void Invite() => Lobby?.OpenInviteDialog();

        public void SendChat(string text)
        {
            if (!Ready || !Lobby.InLobby || string.IsNullOrWhiteSpace(text)) return;
            text = text.Trim();
            if (text.Length > Protocol.MaxChatLength) text = text.Substring(0, Protocol.MaxChatLength);

            AddLine(SteamFriends.GetPersonaName(), text);
            var data = Protocol.Build(MsgType.Chat, w => w.Write(text));
            foreach (var r in Remotes.Values) _transport.Send(r.Id, data, reliable: true);
        }

        // ---- solo test: echo your own state as a remote player, offset to the side -------------------

        private RemotePlayer _echo;
        public bool EchoEnabled => _echo != null;

        public void ToggleEcho()
        {
            if (_echo != null)
            {
                _echo.Destroy();
                _echo = null;
                return;
            }
            _echo = new RemotePlayer(SteamUser.GetSteamID(), "Echo (you)");
        }

        private void PushEcho(float now)
        {
            // Full round trip through the wire format, exactly like a real peer's packet.
            var data = Protocol.Build(MsgType.State, LocalPlayer.Capture().Write);
            using (var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
            {
                r.ReadByte(); r.ReadByte(); // version, type
                var s = PlayerState.Read(r);
                s.Feet += Quaternion.Euler(0f, s.Yaw, 0f) * Vector3.right * 2f;
                if (s.Vehicle != null) s.Vehicle.Position += s.Vehicle.Rotation * Vector3.right * 4f;
                _echo.Push(s, now);
            }
        }

        // ---- lobby events -----------------------------------------------------------------------

        private void OnMembersChanged()
        {
            var current = new HashSet<ulong>();
            foreach (var id in Lobby.Members)
            {
                current.Add(id.m_SteamID);
                if (Remotes.ContainsKey(id.m_SteamID)) continue;

                Remotes[id.m_SteamID] = new RemotePlayer(id, LobbyManager.NameOf(id));
                SendHello(id);
            }

            foreach (var key in new List<ulong>(Remotes.Keys))
            {
                if (current.Contains(key)) continue;
                Remotes[key].Destroy();
                _transport.Close(new CSteamID(key));
                Remotes.Remove(key);
            }

            _transport.RecheckPending();
        }

        private void ClearRemotes()
        {
            foreach (var r in Remotes.Values)
            {
                r.Destroy();
                _transport.Close(r.Id);
            }
            Remotes.Clear();
        }

        // ---- networking -------------------------------------------------------------------------

        private void SendHello(CSteamID to)
        {
            var data = Protocol.Build(MsgType.Hello, w => w.Write(Plugin.Version));
            _transport.Send(to, data, reliable: true);
        }

        private void BroadcastState()
        {
            var state = LocalPlayer.Capture();
            var data = Protocol.Build(MsgType.State, state.Write);
            foreach (var r in Remotes.Values) _transport.Send(r.Id, data, reliable: false);
        }

        private void OnReceived(CSteamID sender, byte[] data)
        {
            if (!Remotes.TryGetValue(sender.m_SteamID, out var remote)) return; // not in our lobby
            if (data.Length < 2) return;

            using (var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
            {
                byte version = r.ReadByte();
                if (version != Protocol.Version) return; // lobby gate should prevent this; ignore quietly

                switch ((MsgType)r.ReadByte())
                {
                    case MsgType.Hello:
                        remote.ModVersion = r.ReadString();
                        if (remote.ModVersion != Plugin.Version)
                            AddSystemLine($"{remote.Name} runs TMS Multiplayer {remote.ModVersion} (you: {Plugin.Version})");
                        break;

                    case MsgType.State:
                        remote.Push(PlayerState.Read(r), Time.unscaledTime);
                        break;

                    case MsgType.Chat:
                        var text = r.ReadString();
                        if (text.Length > Protocol.MaxChatLength) text = text.Substring(0, Protocol.MaxChatLength);
                        AddLine(remote.Name, text);
                        break;

                    case MsgType.WorldRequest:
                    case MsgType.WorldBegin:
                    case MsgType.WorldChunk:
                    case MsgType.WorldAck:
                    case MsgType.WorldDeny:
                        World.WorldSync.Instance?.OnMessage(remote, (MsgType)data[1], r);
                        break;

                    case MsgType.PartState:
                        Coop.PartSync.Instance?.OnMessage(remote, r);
                        break;

                    case MsgType.UpgradeUnlocked:
                        Coop.ProfileSync.OnUpgradeMessage(remote, r);
                        break;

                    case MsgType.StorageState:
                        Coop.StorageSync.Instance?.OnSnapshot(remote, r);
                        break;
                }
            }
        }

        // ---- chat log ---------------------------------------------------------------------------

        public void AddSystemLine(string text) => AddLine(null, text);

        public bool SendTo(CSteamID to, byte[] data, bool reliable) => Ready && _transport.Send(to, data, reliable);

        private void AddLine(string author, string text)
        {
            Chat.Add(new ChatLine { Author = author, Text = text, Time = Time.unscaledTime });
            if (Chat.Count > 100) Chat.RemoveAt(0);
        }

        private void OnApplicationQuit()
        {
            Lobby?.Dispose();
            _transport?.Dispose();
        }
    }
}
