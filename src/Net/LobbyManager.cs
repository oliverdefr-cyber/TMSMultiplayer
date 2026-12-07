using System;
using System.Collections.Generic;
using Steamworks;

namespace TMSMultiplayer.Net
{
    /// <summary>
    /// Friends-only Steam lobby. Joining works through the Steam overlay invite, the friends list
    /// "Join Game" button, or launching with +connect_lobby &lt;id&gt;.
    /// </summary>
    internal sealed class LobbyManager : IDisposable
    {
        private const string KeyProtocol = "tmsmp_proto";
        private const string KeyModVersion = "tmsmp_version";

        public CSteamID LobbyId { get; private set; } = CSteamID.Nil;
        public bool InLobby => LobbyId != CSteamID.Nil;
        public bool Busy { get; private set; }
        public bool IsHost => InLobby && SteamMatchmaking.GetLobbyOwner(LobbyId) == SteamUser.GetSteamID();
        public CSteamID Owner => InLobby ? SteamMatchmaking.GetLobbyOwner(LobbyId) : CSteamID.Nil;

        /// <summary>Other members, never including the local user.</summary>
        public readonly List<CSteamID> Members = new List<CSteamID>();

        public event Action MembersChanged;
        public event Action Left;
        public event Action<string> StatusChanged;
        public event Action<string> SystemMessage;

        private readonly CallResult<LobbyCreated_t> _created;
        private readonly Callback<LobbyEnter_t> _entered;
        private readonly Callback<LobbyChatUpdate_t> _chatUpdate;
        private readonly Callback<GameLobbyJoinRequested_t> _joinRequested;
        private readonly Callback<GameRichPresenceJoinRequested_t> _richPresenceJoin;

        public LobbyManager()
        {
            _created = CallResult<LobbyCreated_t>.Create(OnCreated);
            _entered = Callback<LobbyEnter_t>.Create(OnEntered);
            _chatUpdate = Callback<LobbyChatUpdate_t>.Create(OnChatUpdate);
            _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(r => Join(r.m_steamIDLobby));
            _richPresenceJoin = Callback<GameRichPresenceJoinRequested_t>.Create(r => TryJoinFromConnectString(r.m_rgchConnect));
        }

        public static string NameOf(CSteamID id)
        {
            return id == SteamUser.GetSteamID() ? SteamFriends.GetPersonaName() : SteamFriends.GetFriendPersonaName(id);
        }

        public bool IsMember(CSteamID id) => Members.Contains(id);

        public void Host(int maxPlayers)
        {
            if (InLobby || Busy) return;
            Busy = true;
            StatusChanged?.Invoke("Creating lobby...");
            _created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, maxPlayers));
        }

        public void Join(CSteamID lobby)
        {
            if (Busy || lobby == LobbyId) return;
            if (InLobby) Leave();
            Busy = true;
            StatusChanged?.Invoke("Joining lobby...");
            SteamMatchmaking.JoinLobby(lobby);
        }

        public void Leave()
        {
            if (!InLobby) return;
            SteamMatchmaking.LeaveLobby(LobbyId);
            LobbyId = CSteamID.Nil;
            Members.Clear();
            SteamFriends.SetRichPresence("connect", "");
            StatusChanged?.Invoke("Not in a lobby");
            Left?.Invoke();
            MembersChanged?.Invoke();
        }

        public void OpenInviteDialog()
        {
            if (InLobby) SteamFriends.ActivateGameOverlayInviteDialog(LobbyId);
        }

        /// <summary>Handles the game being launched from a Steam invite while it was closed.</summary>
        public void CheckCommandLine()
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "+connect_lobby") TryJoinFromConnectString("+connect_lobby " + args[i + 1]);
            }
        }

        private void TryJoinFromConnectString(string connect)
        {
            if (string.IsNullOrEmpty(connect)) return;
            var parts = connect.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (parts[i] == "+connect_lobby" && ulong.TryParse(parts[i + 1], out var raw))
                {
                    Join(new CSteamID(raw));
                    return;
                }
            }
        }

        private void OnCreated(LobbyCreated_t result, bool ioFailure)
        {
            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                Busy = false;
                StatusChanged?.Invoke($"Could not create lobby ({(ioFailure ? "IO failure" : result.m_eResult.ToString())})");
                return;
            }
            var id = new CSteamID(result.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(id, KeyProtocol, Protocol.Version.ToString());
            SteamMatchmaking.SetLobbyData(id, KeyModVersion, Plugin.Version);
            SteamMatchmaking.SetLobbyData(id, "name", SteamFriends.GetPersonaName() + "'s workshop");
            // LobbyEnter_t follows (or already arrived) and finishes the setup.
        }

        private void OnEntered(LobbyEnter_t e)
        {
            Busy = false;
            var id = new CSteamID(e.m_ulSteamIDLobby);

            if (e.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                StatusChanged?.Invoke($"Could not join lobby ({(EChatRoomEnterResponse)e.m_EChatRoomEnterResponse})");
                return;
            }

            bool weOwnIt = SteamMatchmaking.GetLobbyOwner(id) == SteamUser.GetSteamID();
            if (!weOwnIt)
            {
                var proto = SteamMatchmaking.GetLobbyData(id, KeyProtocol);
                if (proto != Protocol.Version.ToString())
                {
                    var theirs = SteamMatchmaking.GetLobbyData(id, KeyModVersion);
                    SteamMatchmaking.LeaveLobby(id);
                    StatusChanged?.Invoke(string.IsNullOrEmpty(theirs)
                        ? "That lobby is not a TMS Multiplayer lobby."
                        : $"Version mismatch: host has TMS Multiplayer {theirs}, you have {Plugin.Version}.");
                    return;
                }
            }

            LobbyId = id;
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + id.m_SteamID);
            StatusChanged?.Invoke(weOwnIt ? "Hosting. Invite friends to join." : "Joined " + NameOf(Owner) + "'s game");
            RefreshMembers();
        }

        private void OnChatUpdate(LobbyChatUpdate_t u)
        {
            if (u.m_ulSteamIDLobby != LobbyId.m_SteamID) return;
            var who = new CSteamID(u.m_ulSteamIDUserChanged);
            if (who == SteamUser.GetSteamID()) return;

            var change = (EChatMemberStateChange)u.m_rgfChatMemberStateChange;
            bool entered = (change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0;
            SystemMessage?.Invoke(NameOf(who) + (entered ? " joined" : " left"));
            if (!entered && IsHost) StatusChanged?.Invoke("Hosting. Invite friends to join.");
            RefreshMembers();
        }

        private void RefreshMembers()
        {
            Members.Clear();
            if (InLobby)
            {
                var me = SteamUser.GetSteamID();
                int n = SteamMatchmaking.GetNumLobbyMembers(LobbyId);
                for (int i = 0; i < n; i++)
                {
                    var m = SteamMatchmaking.GetLobbyMemberByIndex(LobbyId, i);
                    if (m != me) Members.Add(m);
                }
            }
            MembersChanged?.Invoke();
        }

        public void Dispose()
        {
            Leave();
            _created?.Dispose();
            _entered?.Dispose();
            _chatUpdate?.Dispose();
            _joinRequested?.Dispose();
            _richPresenceJoin?.Dispose();
        }
    }
}
