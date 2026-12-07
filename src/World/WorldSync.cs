using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Com.DeGenerals.TankMechanicSimulator;
using Steamworks;
using TMSMultiplayer.Net;
using TMSMultiplayer.Presence;
using UnityEngine;

namespace TMSMultiplayer.World
{
    /// <summary>
    /// World handoff. The lobby owner is the authority: a client asks for the world, the host flushes
    /// and packs its save and streams it; the client installs it into a separate "Multiplayer" profile
    /// and enters the hangar from the main menu. The client's own profiles are never written.
    /// </summary>
    internal sealed class WorldSync : MonoBehaviour
    {
        public static WorldSync Instance { get; private set; }

        private const int ChunkSize = 32 * 1024;
        private const int Window = 8;               // chunks in flight: 256 KB, half of Steam's default send buffer
        private const float RequestRetry = 15f;
        private const float StallTimeout = 30f;
        private const float MenuSettle = 2f;

        private Session S => Session.Instance;

        // ---- host state --------------------------------------------------------------------------

        private sealed class Outgoing
        {
            public CSteamID Peer;
            public string Name;
            public int Id;
            public byte[] Data;
            public int Count;
            public int Next;
            public int Acked;
            public float LastProgress;
        }

        private readonly List<Outgoing> _outgoing = new List<Outgoing>();
        private readonly List<CSteamID> _waitingForCapture = new List<CSteamID>();
        private bool _capturing;
        private int _nextTransferId = UnityEngine.Random.Range(1, int.MaxValue / 2);

        // ---- client state ------------------------------------------------------------------------

        private enum Phase { Idle, Waiting, Requested, Receiving, Loading }

        private Phase _phase;
        private float _requestedAt;
        private float _menuReadySince = -1f;
        private int _rxId;
        private byte[] _rxData;
        private int _rxCount, _rxReceived, _rxOffset;
        private float _rxLast;
        private ulong _autoHandledLobby;
        private bool _restorePending;
        private bool _restoreAfterLeavingMenu; // set right before entering the garage, so the restore can't fire first

        /// <summary>True while this client is playing in a copy of the host's world.</summary>
        public static bool InHostWorld { get; private set; }

        public string ClientStatus { get; private set; }
        public bool ClientBusy => _phase != Phase.Idle;

        private void Awake()
        {
            Instance = this;
            _restorePending = Plugin.OriginalProfileId.Value >= 0;
            if (!GameWorld.IsCompatible) Plugin.Log.LogError("Save system changed in this game version; world sync disabled.");
        }

        public void OnLeftLobby()
        {
            _outgoing.Clear();
            _waitingForCapture.Clear();
            ResetClient(null);
            _autoHandledLobby = 0;
            if (InHostWorld)
            {
                InHostWorld = false;
                _restorePending = true;
                Session.Instance.AddSystemLine("You are still in a copy of the host's world. Your own profile comes back when you return to the main menu.");
            }
        }

        // ---- public actions ------------------------------------------------------------------------

        /// <summary>Client: fetch the host's world (going to the main menu first if needed).</summary>
        public void RequestHostWorld()
        {
            if (!GameWorld.IsCompatible || S == null || !S.Lobby.InLobby || S.Lobby.IsHost) return;
            if (_phase != Phase.Idle && _phase != Phase.Waiting) return;

            if (!GameWorld.InMenu)
            {
                if (!GameWorld.GoToMenu())
                {
                    ClientStatus = "Can't leave this level right now. Try again in a moment.";
                    return;
                }
                S.AddSystemLine("Going to the main menu to load the host's world...");
            }
            _phase = Phase.Waiting;
            _menuReadySince = -1f;
            ClientStatus = "Waiting for the main menu...";
        }

        public string HostStatus
        {
            get
            {
                if (_capturing) return "Saving world for " + _waitingForCapture.Count + " player(s)...";
                if (_outgoing.Count == 0) return null;
                var o = _outgoing[0];
                return $"Sending world to {o.Name}: {o.Acked * 100 / Math.Max(1, o.Count)}%";
            }
        }

        // ---- per frame -----------------------------------------------------------------------------

        private void Update()
        {
            if (S == null || !S.Ready) return;
            float now = Time.unscaledTime;

            if (S.Lobby.InLobby && S.Lobby.IsHost) PumpHost(now);
            PumpClient(now);
            PumpRestore(now);
        }

