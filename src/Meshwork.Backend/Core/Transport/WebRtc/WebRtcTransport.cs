using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwork.Backend.Core.Transport.WebRtc
{
    public sealed class WebRtcEndPoint : EndPoint
    {
        public string PeerId { get; }

        public WebRtcEndPoint(string peerId)
        {
            PeerId = string.IsNullOrWhiteSpace(peerId) ? "unknown" : peerId;
        }

        public override AddressFamily AddressFamily => AddressFamily.Unspecified;

        public override string ToString() => $"webrtc://{PeerId}";
    }

    public class WebRtcTransport : TransportBase
    {
        private const int MaxDataChannelChunkSize = 16 * 1024;

        private readonly IWebRtcPeerConnection peer;
        private readonly WebRtcEndPoint remoteEndPoint;
        private readonly Queue<byte> receiveQueue = new Queue<byte>();
        private readonly object queueLock = new object();
        private readonly ManualResetEventSlim dataAvailableEvent = new ManualResetEventSlim(false);
        private readonly object disconnectLock = new object();
        private TransportCallback connectCallback;

        public WebRtcTransport(IWebRtcPeerConnection peer, bool incoming, ulong connectionType, string remotePeerLabel = null)
        {
            this.peer = peer ?? throw new ArgumentNullException(nameof(peer));
            this.incoming = incoming;
            this.connectionType = connectionType;
            remoteEndPoint = new WebRtcEndPoint(remotePeerLabel ?? peer.PeerLabel);
            transportState = peer.IsOpen ? TransportState.Connected : TransportState.Connecting;

            peer.DataReceived += OnPeerDataReceived;
            peer.DataChannelOpened += OnPeerDataChannelOpened;
            peer.ConnectionClosed += OnPeerConnectionClosed;

            if (peer.IsOpen && incoming) {
                RaiseConnected();
            }
        }

        public override EndPoint RemoteEndPoint => remoteEndPoint;

        public override void Connect(TransportCallback callback)
        {
            connectCallback = callback;
            if (peer.IsOpen) {
                transportState = TransportState.Connected;
                RaiseConnected();
                DispatchConnectCallback();
            } else {
                transportState = TransportState.Connecting;
            }
        }

        private void OnPeerDataChannelOpened()
        {
            transportState = TransportState.Connected;
            RaiseConnected();
            DispatchConnectCallback();
        }

        private void DispatchConnectCallback()
        {
            var cb = Interlocked.Exchange(ref connectCallback, null);
            if (cb != null) {
                _ = Task.Run(() => cb(this));
            }
        }

        private void OnPeerDataReceived(byte[] data)
        {
            if (data == null || data.Length == 0) {
                return;
            }
            lock (queueLock) {
                foreach (var b in data) {
                    receiveQueue.Enqueue(b);
                }
                dataAvailableEvent.Set();
            }
        }

        private void OnPeerConnectionClosed(string reason)
        {
            Disconnect(string.IsNullOrEmpty(reason) ? null : new Exception(reason));
        }

        public override int Send(byte[] buffer, int offset, int size)
        {
            if (transportState == TransportState.Disconnected) {
                throw new InvalidOperationException("WebRTC transport is disconnected.");
            }
            if (size <= 0) {
                return 0;
            }

            var remaining = size;
            var pos = offset;
            while (remaining > 0) {
                var chunkLen = Math.Min(remaining, MaxDataChannelChunkSize);
                var chunk = new byte[chunkLen];
                Buffer.BlockCopy(buffer, pos, chunk, 0, chunkLen);
                peer.SendData(chunk);
                pos += chunkLen;
                remaining -= chunkLen;
            }
            return size;
        }

        public override int Receive(byte[] buffer, int offset, int size)
        {
            if (size <= 0) {
                throw new ArgumentException("Cannot receive <= 0 bytes", nameof(size));
            }

            var totalRead = 0;
            while (totalRead < size) {
                lock (queueLock) {
                    while (receiveQueue.Count > 0 && totalRead < size) {
                        buffer[offset + totalRead] = receiveQueue.Dequeue();
                        totalRead++;
                    }
                    if (receiveQueue.Count == 0) {
                        dataAvailableEvent.Reset();
                    }
                }

                if (totalRead >= size) {
                    break;
                }
                if (transportState == TransportState.Disconnected) {
                    return 0;
                }

                dataAvailableEvent.Wait(200);
            }

            return totalRead;
        }

        public override void Disconnect()
        {
            Disconnect(null);
        }

        public override void Disconnect(Exception ex)
        {
            lock (disconnectLock) {
                if (transportState == TransportState.Disconnected) {
                    return;
                }
                transportState = TransportState.Disconnected;
                dataAvailableEvent.Set();
            }

            try {
                peer.DataReceived -= OnPeerDataReceived;
                peer.DataChannelOpened -= OnPeerDataChannelOpened;
                peer.ConnectionClosed -= OnPeerConnectionClosed;
                peer.Dispose();
            } catch {
                // Ignore cleanup errors
            }

            RaiseDisconnected(ex);
        }

        public override string ToString()
        {
            return $"WEBRTC/{(Incoming ? "INCOMING" : "OUTGOING")}/{remoteEndPoint}";
        }
    }
}
