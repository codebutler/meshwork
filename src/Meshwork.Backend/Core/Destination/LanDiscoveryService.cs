using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Meshwork.Common.Serialization;

namespace Meshwork.Backend.Core.Destination
{
    /// <summary>
    /// Signed UDP multicast / broadcast local LAN discovery service (Zero-config mDNS-style peer discovery).
    /// </summary>
    public sealed class LanDiscoveryService : IDisposable
    {
        public static readonly IPAddress MulticastGroupAddress = IPAddress.Parse("239.255.73.32");
        public const int DefaultDiscoveryPort = 7333;

        private readonly Core core;
        private readonly int discoveryPort;
        private readonly ConcurrentDictionary<string, NearbyNode> discoveredPeers = new ConcurrentDictionary<string, NearbyNode>(StringComparer.OrdinalIgnoreCase);

        private UdpClient udpListener;
        private CancellationTokenSource cts;
        private Task listenTask;
        private Task announceTask;

        public event Action<NearbyNode> NearbyNodeDiscovered;

        public LanDiscoveryService(Core core, int discoveryPort = DefaultDiscoveryPort)
        {
            this.core = core ?? throw new ArgumentNullException(nameof(core));
            this.discoveryPort = discoveryPort;
        }

        public NearbyNode[] DiscoveredPeers => [.. discoveredPeers.Values];

        public bool IsRunning { get; private set; }

        public void Start()
        {
            if (IsRunning) {
                return;
            }
            if (OperatingSystem.IsBrowser()) {
                return;
            }

            try {
                cts = new CancellationTokenSource();
                udpListener = new UdpClient();
                udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udpListener.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
                try {
                    udpListener.JoinMulticastGroup(MulticastGroupAddress);
                } catch {
                    // Multicast join may fail on isolated loopback-only interfaces; broadcast still works
                }

                IsRunning = true;
                listenTask = Task.Run(() => ListenLoopAsync(cts.Token));
                announceTask = Task.Run(() => AnnounceLoopAsync(cts.Token));
            } catch (Exception ex) {
                LoggingService.LogWarning("LAN discovery failed to start on port {0}: {1}", discoveryPort, ex.Message);
                Stop();
            }
        }

        public void Stop()
        {
            IsRunning = false;
            try { cts?.Cancel(); } catch { }
            try { udpListener?.Close(); } catch { }
            try { udpListener?.Dispose(); } catch { }
            udpListener = null;
            try { cts?.Dispose(); } catch { }
            cts = null;
        }

        public async Task AnnounceNowAsync(CancellationToken ct = default)
        {
            if (OperatingSystem.IsBrowser()) {
                return;
            }

            using var sender = new UdpClient { EnableBroadcast = true };
            var listenPort = core.TcpListener?.LocalPort ?? core.Settings.TcpListenPort;

            foreach (var network in core.Networks) {
                var beacon = CreateSignedBeacon(network, listenPort);
                var bytes = Encoding.UTF8.GetBytes(Json.Serialize(beacon));
                try {
                    await sender.SendAsync(bytes, new IPEndPoint(MulticastGroupAddress, discoveryPort), ct).ConfigureAwait(false);
                } catch {
                    // Ignore transient multicast failures
                }
                try {
                    await sender.SendAsync(bytes, new IPEndPoint(IPAddress.Broadcast, discoveryPort), ct).ConfigureAwait(false);
                } catch {
                    // Ignore transient broadcast failures
                }
            }
        }

        public LanBeacon CreateSignedBeacon(Network network, int tcpPort)
        {
            var beacon = new LanBeacon {
                NetworkId = network.NetworkID,
                NodeId = core.MyNodeID,
                NickName = network.LocalNode.NickName,
                TcpPort = tcpPort,
                TimestampMs = Common.Utils.GetUnixTimestampMs()
            };
            beacon.SignatureBase64 = Convert.ToBase64String(core.Identity.Sign(beacon.GetCanonicalBytes()));
            return beacon;
        }

        public NearbyNode ProcessBeaconBytes(byte[] data, IPAddress sourceAddress)
        {
            if (data == null || data.Length == 0) {
                return null;
            }
            var beacon = Json.Deserialize<LanBeacon>(Encoding.UTF8.GetString(data));
            if (beacon == null ||
                string.IsNullOrEmpty(beacon.NodeId) ||
                string.IsNullOrEmpty(beacon.NetworkId) ||
                string.IsNullOrEmpty(beacon.SignatureBase64)) {
                return null;
            }
            if (string.Equals(beacon.NodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return null;
            }
            if (Math.Abs(Common.Utils.GetUnixTimestampMs() - beacon.TimestampMs) > 120_000) {
                return null;
            }

            var sig = Convert.FromBase64String(beacon.SignatureBase64);
            if (!CryptoIdentity.Verify(beacon.NodeId, beacon.GetCanonicalBytes(), sig)) {
                return null;
            }

            var matchingNetwork = core.GetNetwork(beacon.NetworkId);
            if (matchingNetwork == null) {
                return null;
            }

            var peer = new NearbyNode(beacon.NetworkId, beacon.NodeId, beacon.NickName ?? beacon.NodeId[..12], sourceAddress, beacon.TcpPort);
            discoveredPeers[$"{beacon.NetworkId}:{beacon.NodeId}"] = peer;
            NearbyNodeDiscovered?.Invoke(peer);
            return peer;
        }

        private async Task AnnounceLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested) {
                try {
                    await AnnounceNowAsync(ct).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    break;
                } catch {
                    // Ignore transient network errors
                }
            }
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && udpListener != null) {
                try {
                    var result = await udpListener.ReceiveAsync(ct).ConfigureAwait(false);
                    ProcessBeaconBytes(result.Buffer, result.RemoteEndPoint.Address);
                } catch (OperationCanceledException) {
                    break;
                } catch (ObjectDisposedException) {
                    break;
                } catch {
                    // Ignore malformed packets
                }
            }
        }

        public void Dispose()
        {
            Stop();
        }

        public sealed class LanBeacon
        {
            public string NetworkId { get; set; }
            public string NodeId { get; set; }
            public string NickName { get; set; }
            public int TcpPort { get; set; }
            public long TimestampMs { get; set; }
            public string SignatureBase64 { get; set; }

            public byte[] GetCanonicalBytes() =>
                Encoding.UTF8.GetBytes($"{NetworkId}|{NodeId}|{NickName}|{TcpPort}|{TimestampMs}");
        }
    }
}