        private bool MenuSettled(float now)
        {
            if (!GameWorld.MenuReady) { _menuReadySince = -1f; return false; }
            if (_menuReadySince < 0f) _menuReadySince = now;
            return now - _menuReadySince >= MenuSettle;
        }

        // ---- host ------------------------------------------------------------------------------------

        private void PumpHost(float now)
        {
            for (int i = _outgoing.Count - 1; i >= 0; i--)
            {
                var o = _outgoing[i];
                if (!S.Remotes.ContainsKey(o.Peer.m_SteamID) || now - o.LastProgress > StallTimeout)
                {
                    Plugin.Log.LogWarning($"World transfer to {o.Name} dropped.");
                    _outgoing.RemoveAt(i);
                    continue;
                }

                while (o.Next < o.Count && o.Next - o.Acked < Window)
                {
                    int offset = o.Next * ChunkSize;
                    int len = Math.Min(ChunkSize, o.Data.Length - offset);
                    int index = o.Next;
                    var msg = Protocol.Build(MsgType.WorldChunk, w =>
                    {
                        w.Write(o.Id);
                        w.Write(index);
                        w.Write(len);
                        w.Write(o.Data, offset, len);
                    });
                    if (!S.SendTo(o.Peer, msg, true)) break; // buffer full: retry next frame
                    o.Next++;
                }
            }
        }

        private void HostOnRequest(RemotePlayer from)
        {
            if (!S.Lobby.IsHost) { Deny(from.Id, "they are not the host"); return; }
            if (!GameWorld.IsCompatible) { Deny(from.Id, "the host's game version is not supported"); return; }
            if (!GameWorld.InGarage) { Deny(from.Id, "the host is not in the garage yet"); return; }

            _outgoing.RemoveAll(o => o.Peer == from.Id);
            if (!_waitingForCapture.Contains(from.Id)) _waitingForCapture.Add(from.Id);
            if (!_capturing) StartCoroutine(Capture());
        }

        private IEnumerator Capture()
        {
            _capturing = true;
            byte[] packed = null;
            string error = null;
            yield return GameWorld.CaptureHostWorld((data, err) => { packed = data; error = err; });
            _capturing = false;

            var peers = new List<CSteamID>(_waitingForCapture);
            _waitingForCapture.Clear();
            foreach (var peer in peers)
            {
                if (!S.Remotes.TryGetValue(peer.m_SteamID, out var remote)) continue;
                if (packed == null) { Deny(peer, error); continue; }

                var o = new Outgoing
                {
                    Peer = peer,
                    Name = remote.Name,
                    Id = _nextTransferId++,
                    Data = packed,
                    Count = (packed.Length + ChunkSize - 1) / ChunkSize,
                    LastProgress = Time.unscaledTime,
                };
                _outgoing.Add(o);
                S.SendTo(peer, Protocol.Build(MsgType.WorldBegin, w =>
                {
                    w.Write(o.Id);
                    w.Write(packed.Length);
                    w.Write(o.Count);
                }), true);
                S.AddSystemLine($"Sending your world to {remote.Name}...");
            }
        }

        private void HostOnAck(RemotePlayer from, int id, int received)
        {
            var o = _outgoing.Find(x => x.Peer == from.Id && x.Id == id);
            if (o == null) return;
            if (received > o.Acked && received <= o.Next)
            {
                o.Acked = received;
                o.LastProgress = Time.unscaledTime;
            }
            if (o.Acked >= o.Count)
            {
                _outgoing.Remove(o);
                S.AddSystemLine($"{o.Name} received your world.");
            }
        }

        private void Deny(CSteamID to, string reason)
        {
            S.SendTo(to, Protocol.Build(MsgType.WorldDeny, w => w.Write(reason ?? "unknown error")), true);
        }

        // ---- client ----------------------------------------------------------------------------------

