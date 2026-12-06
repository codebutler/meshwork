using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SIPSorcery.Net;

namespace Meshwork.Backend.Core.Transport.WebRtc
{
    public sealed class SipSorceryWebRtcAdapter : IWebRtcAdapter
    {
        public IPAddress BindAddress { get; set; }

        public SipSorceryWebRtcAdapter(IPAddress bindAddress = null)
        {
            BindAddress = bindAddress;
        }

        public IWebRtcPeerConnection CreatePeerConnection(bool isOfferer, string peerLabel, IReadOnlyList<string> iceServers)
        {
            return new SipSorceryPeerConnection(isOfferer, peerLabel, iceServers, BindAddress);
        }

        private sealed class SipSorceryPeerConnection : IWebRtcPeerConnection
        {
            private readonly RTCPeerConnection pc;
            private readonly bool isOfferer;
            private readonly object candidateLock = new object();
            private readonly List<RTCIceCandidateInit> pendingRemoteCandidates = new List<RTCIceCandidateInit>();
            private bool remoteDescriptionSet;
            private RTCDataChannel dataChannel;
            private int openNotified;
            private volatile bool disposed;

            public event Action<byte[]> DataReceived;
            public event Action DataChannelOpened;
            public event Action<string> ConnectionClosed;
            public event Action<string, string, ushort?> LocalIceCandidateGenerated;

            public bool IsOpen => !disposed && dataChannel != null && dataChannel.readyState == RTCDataChannelState.open;
            public string PeerLabel { get; }

            public SipSorceryPeerConnection(bool isOfferer, string peerLabel, IReadOnlyList<string> iceServers, IPAddress bindAddress)
            {
                this.isOfferer = isOfferer;
                PeerLabel = peerLabel ?? "peer";

                var config = new RTCConfiguration();
                if (bindAddress != null) {
                    config.X_BindAddress = bindAddress;
                }

                if (iceServers != null && iceServers.Count > 0) {
                    config.iceServers = iceServers
                        .Where(u => !string.IsNullOrWhiteSpace(u))
                        .Select(u => new RTCIceServer { urls = u })
                        .ToList();
                }

                pc = new RTCPeerConnection(config);
                pc.onicecandidate += candidate => {
                    if (!disposed && candidate != null && !string.IsNullOrEmpty(candidate.candidate)) {
                        var raw = candidate.candidate.Trim();
                        if (raw.StartsWith("a=", StringComparison.OrdinalIgnoreCase)) {
                            raw = raw.Substring(2);
                        }
                        if (!raw.StartsWith("candidate:", StringComparison.OrdinalIgnoreCase)) {
                            raw = "candidate:" + raw;
                        }
                        var mid = string.IsNullOrEmpty(candidate.sdpMid) ? "0" : candidate.sdpMid;
                        LocalIceCandidateGenerated?.Invoke(raw, mid, candidate.sdpMLineIndex);
                    }
                };
                pc.oniceconnectionstatechange += state => {
                    if (!disposed) {
                        LoggingService.LogDebug("SipSorcery [{0}] iceConnectionState={1}", PeerLabel, state);
                    }
                };
                pc.onconnectionstatechange += state => {
                    if (!disposed) {
                        LoggingService.LogDebug("SipSorcery [{0}] connectionState={1}", PeerLabel, state);
                    }
                    if (!disposed && (state == RTCPeerConnectionState.failed || state == RTCPeerConnectionState.closed)) {
                        ConnectionClosed?.Invoke($"WebRTC connection {state}");
                    }
                };
                pc.ondatachannel += AttachChannel;
            }

            private void NotifyOpenedOnce()
            {
                if (!disposed && Interlocked.Exchange(ref openNotified, 1) == 0) {
                    DataChannelOpened?.Invoke();
                }
            }

            private void AttachChannel(RTCDataChannel channel)
            {
                dataChannel = channel;
                channel.onopen += NotifyOpenedOnce;
                channel.onmessage += (_, _, data) => {
                    if (!disposed && data != null && data.Length > 0) {
                        DataReceived?.Invoke(data);
                    }
                };
                channel.onclose += () => {
                    if (!disposed) ConnectionClosed?.Invoke("Data channel closed");
                };
                channel.onerror += err => {
                    if (!disposed) ConnectionClosed?.Invoke(err ?? "Data channel error");
                };

                if (channel.readyState == RTCDataChannelState.open) {
                    NotifyOpenedOnce();
                }
            }

