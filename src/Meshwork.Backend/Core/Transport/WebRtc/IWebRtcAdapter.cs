using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwork.Backend.Core.Transport.WebRtc
{
    public interface IWebRtcPeerConnection : IDisposable
    {
        Task<string> CreateOfferAsync(CancellationToken ct = default);
        Task<string> CreateAnswerAsync(string remoteOfferSdp, CancellationToken ct = default);
        Task SetRemoteAnswerAsync(string remoteAnswerSdp, CancellationToken ct = default);
        Task AddIceCandidateAsync(string candidate, string sdpMid, ushort? sdpMLineIndex, CancellationToken ct = default);
        void SendData(byte[] data);

        event Action<byte[]> DataReceived;
        event Action DataChannelOpened;
        event Action<string> ConnectionClosed;
        event Action<string, string, ushort?> LocalIceCandidateGenerated;

        bool IsOpen { get; }
        string PeerLabel { get; }
    }

    public interface IWebRtcAdapter
    {
        IWebRtcPeerConnection CreatePeerConnection(bool isOfferer, string peerLabel, IReadOnlyList<string> iceServers);
    }
}