        private void PumpClient(float now)
        {
            bool isClient = S.Lobby.InLobby && !S.Lobby.IsHost;
            if (!isClient)
            {
                if (_phase != Phase.Idle && _phase != Phase.Loading) ResetClient(null);
                return;
            }

            // Once per lobby: fetch automatically when the host has said hello.
            ulong lobby = S.Lobby.LobbyId.m_SteamID;
            if (_autoHandledLobby != lobby && HostRemote()?.ModVersion != null)
            {
                _autoHandledLobby = lobby;
                if (Plugin.AutoLoadHostWorld.Value && GameWorld.IsCompatible)
                {
                    if (GameWorld.InMenu) RequestHostWorld();
                    else S.AddSystemLine($"Press {Plugin.MenuKey.Value} and \"Load host's world\" to play in the host's garage.");
                }
            }

            switch (_phase)
            {
                case Phase.Waiting:
                    if (MenuSettled(now)) SendRequest(now);
                    break;
                case Phase.Requested:
                    if (now - _requestedAt > RequestRetry)
                    {
                        if (GameWorld.MenuReady) SendRequest(now);
                        else { _phase = Phase.Waiting; _menuReadySince = -1f; }
                    }
                    break;
                case Phase.Receiving:
                    if (now - _rxLast > StallTimeout)
                    {
                        Plugin.Log.LogWarning("World download stalled; asking again.");
                        _rxData = null;
                        _phase = Phase.Waiting;
                        _menuReadySince = -1f;
                    }
                    break;
            }
        }

        private RemotePlayer HostRemote()
        {
            S.Remotes.TryGetValue(S.Lobby.Owner.m_SteamID, out var host);
            return host;
        }

        private void SendRequest(float now)
        {
            var host = HostRemote();
            if (host == null) return;
            S.SendTo(host.Id, Protocol.Build(MsgType.WorldRequest, null), true);
            _phase = Phase.Requested;
            _requestedAt = now;
            ClientStatus = "Asking the host for their world...";
        }

        private bool FromHost(RemotePlayer from) => S.Lobby.InLobby && !S.Lobby.IsHost && from.Id == S.Lobby.Owner;

        private void ClientOnDeny(RemotePlayer from, string reason)
        {
            if (!FromHost(from) || _phase != Phase.Requested) return;
            ClientStatus = $"Waiting: {reason}. Retrying...";
            _requestedAt = Time.unscaledTime - RequestRetry + 5f; // retry in 5 s
        }

        private void ClientOnBegin(RemotePlayer from, int id, int total, int count)
        {
            if (!FromHost(from) || (_phase != Phase.Requested && _phase != Phase.Receiving)) return;
            if (total <= 0 || total > WorldPackage.MaxPackedBytes || count != (total + ChunkSize - 1) / ChunkSize)
            {
                ResetClient("The host sent an invalid world.");
                return;
            }
            _rxId = id;
            _rxData = new byte[total];
            _rxCount = count;
            _rxReceived = 0;
            _rxOffset = 0;
            _rxLast = Time.unscaledTime;
            _phase = Phase.Receiving;
            ClientStatus = "Downloading the host's world: 0%";
        }

        private void ClientOnChunk(RemotePlayer from, BinaryReader r)
        {
            if (!FromHost(from) || _phase != Phase.Receiving) return;
            int id = r.ReadInt32();
            int index = r.ReadInt32();
            int len = r.ReadInt32();
            if (id != _rxId || index != _rxReceived) return; // stale transfer or duplicate
            if (len <= 0 || len > ChunkSize || _rxOffset + len > _rxData.Length) { ResetClient("The host sent a broken world."); return; }

            var bytes = r.ReadBytes(len);
            if (bytes.Length != len) return;
            Buffer.BlockCopy(bytes, 0, _rxData, _rxOffset, len);
            _rxOffset += len;
            _rxReceived++;
            _rxLast = Time.unscaledTime;
            int received = _rxReceived;
            S.SendTo(from.Id, Protocol.Build(MsgType.WorldAck, w => { w.Write(id); w.Write(received); }), true);
            ClientStatus = $"Downloading the host's world: {_rxReceived * 100 / _rxCount}%";

            if (_rxReceived == _rxCount)
            {
                if (_rxOffset != _rxData.Length) { ResetClient("The host's world arrived incomplete."); return; }
                var data = _rxData;
                _rxData = null;
                StartCoroutine(InstallAndLoad(data));
            }
        }

        // ---- solo test: run the whole pipeline on your own world, minus the network ------------------

        public bool CanSelfTest => GameWorld.IsCompatible && GameWorld.InGarage && _phase == Phase.Idle && !_capturing
                                   && (S == null || !S.Lobby.InLobby);

        public void SelfTest()
        {
            if (CanSelfTest) StartCoroutine(SelfTestRoutine());
        }