            private void FlushPendingRemoteCandidates()
            {
                if (disposed) {
                    return;
                }
                List<RTCIceCandidateInit> queued;
                lock (candidateLock) {
                    remoteDescriptionSet = true;
                    queued = pendingRemoteCandidates.ToList();
                    pendingRemoteCandidates.Clear();
                }
                foreach (var candidate in queued) {
                    if (!disposed) {
                        pc.addIceCandidate(candidate);
                    }
                }
            }

            public async Task<string> CreateOfferAsync(CancellationToken ct = default)
            {
                if (disposed) throw new ObjectDisposedException(nameof(SipSorceryPeerConnection));
                if (isOfferer && dataChannel == null) {
                    var dc = await pc.createDataChannel("meshwork", new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);
                    AttachChannel(dc);
                }
                var offer = pc.createOffer(null);
                await pc.setLocalDescription(offer).ConfigureAwait(false);
                return offer.sdp;
            }

            public async Task<string> CreateAnswerAsync(string remoteOfferSdp, CancellationToken ct = default)
            {
                if (disposed) throw new ObjectDisposedException(nameof(SipSorceryPeerConnection));
                var setRes = pc.setRemoteDescription(new RTCSessionDescriptionInit {
                    type = RTCSdpType.offer,
                    sdp = remoteOfferSdp
                });
                if (setRes != SetDescriptionResultEnum.OK) {
                    throw new InvalidOperationException($"Failed to set remote WebRTC offer: {setRes}");
                }

                FlushPendingRemoteCandidates();

                var answer = pc.createAnswer(null);
                await pc.setLocalDescription(answer).ConfigureAwait(false);
                return answer.sdp;
            }

            public Task SetRemoteAnswerAsync(string remoteAnswerSdp, CancellationToken ct = default)
            {
                if (disposed) throw new ObjectDisposedException(nameof(SipSorceryPeerConnection));
                var setRes = pc.setRemoteDescription(new RTCSessionDescriptionInit {
                    type = RTCSdpType.answer,
                    sdp = remoteAnswerSdp
                });
                LoggingService.LogDebug("SipSorcery [{0}] setRemoteDescription(answer) => {1}", PeerLabel, setRes);
                if (setRes != SetDescriptionResultEnum.OK) {
                    throw new InvalidOperationException($"Failed to set remote WebRTC answer: {setRes}");
                }

                FlushPendingRemoteCandidates();
                return Task.CompletedTask;
            }

            public Task AddIceCandidateAsync(string candidate, string sdpMid, ushort? sdpMLineIndex, CancellationToken ct = default)
            {
                if (disposed) {
                    return Task.CompletedTask;
                }
                if (!string.IsNullOrWhiteSpace(candidate)) {
                    var init = new RTCIceCandidateInit {
                        candidate = candidate,
                        sdpMid = sdpMid ?? "0",
                        sdpMLineIndex = sdpMLineIndex ?? 0
                    };
                    lock (candidateLock) {
                        if (!remoteDescriptionSet) {
                            pendingRemoteCandidates.Add(init);
                            return Task.CompletedTask;
                        }
                    }
                    LoggingService.LogDebug("SipSorcery [{0}] addIceCandidate: {1}", PeerLabel, candidate);
                    pc.addIceCandidate(init);
                }
                return Task.CompletedTask;
            }

            public void SendData(byte[] data)
            {
                if (disposed) {
                    throw new ObjectDisposedException(nameof(SipSorceryPeerConnection));
                }
                var dc = dataChannel;
                if (dc == null || dc.readyState != RTCDataChannelState.open) {
                    throw new InvalidOperationException("WebRTC data channel is not open.");
                }
                dc.send(data);
            }

            public void Dispose()
            {
                if (disposed) {
                    return;
                }
                disposed = true;
                try {
                    pc.close();
                    pc.Dispose();
                } catch {
                    // Ignore dispose errors
                }
            }
        }
    }
}
