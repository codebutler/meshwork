using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Meshwork.Backend.Core.Transport.WebRtc;

namespace Meshwork.Client.Avalonia.Browser;

[SupportedOSPlatform("browser")]
public sealed partial class BrowserWebRtcAdapter : IWebRtcAdapter
{
    private static readonly ConcurrentDictionary<string, BrowserWebRtcPeerConnection> Peers = new();

    public IWebRtcPeerConnection CreatePeerConnection(bool isOfferer, string peerLabel, IReadOnlyList<string> iceServers)
    {
        var peerId = Guid.NewGuid().ToString("N");
        var peer = new BrowserWebRtcPeerConnection(peerId, peerLabel, isOfferer, iceServers);
        Peers[peerId] = peer;
        return peer;
    }

    internal static void RemovePeer(string peerId) => Peers.TryRemove(peerId, out _);

    [JSExport]
    internal static void OnDataChannelOpened(string peerId)
    {
        if (Peers.TryGetValue(peerId, out var peer))
        {
            peer.NotifyOpen();
        }
    }

    [JSExport]
    internal static void OnDataChannelClosed(string peerId, string reason)
    {
        if (Peers.TryGetValue(peerId, out var peer))
        {
            peer.NotifyClosed(reason);
        }
    }

    [JSExport]
    internal static void OnDataReceived(string peerId, byte[] data)
    {
        if (Peers.TryGetValue(peerId, out var peer))
        {
            peer.NotifyData(data);
        }
    }

    [JSExport]
    internal static void OnLocalIceCandidate(string peerId, string candidate, string sdpMid, int sdpMLineIndex)
    {
        if (Peers.TryGetValue(peerId, out var peer))
        {
            ushort? idx = sdpMLineIndex >= 0 ? (ushort)sdpMLineIndex : null;
            peer.NotifyIceCandidate(candidate, sdpMid, idx);
        }
    }

    [JSImport("meshworkWebRtc.createPeer", "main.js")]
    internal static partial void JsCreatePeer(string peerId, bool isOfferer, string iceServersJson);

    [JSImport("meshworkWebRtc.createOffer", "main.js")]
    internal static partial Task<string> JsCreateOfferAsync(string peerId);

    [JSImport("meshworkWebRtc.createAnswer", "main.js")]
    internal static partial Task<string> JsCreateAnswerAsync(string peerId, string remoteOfferSdp);

    [JSImport("meshworkWebRtc.setRemoteAnswer", "main.js")]
    internal static partial Task JsSetRemoteAnswerAsync(string peerId, string remoteAnswerSdp);

    [JSImport("meshworkWebRtc.addIceCandidate", "main.js")]
    internal static partial Task JsAddIceCandidateAsync(string peerId, string candidate, string sdpMid, int sdpMLineIndex);

    [JSImport("meshworkWebRtc.sendData", "main.js")]
    internal static partial void JsSendData(string peerId, byte[] data);

    [JSImport("meshworkWebRtc.closePeer", "main.js")]
    internal static partial void JsClosePeer(string peerId);
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserWebRtcPeerConnection : IWebRtcPeerConnection
{
    private readonly string peerId;
    private bool disposed;

    public event Action<byte[]>? DataReceived;
    public event Action? DataChannelOpened;
    public event Action<string>? ConnectionClosed;
    public event Action<string, string, ushort?>? LocalIceCandidateGenerated;

    public bool IsOpen { get; private set; }
    public string PeerLabel { get; }

    public BrowserWebRtcPeerConnection(string peerId, string peerLabel, bool isOfferer, IReadOnlyList<string> iceServers)
    {
        this.peerId = peerId;
        PeerLabel = peerLabel;

        var iceJson = JsonSerializer.Serialize(iceServers ?? Array.Empty<string>());
        BrowserWebRtcAdapter.JsCreatePeer(peerId, isOfferer, iceJson);
    }

    public Task<string> CreateOfferAsync(CancellationToken ct = default)
        => BrowserWebRtcAdapter.JsCreateOfferAsync(peerId);

    public Task<string> CreateAnswerAsync(string remoteOfferSdp, CancellationToken ct = default)
        => BrowserWebRtcAdapter.JsCreateAnswerAsync(peerId, remoteOfferSdp);

    public Task SetRemoteAnswerAsync(string remoteAnswerSdp, CancellationToken ct = default)
        => BrowserWebRtcAdapter.JsSetRemoteAnswerAsync(peerId, remoteAnswerSdp);

    public Task AddIceCandidateAsync(string candidate, string sdpMid, ushort? sdpMLineIndex, CancellationToken ct = default)
        => BrowserWebRtcAdapter.JsAddIceCandidateAsync(peerId, candidate, sdpMid ?? string.Empty, sdpMLineIndex.HasValue ? sdpMLineIndex.Value : -1);

    public void SendData(byte[] data)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        BrowserWebRtcAdapter.JsSendData(peerId, data);
    }

    internal void NotifyOpen()
    {
        IsOpen = true;
        DataChannelOpened?.Invoke();
    }

    internal void NotifyClosed(string reason)
    {
        IsOpen = false;
        ConnectionClosed?.Invoke(reason ?? "closed");
    }

    internal void NotifyData(byte[] data) => DataReceived?.Invoke(data);

    internal void NotifyIceCandidate(string candidate, string sdpMid, ushort? sdpMLineIndex)
        => LocalIceCandidateGenerated?.Invoke(candidate, sdpMid, sdpMLineIndex);

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        IsOpen = false;
        BrowserWebRtcAdapter.RemovePeer(peerId);
        BrowserWebRtcAdapter.JsClosePeer(peerId);
    }
}
