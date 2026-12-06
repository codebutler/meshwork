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
        private const int MaxReceiveBufferBytes = 16 * 1024 * 1024;

        private readonly IWebRtcPeerConnection peer;
        private readonly WebRtcEndPoint remoteEndPoint;
        private readonly Queue<ArraySegment<byte>> receiveQueue = new Queue<ArraySegment<byte>>();
        private readonly object queueLock = new object();
        private readonly object sendLock = new object();
        private readonly object receiveReadLock = new object();
        private readonly SemaphoreSlim receiveReadAsyncLock = new SemaphoreSlim(1, 1);
        private readonly object disconnectLock = new object();
        private TaskCompletionSource<bool> dataAvailableTcs;
        private int queuedBytes;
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
            bool alreadyOpen;
            lock (disconnectLock) {
                if (transportState == TransportState.Disconnected) {
                    return;
                }
                connectCallback = callback;
                alreadyOpen = peer.IsOpen || transportState == TransportState.Connected;
                if (alreadyOpen) {
                    transportState = TransportState.Connected;
                } else {
                    transportState = TransportState.Connecting;
                }
            }

            if (alreadyOpen) {
                RaiseConnected();
                DispatchConnectCallback();
            }
        }

        private void OnPeerDataChannelOpened()
        {
            lock (disconnectLock) {
                if (transportState == TransportState.Disconnected) {
                    return;
                }
                transportState = TransportState.Connected;
            }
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

            bool overflow = false;
            TaskCompletionSource<bool> toSignal = null;
            lock (queueLock) {
                if (transportState == TransportState.Disconnected) {
                    return;
                }
                if (queuedBytes + data.Length > MaxReceiveBufferBytes) {
                    overflow = true;
                } else {
                    receiveQueue.Enqueue(new ArraySegment<byte>(data, 0, data.Length));
                    queuedBytes += data.Length;
                    Monitor.PulseAll(queueLock);
                    toSignal = dataAvailableTcs;
                    dataAvailableTcs = null;
                }
            }
            toSignal?.TrySetResult(true);

            if (overflow) {
                Disconnect(new InvalidOperationException($"WebRTC receive buffer exceeded {MaxReceiveBufferBytes} bytes."));
            }
        }

        private void OnPeerConnectionClosed(string reason)
        {
            Disconnect(string.IsNullOrEmpty(reason) ? null : new Exception(reason));
        }

        public override int Send(byte[] buffer, int offset, int size)
        {
            if (size <= 0) {
                return 0;
            }

            lock (sendLock) {
                if (transportState == TransportState.Disconnected || !peer.IsOpen) {
                    throw new InvalidOperationException("WebRTC transport is not open.");
                }

                var remaining = size;
                var pos = offset;
                var chunksSent = 0;
                while (remaining > 0) {
                    if (transportState == TransportState.Disconnected || !peer.IsOpen) {
                        throw new InvalidOperationException("WebRTC data channel closed during send.");
                    }
                    var chunkLen = Math.Min(remaining, MaxDataChannelChunkSize);
                    var chunk = new byte[chunkLen];
                    Buffer.BlockCopy(buffer, pos, chunk, 0, chunkLen);
                    peer.SendData(chunk);
                    pos += chunkLen;
                    remaining -= chunkLen;
                    chunksSent++;
                    // Gentle SCTP pacing on multi-chunk frames (>128 KB) on desktop; never block single-threaded browser WASM
                    if (!OperatingSystem.IsBrowser() && remaining > 0 && (chunksSent & 7) == 0) {
                        Thread.Sleep(1);
                    }
                }
                return size;
            }
        }

        private int DrainQueuedBytesLocked(byte[] buffer, int offset, int size, int totalRead)
        {
            while (receiveQueue.Count > 0 && totalRead < size) {
                var seg = receiveQueue.Peek();
                var toCopy = Math.Min(seg.Count, size - totalRead);
                Buffer.BlockCopy(seg.Array!, seg.Offset, buffer, offset + totalRead, toCopy);
                totalRead += toCopy;
                queuedBytes -= toCopy;

                if (toCopy == seg.Count) {
                    receiveQueue.Dequeue();
                } else {
                    var remaining = new ArraySegment<byte>(seg.Array!, seg.Offset + toCopy, seg.Count - toCopy);
                    receiveQueue.Dequeue();
                    if (receiveQueue.Count == 0) {
                        receiveQueue.Enqueue(remaining);
                    } else {
                        var rest = receiveQueue.ToArray();
                        receiveQueue.Clear();
                        receiveQueue.Enqueue(remaining);
                        foreach (var r in rest) {
                            receiveQueue.Enqueue(r);
                        }
                    }
                }
            }
            return totalRead;
        }

        public override async Task<int> ReceiveAsync(byte[] buffer, int offset, int size, CancellationToken ct = default)
        {
            if (size <= 0) {
                throw new ArgumentException("Cannot receive <= 0 bytes", nameof(size));
            }

            await receiveReadAsyncLock.WaitAsync(ct).ConfigureAwait(false);
            try {
                var totalRead = 0;
                while (totalRead < size) {
                    Task waitTask;
                    lock (queueLock) {
                        totalRead = DrainQueuedBytesLocked(buffer, offset, size, totalRead);
                        if (totalRead >= size) {
                            return totalRead;
                        }
                        if (transportState == TransportState.Disconnected) {
                            return 0;
                        }
                        dataAvailableTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        waitTask = dataAvailableTcs.Task;
                    }
                    await waitTask.WaitAsync(ct).ConfigureAwait(false);
                }
                return totalRead;
            } finally {
                receiveReadAsyncLock.Release();
            }
        }

        public override int Receive(byte[] buffer, int offset, int size)
        {
            if (size <= 0) {
                throw new ArgumentException("Cannot receive <= 0 bytes", nameof(size));
            }

            lock (receiveReadLock) {
                var totalRead = 0;
                lock (queueLock) {
                    while (totalRead < size) {
                        totalRead = DrainQueuedBytesLocked(buffer, offset, size, totalRead);
                        if (totalRead >= size) {
                            break;
                        }
                        if (transportState == TransportState.Disconnected) {
                            return 0;
                        }

                        Monitor.Wait(queueLock, 200);
                    }
                }
                return totalRead;
            }
        }

        public override void Disconnect()
        {
            Disconnect(null);
        }

        public override void Disconnect(Exception ex)
        {
            TaskCompletionSource<bool> toSignal = null;
            lock (disconnectLock) {
                if (transportState == TransportState.Disconnected) {
                    return;
                }
                transportState = TransportState.Disconnected;
                lock (queueLock) {
                    receiveQueue.Clear();
                    queuedBytes = 0;
                    Monitor.PulseAll(queueLock);
                    toSignal = dataAvailableTcs;
                    dataAvailableTcs = null;
                }
            }
            toSignal?.TrySetResult(false);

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
