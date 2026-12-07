using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;

namespace TMSMultiplayer.Net
{
    /// <summary>
    /// Connectionless P2P over SteamNetworkingMessages (Steam Datagram Relay: no port forwarding,
    /// IPs stay hidden). Only users that pass <c>isAllowed</c> (current lobby members) get a session.
    /// </summary>
    internal sealed class SteamTransport : IDisposable
    {
        private const int Channel = 7; // arbitrary, keeps us off channel 0 in case the game ever uses it
        private const int SendUnreliable = Constants.k_nSteamNetworkingSend_UnreliableNoNagle | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;
        private const int SendReliable = Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;

        public event Action<CSteamID, byte[]> Received;

        private readonly Func<CSteamID, bool> _isAllowed;
        private readonly Callback<SteamNetworkingMessagesSessionRequest_t> _sessionRequest;
        private readonly HashSet<ulong> _pending = new HashSet<ulong>();
        private readonly IntPtr[] _inbox = new IntPtr[64];

        public SteamTransport(Func<CSteamID, bool> isAllowed)
        {
            _isAllowed = isAllowed;
            _sessionRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            SteamNetworkingUtils.InitRelayNetworkAccess();
        }

        private void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t req)
        {
            var id = req.m_identityRemote.GetSteamID();
            if (_isAllowed(id))
            {
                Accept(id);
            }
            else
            {
                // Can arrive a moment before our lobby member list has them; re-checked on member change.
                _pending.Add(id.m_SteamID);
                Plugin.Log.LogDebug($"Deferred session request from {id}");
            }
        }

        /// <summary>Call when the lobby member list changes.</summary>
        public void RecheckPending()
        {
            if (_pending.Count == 0) return;
            foreach (var raw in new List<ulong>(_pending))
            {
                var id = new CSteamID(raw);
                if (!_isAllowed(id)) continue;
                Accept(id);
                _pending.Remove(raw);
            }
        }

        private static void Accept(CSteamID id)
        {
            var ident = new SteamNetworkingIdentity();
            ident.SetSteamID(id);
            SteamNetworkingMessages.AcceptSessionWithUser(ref ident);
        }

        public unsafe bool Send(CSteamID to, byte[] data, bool reliable)
        {
            var ident = new SteamNetworkingIdentity();
            ident.SetSteamID(to);
            EResult result;
            fixed (byte* p = data)
            {
                result = SteamNetworkingMessages.SendMessageToUser(ref ident, (IntPtr)p, (uint)data.Length,
                    reliable ? SendReliable : SendUnreliable, Channel);
            }
            if (result != EResult.k_EResultOK && reliable)
                Plugin.Log.LogWarning($"Reliable send to {to} failed: {result}");
            return result == EResult.k_EResultOK;
        }

        public void Poll()
        {
            int count;
            do
            {
                count = SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel, _inbox, _inbox.Length);
                for (int i = 0; i < count; i++)
                {
                    var msg = SteamNetworkingMessage_t.FromIntPtr(_inbox[i]);
                    var data = new byte[msg.m_cbSize];
                    Marshal.Copy(msg.m_pData, data, 0, msg.m_cbSize);
                    var sender = msg.m_identityPeer.GetSteamID();
                    SteamNetworkingMessage_t.Release(_inbox[i]);

                    try { Received?.Invoke(sender, data); }
                    catch (Exception e) { Plugin.Log.LogWarning($"Bad message from {sender}: {e.Message}"); }
                }
            } while (count == _inbox.Length);
        }

        public void Close(CSteamID id)
        {
            _pending.Remove(id.m_SteamID);
            var ident = new SteamNetworkingIdentity();
            ident.SetSteamID(id);
            SteamNetworkingMessages.CloseSessionWithUser(ref ident);
        }

        public void Dispose()
        {
            _sessionRequest?.Dispose();
        }
    }
}