        private IEnumerator SelfTestRoutine()
        {
            _phase = Phase.Loading;
            ClientStatus = "World test: saving your world...";
            byte[] packed = null;
            string error = null;
            yield return GameWorld.CaptureHostWorld((d, e) => { packed = d; error = e; });
            if (packed == null) { ResetClient("World test failed: " + error); yield break; }
            S.AddSystemLine($"World test: packed {packed.Length / 1024} KB. Going to the main menu...");

            if (!GameWorld.GoToMenu()) { ResetClient("World test: can't leave this level right now."); yield break; }
            float deadline = Time.unscaledTime + 90f;
            _menuReadySince = -1f;
            while (!MenuSettled(Time.unscaledTime))
            {
                if (Time.unscaledTime > deadline) { ResetClient("World test: the main menu never finished loading."); yield break; }
                yield return null;
            }

            yield return InstallAndLoad(packed);
            if (InHostWorld)
            {
                // Not really someone else's world: give the player's profile back on the next menu visit.
                InHostWorld = false;
                _restorePending = true;
                _restoreAfterLeavingMenu = true;
                ClientStatus = "World test: you are in the copy. Go back to the main menu to get your profile back.";
            }
        }

        private IEnumerator InstallAndLoad(byte[] data)
        {
            _phase = Phase.Loading;
            ClientStatus = "Loading the host's world...";

            PlayerProfile profile;
            try
            {
                var pkg = WorldPackage.Unpack(data);
                string mine = GameWorld.GameVersion;
                if (pkg.GameVersion.Length > 0 && mine.Length > 0 && pkg.GameVersion != mine)
                    S.AddSystemLine($"Warning: the host runs game version {pkg.GameVersion}, you run {mine}.");

                if (!GameWorld.MenuReady) throw new InvalidOperationException("left the main menu during the download");

                var sm = SaveManager.Instance;
                if (!GameWorld.IsSessionProfile(sm.SelectedProfile))
                {
                    Plugin.OriginalProfileId.Value = sm.SelectedProfile.ID;
                }
                profile = GameWorld.Install(pkg);
                Plugin.Log.LogInfo($"Installed host world ({pkg.HostProfileId}_{pkg.HostProfileName}, {pkg.Entries.Count} entries) as profile {profile.ID}_{profile.Name}.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError(e);
                ResetClient("Loading the host's world failed: " + e.Message);
                yield break;
            }

            yield return GameWorld.SelectProfile(profile);

            if (!GameWorld.InMenu) { ResetClient("Left the main menu before the host's world finished loading."); yield break; }
            InHostWorld = true;
            _restorePending = false;
            _phase = Phase.Idle;
            ClientStatus = "Playing in the host's world.";
            S.AddSystemLine("Host's world loaded. Entering the garage...");
            GameWorld.EnterGarage();
        }

        private void ResetClient(string message)
        {
            _phase = Phase.Idle;
            _rxData = null;
            _menuReadySince = -1f;
            ClientStatus = message;
            if (message != null) S?.AddSystemLine(message);
        }

        // ---- give the player their own profile back ---------------------------------------------------

        private void PumpRestore(float now)
        {
            if (!_restorePending || InHostWorld || _phase != Phase.Idle) return;
            if (_restoreAfterLeavingMenu)
            {
                if (!GameWorld.InMenu) _restoreAfterLeavingMenu = false;
                return;
            }
            if (!MenuSettled(now)) return;

            _restorePending = false;
            var sm = SaveManager.Instance;
            int originalId = Plugin.OriginalProfileId.Value;
            Plugin.OriginalProfileId.Value = -1;
            if (!GameWorld.IsSessionProfile(sm.SelectedProfile)) return; // player already picked something else

            var original = sm.RegisteredProfiles.Find(p => p.ID == originalId);
            if (original == null) return;
            Plugin.Log.LogInfo($"Restoring profile {original.ID}_{original.Name}.");
            StartCoroutine(GameWorld.SelectProfile(original));
        }

        // ---- messages -------------------------------------------------------------------------------

        public void OnMessage(RemotePlayer from, MsgType type, BinaryReader r)
        {
            switch (type)
            {
                case MsgType.WorldRequest: HostOnRequest(from); break;
                case MsgType.WorldAck: { int id = r.ReadInt32(); int n = r.ReadInt32(); HostOnAck(from, id, n); break; }
                case MsgType.WorldDeny: ClientOnDeny(from, r.ReadString()); break;
                case MsgType.WorldBegin: { int id = r.ReadInt32(); int total = r.ReadInt32(); int count = r.ReadInt32(); ClientOnBegin(from, id, total, count); break; }
                case MsgType.WorldChunk: ClientOnChunk(from, r); break;
            }
        }
    }
}
