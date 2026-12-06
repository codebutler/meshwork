using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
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
        private const int MaxDiscoveredPeers = 512;
        private static readonly TimeSpan PeerExpiry = TimeSpan.FromSeconds(60);

        private sealed class DiscoveredEntry
        {
            public NearbyNode Peer { get; set; }
            public long LastBeaconTimestampMs { get; set; }
            public DateTime LastReceivedUtc { get; set; }
        }

        private readonly Core core;
        private readonly int discoveryPort;
        private readonly ConcurrentDictionary<string, DiscoveredEntry> discoveredPeers =
            new ConcurrentDictionary<string, DiscoveredEntry>(StringComparer.OrdinalIgnoreCase);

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

        public NearbyNode[] DiscoveredPeers {
            get {
                PruneExpiredPeers();
                return discoveredPeers.Values.Select(e => e.Peer).ToArray();
            }
        }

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
                if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() || OperatingSystem.IsLinux()) {
                    try {
                        // SO_REUSEPORT (0x0200 on macOS/BSD, 15 on Linux) allows multiple local instances to share UDP 7333
                        var reusePortOption = OperatingSystem.IsLinux() ? (SocketOptionName)15 : (SocketOptionName)0x0200;
                        udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, reusePortOption, 1);
                    } catch {
                        // Ignore if platform does not support SO_REUSEPORT
                    }
                }
                udpListener.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));

                // Join multicast group on all active IPv4 interfaces (with default fallback)
                var joinedAny = false;
                foreach (var localIp in GetActiveIPv4Addresses()) {
                    try {
                        udpListener.JoinMulticastGroup(MulticastGroupAddress, localIp);
                        joinedAny = true;
                    } catch {
                    }
                }
                if (!joinedAny) {
                    try {
                        udpListener.JoinMulticastGroup(MulticastGroupAddress);
                    } catch {
                        // Multicast join may fail on isolated loopback-only interfaces; broadcast still works
                    }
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

            var listenPort = core.TcpListener?.LocalPort ?? core.Settings.TcpListenPort;
            if (listenPort <= 0 || listenPort > 65535) {
                return;
            }

            using var sender = new UdpClient { EnableBroadcast = true };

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
            if (data == null || data.Length == 0 || data.Length > 16 * 1024 || sourceAddress == null) {
                return null;
            }
            var beacon = Json.Deserialize<LanBeacon>(Encoding.UTF8.GetString(data));
            if (beacon == null ||
                !CryptoIdentity.IsValidNodeId(beacon.NodeId) ||
                string.IsNullOrEmpty(beacon.NetworkId) ||
                string.IsNullOrEmpty(beacon.SignatureBase64) ||
                beacon.TcpPort <= 0 || beacon.TcpPort > 65535) {
                return null;
            }
            if (string.Equals(beacon.NodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return null;
            }
            if (Math.Abs(Common.Utils.GetUnixTimestampMs() - beacon.TimestampMs) > 120_000) {
                return null;
            }

            byte[] sig;
            try {
                sig = Convert.FromBase64String(beacon.SignatureBase64);
            } catch (FormatException) {
                return null;
            }
            if (!CryptoIdentity.Verify(beacon.NodeId, beacon.GetCanonicalBytes(), sig)) {
                return null;
            }

            var matchingNetwork = core.GetNetwork(beacon.NetworkId);
            if (matchingNetwork == null) {
                return null;
            }

            PruneExpiredPeers();

            var key = $"{beacon.NetworkId}:{beacon.NodeId.ToUpperInvariant()}";
            var isNewOrChanged = true;

            if (discoveredPeers.TryGetValue(key, out var existing)) {
                // Enforce strictly monotonic timestamp to prevent beacon replay / IP spoofing
                if (beacon.TimestampMs <= existing.LastBeaconTimestampMs) {
                    return null;
                }
                isNewOrChanged = !Equals(existing.Peer.Address, sourceAddress) ||
                                 existing.Peer.Port != beacon.TcpPort ||
                                 !string.Equals(existing.Peer.NickName, beacon.NickName, StringComparison.Ordinal);
            } else if (discoveredPeers.Count >= MaxDiscoveredPeers) {
                return null;
            }

            var peer = new NearbyNode(beacon.NetworkId, beacon.NodeId.ToUpperInvariant(), beacon.NickName ?? beacon.NodeId[..12], sourceAddress, beacon.TcpPort);
            discoveredPeers[key] = new DiscoveredEntry {
                Peer = peer,
                LastBeaconTimestampMs = beacon.TimestampMs,
                LastReceivedUtc = DateTime.UtcNow
            };

            if (isNewOrChanged) {
                NearbyNodeDiscovered?.Invoke(peer);
            }
            return peer;
        }

        private void PruneExpiredPeers()
        {
            var cutoff = DateTime.UtcNow - PeerExpiry;
            foreach (var kvp in discoveredPeers) {
                if (kvp.Value.LastReceivedUtc < cutoff) {
                    discoveredPeers.TryRemove(kvp.Key, out _);
                }
            }
        }

        private static IEnumerable<IPAddress> GetActiveIPv4Addresses()
        {
            var list = new List<IPAddress>();
            try {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()) {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) {
                        continue;
                    }
                    try {
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses) {
                            if (ua.Address.AddressFamily == AddressFamily.InterNetwork) {
                                list.Add(ua.Address);
                            }
                        }
                    } catch {
                    }
                }
            } catch {
            }
            return list;
        }

        private async Task AnnounceLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested) {
                try {
                    await AnnounceNowAsync(ct).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    break;
                } catch {
                    // Ignore transient network errors; always delay below to avoid CPU spin
                }

                try {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    break;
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
                Encoding.UTF8.GetBytes(Json.Serialize(new object[] {
                    NetworkId ?? string.Empty,
                    NodeId ?? string.Empty,
                    NickName ?? string.Empty,
                    TcpPort,
                    TimestampMs
                }));
        }
    }
}
