using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Meshwork.Common.Serialization;

namespace Meshwork.Backend.Core.Transport.WebRtc
{
    public interface ISignalingRelay : IDisposable
    {
        string Name { get; }
        bool IsConnected { get; }
        Task ConnectAsync(CancellationToken ct = default);
        Task SubscribeTopicAsync(string blindTopicHex, CancellationToken ct = default);
        Task PublishAsync(string blindTopicHex, string encryptedPayloadBase64, CancellationToken ct = default);
        event Action<string, string> MessageReceived; // (blindTopicHex, encryptedPayloadBase64)
    }

    public sealed class SignalingEnvelope
    {
        public string Kind { get; set; } // "announce", "offer", "answer", "ice"
        public string SenderNodeId { get; set; }
        public string TargetNodeId { get; set; }
        public string NetworkId { get; set; }
        public string Sdp { get; set; }
        public string Candidate { get; set; }
        public string SdpMid { get; set; }
        public ushort? SdpMLineIndex { get; set; }
        public long TimestampMs { get; set; }
        public string SignatureBase64 { get; set; }

        public byte[] GetCanonicalSignBytes()
        {
            var canonical = $"{Kind}|{SenderNodeId}|{TargetNodeId}|{NetworkId}|{Sdp}|{Candidate}|{SdpMid}|{SdpMLineIndex}|{TimestampMs}";
            return Encoding.UTF8.GetBytes(canonical);
        }
    }

    /// <summary>
    /// In-process pub/sub signaling relay for deterministic testing and local simulations.
    /// </summary>
    public sealed class InMemorySignalingRelay : ISignalingRelay
    {
        private readonly InMemorySignalingHub hub;
        private readonly HashSet<string> subscribedTopics = new HashSet<string>();

        public event Action<string, string> MessageReceived;

        public InMemorySignalingRelay(InMemorySignalingHub hub, string name = "InMemory")
        {
            this.hub = hub ?? throw new ArgumentNullException(nameof(hub));
            Name = name;
        }

        public string Name { get; }
        public bool IsConnected { get; private set; }

        public Task ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            hub.MessageBroadcast += OnHubBroadcast;
            return Task.CompletedTask;
        }

        public Task SubscribeTopicAsync(string blindTopicHex, CancellationToken ct = default)
        {
            lock (subscribedTopics) {
                subscribedTopics.Add(blindTopicHex);
            }
            return Task.CompletedTask;
        }

        public Task PublishAsync(string blindTopicHex, string encryptedPayloadBase64, CancellationToken ct = default)
        {
            hub.Publish(this, blindTopicHex, encryptedPayloadBase64);
            return Task.CompletedTask;
        }

        private void OnHubBroadcast(ISignalingRelay source, string topic, string payload)
        {
            if (ReferenceEquals(source, this) || !IsConnected) {
                return;
            }
            bool subscribed;
            lock (subscribedTopics) {
                subscribed = subscribedTopics.Contains(topic);
            }
            if (subscribed) {
                MessageReceived?.Invoke(topic, payload);
            }
        }

        public void Dispose()
        {
            IsConnected = false;
            hub.MessageBroadcast -= OnHubBroadcast;
        }
    }

    public sealed class InMemorySignalingHub
    {
        internal event Action<ISignalingRelay, string, string> MessageBroadcast;

        internal void Publish(ISignalingRelay source, string topic, string payload)
        {
            MessageBroadcast?.Invoke(source, topic, payload);
        }
    }

    /// <summary>
    /// Nostr NIP-01 WebSocket relay for Trystero-style serverless WebRTC signaling.
    /// Relays only observe blind SHA-256 topic hashes and ChaCha20-Poly1305 encrypted blobs.
    /// </summary>
    public sealed class NostrSignalingRelay : ISignalingRelay
    {
        private const int EphemeralMeshworkKind = 29332;
        private readonly Uri relayUri;
        private readonly CryptoIdentity ephemeralRelayIdentity = CryptoIdentity.Generate();
        private ClientWebSocket ws;
        private CancellationTokenSource cts;
        private Task receiveTask;

        public event Action<string, string> MessageReceived;

        public NostrSignalingRelay(string relayUrl)
        {
            relayUri = new Uri(relayUrl);
            Name = $"Nostr ({relayUri.Host})";
        }

        public string Name { get; }
        public bool IsConnected => ws?.State == WebSocketState.Open;

        public async Task ConnectAsync(CancellationToken ct = default)
        {
            ws?.Dispose();
            ws = new ClientWebSocket();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(relayUri, timeoutCts.Token).ConfigureAwait(false);
            cts = new CancellationTokenSource();
            receiveTask = Task.Run(() => ReceiveLoopAsync(cts.Token));
        }

        public async Task SubscribeTopicAsync(string blindTopicHex, CancellationToken ct = default)
        {
            if (!IsConnected) {
                return;
            }
            var subId = blindTopicHex[..16];
            var req = Json.Serialize(new object[] {
                "REQ",
                subId,
                new Dictionary<string, object> {
                    ["kinds"] = new[] { EphemeralMeshworkKind },
                    ["#x"] = new[] { blindTopicHex }
                }
            });
            await SendTextAsync(req, ct).ConfigureAwait(false);
        }

        public async Task PublishAsync(string blindTopicHex, string encryptedPayloadBase64, CancellationToken ct = default)
        {
            if (!IsConnected) {
                return;
            }

            var createdAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var pubkeyHex = ephemeralRelayIdentity.NodeId.ToLowerInvariant();
            var tags = new[] { new[] { "x", blindTopicHex } };

            var eventForId = Json.Serialize(new object[] {
                0,
                pubkeyHex,
                createdAt,
                EphemeralMeshworkKind,
                tags,
                encryptedPayloadBase64
            });
            var idHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(eventForId))).ToLowerInvariant();

            var evt = new Dictionary<string, object> {
                ["id"] = idHash,
                ["pubkey"] = pubkeyHex,
                ["created_at"] = createdAt,
                ["kind"] = EphemeralMeshworkKind,
                ["tags"] = tags,
                ["content"] = encryptedPayloadBase64,
                ["sig"] = Convert.ToHexString(ephemeralRelayIdentity.Sign(Encoding.UTF8.GetBytes(idHash))).ToLowerInvariant()
            };

            var msg = Json.Serialize(new object[] { "EVENT", evt });
            await SendTextAsync(msg, ct).ConfigureAwait(false);
        }

        private async Task SendTextAsync(string text, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            var sb = new StringBuilder();
            try {
                while (!ct.IsCancellationRequested && ws?.State == WebSocketState.Open) {
                    var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) {
                        break;
                    }
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (!result.EndOfMessage) {
                        continue;
                    }

                    var raw = sb.ToString();
                    sb.Clear();

                    try {
                        using var doc = JsonDocument.Parse(raw);
                        var root = doc.RootElement;
                        if (root.ValueKind == JsonValueKind.Array &&
                            root.GetArrayLength() >= 3 &&
                            root[0].GetString() == "EVENT") {
                            var evt = root[2];
                            var content = evt.GetProperty("content").GetString();
                            string topic = null;
                            if (evt.TryGetProperty("tags", out var tagsEl)) {
                                foreach (var tag in tagsEl.EnumerateArray()) {
                                    if (tag.GetArrayLength() >= 2 && tag[0].GetString() == "x") {
                                        topic = tag[1].GetString();
                                        break;
                                    }
                                }
                            }
                            if (!string.IsNullOrEmpty(topic) && !string.IsNullOrEmpty(content)) {
                                MessageReceived?.Invoke(topic, content);
                            }
                        }
                    } catch {
                        // Ignore malformed relay messages
                    }
                }
            } catch {
                // Socket closed
            }
        }

        public void Dispose()
        {
            try { cts?.Cancel(); } catch { }
            try { ws?.Dispose(); } catch { }
            try { cts?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// WebTorrent WebSocket tracker relay for Trystero-compatible swarm matchmaking.
    /// </summary>
    public sealed class WebTorrentTrackerRelay : ISignalingRelay
    {
        private readonly Uri trackerUri;
        private readonly string peerId = "-MW0300-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        private ClientWebSocket ws;
        private CancellationTokenSource cts;
        private Task receiveTask;

        public event Action<string, string> MessageReceived;

        public WebTorrentTrackerRelay(string trackerUrl)
        {
            trackerUri = new Uri(trackerUrl);
            Name = $"WebTorrent ({trackerUri.Host})";
        }

        public string Name { get; }
        public bool IsConnected => ws?.State == WebSocketState.Open;

        public async Task ConnectAsync(CancellationToken ct = default)
        {
            ws?.Dispose();
            ws = new ClientWebSocket();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(trackerUri, timeoutCts.Token).ConfigureAwait(false);
            cts = new CancellationTokenSource();
            receiveTask = Task.Run(() => ReceiveLoopAsync(cts.Token));
        }

        public Task SubscribeTopicAsync(string blindTopicHex, CancellationToken ct = default)
        {
            return PublishAsync(blindTopicHex, string.Empty, ct);
        }

        public async Task PublishAsync(string blindTopicHex, string encryptedPayloadBase64, CancellationToken ct = default)
        {
            if (!IsConnected) {
                return;
            }

            var infoHash20 = blindTopicHex.Length >= 40 ? blindTopicHex[..40].ToLowerInvariant() : blindTopicHex;
            var payload = new Dictionary<string, object> {
                ["action"] = "announce",
                ["info_hash"] = infoHash20,
                ["peer_id"] = peerId,
                ["numwant"] = 10
            };
            if (!string.IsNullOrEmpty(encryptedPayloadBase64)) {
                payload["offers"] = new[] {
                    new Dictionary<string, object> {
                        ["offer_id"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant(),
                        ["offer"] = new Dictionary<string, string> {
                            ["type"] = "offer",
                            ["sdp"] = encryptedPayloadBase64
                        }
                    }
                };
            }

            var bytes = Encoding.UTF8.GetBytes(Json.Serialize(payload));
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            var sb = new StringBuilder();
            try {
                while (!ct.IsCancellationRequested && ws?.State == WebSocketState.Open) {
                    var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) {
                        break;
                    }
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (!result.EndOfMessage) {
                        continue;
                    }

                    var raw = sb.ToString();
                    sb.Clear();

                    try {
                        using var doc = JsonDocument.Parse(raw);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("info_hash", out var ihEl) &&
                            root.TryGetProperty("offer", out var offerEl) &&
                            offerEl.TryGetProperty("sdp", out var sdpEl)) {
                            var topicPrefix = ihEl.GetString();
                            var payload = sdpEl.GetString();
                            if (!string.IsNullOrEmpty(topicPrefix) && !string.IsNullOrEmpty(payload)) {
                                MessageReceived?.Invoke(topicPrefix, payload);
                            }
                        }
                    } catch {
                        // Ignore malformed tracker frames
                    }
                }
            } catch {
                // Socket closed
            }
        }

        public void Dispose()
        {
            try { cts?.Cancel(); } catch { }
            try { ws?.Dispose(); } catch { }
            try { cts?.Dispose(); } catch { }
        }
    }

    public sealed class TrysteroSignalingService : IDisposable
    {
        public static readonly string[] DefaultIceServers = {
            "stun:stun.l.google.com:19302",
            "stun:stun.cloudflare.com:3478"
        };

        private static readonly byte[] RoomKeyHkdfInfo = Encoding.UTF8.GetBytes("meshwork-trystero-signal-v3");

        private readonly Core core;
        private readonly List<ISignalingRelay> relays = new List<ISignalingRelay>();
        private readonly ConcurrentDictionary<string, Network> topicToNetwork = new ConcurrentDictionary<string, Network>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, IWebRtcPeerConnection> activeNegotiations = new ConcurrentDictionary<string, IWebRtcPeerConnection>();
        private readonly ConcurrentDictionary<string, WebRtcTransport> activeTransports = new ConcurrentDictionary<string, WebRtcTransport>();
        private readonly ConcurrentDictionary<string, List<SignalingEnvelope>> pendingIceCandidates = new ConcurrentDictionary<string, List<SignalingEnvelope>>();
        private readonly SemaphoreSlim signalLock = new SemaphoreSlim(1, 1);
        private readonly object relayLock = new object();

        public IReadOnlyList<string> IceServers { get; set; } = DefaultIceServers;

        public event Action<string> SignalingStatusChanged;

        public TrysteroSignalingService(Core core)
        {
            this.core = core ?? throw new ArgumentNullException(nameof(core));
        }

        public ISignalingRelay[] Relays {
            get {
                lock (relayLock) {
                    return relays.ToArray();
                }
            }
        }

        public void AddRelay(ISignalingRelay relay)
        {
            if (relay == null) {
                throw new ArgumentNullException(nameof(relay));
            }
            lock (relayLock) {
                relays.Add(relay);
            }
            relay.MessageReceived += OnRelayMessageReceived;
        }

        public static string ComputeBlindTopic(string networkId)
        {
            return Common.Utils.SHA256Str($"meshwork:trystero:{networkId}");
        }

        public static byte[] DeriveRoomSignalingKey(Network network)
        {
            if (network == null) {
                throw new ArgumentNullException(nameof(network));
            }
            return CryptoIdentity.DeriveKeyHkdf(
                Encoding.UTF8.GetBytes(network.NetworkName),
                Encoding.UTF8.GetBytes(network.NetworkID),
                RoomKeyHkdfInfo,
                CryptoIdentity.SymmetricKeySize);
        }

        public string EncryptSignalingEnvelope(Network network, SignalingEnvelope envelope)
        {
            if (envelope == null) {
                throw new ArgumentNullException(nameof(envelope));
            }

            envelope.SenderNodeId = core.MyNodeID;
            envelope.NetworkId = network.NetworkID;
            envelope.TimestampMs = Common.Utils.GetUnixTimestampMs();
            envelope.SignatureBase64 = Convert.ToBase64String(core.Identity.Sign(envelope.GetCanonicalSignBytes()));

            var json = Encoding.UTF8.GetBytes(Json.Serialize(envelope));
            var key = DeriveRoomSignalingKey(network);
            var nonce = RandomNumberGenerator.GetBytes(CryptoIdentity.NonceSize);
            var cipher = CryptoIdentity.EncryptChaChaPoly(key, nonce, json);

            var combined = new byte[CryptoIdentity.NonceSize + cipher.Length];
            Buffer.BlockCopy(nonce, 0, combined, 0, CryptoIdentity.NonceSize);
            Buffer.BlockCopy(cipher, 0, combined, CryptoIdentity.NonceSize, cipher.Length);
            return Convert.ToBase64String(combined);
        }

        public SignalingEnvelope DecryptSignalingEnvelope(Network network, string encryptedPayloadBase64)
        {
            var combined = Convert.FromBase64String(encryptedPayloadBase64);
            if (combined.Length < CryptoIdentity.NonceSize + CryptoIdentity.TagSize) {
                throw new UnableToDecryptException();
            }

            var nonce = new byte[CryptoIdentity.NonceSize];
            var cipher = new byte[combined.Length - CryptoIdentity.NonceSize];
            Buffer.BlockCopy(combined, 0, nonce, 0, CryptoIdentity.NonceSize);
            Buffer.BlockCopy(combined, CryptoIdentity.NonceSize, cipher, 0, cipher.Length);

            var key = DeriveRoomSignalingKey(network);
            var plain = CryptoIdentity.DecryptChaChaPoly(key, nonce, cipher);
            var envelope = Json.Deserialize<SignalingEnvelope>(Encoding.UTF8.GetString(plain));

            if (envelope == null ||
                string.IsNullOrEmpty(envelope.SenderNodeId) ||
                string.IsNullOrEmpty(envelope.SignatureBase64)) {
                throw new InvalidSignatureException();
            }

            var sig = Convert.FromBase64String(envelope.SignatureBase64);
            if (!CryptoIdentity.Verify(envelope.SenderNodeId, envelope.GetCanonicalSignBytes(), sig)) {
                throw new InvalidSignatureException();
            }

            return envelope;
        }

        public async Task StartAsync(CancellationToken ct = default)
        {
            foreach (var network in core.Networks) {
                var topic = ComputeBlindTopic(network.NetworkID);
                topicToNetwork[topic] = network;
            }

            foreach (var relay in Relays) {
                try {
                    if (!relay.IsConnected) {
                        await relay.ConnectAsync(ct).ConfigureAwait(false);
                    }
                    foreach (var topic in topicToNetwork.Keys) {
                        await relay.SubscribeTopicAsync(topic, ct).ConfigureAwait(false);
                    }
                    SignalingStatusChanged?.Invoke($"Connected to {relay.Name}");
                } catch (Exception ex) {
                    LoggingService.LogWarning("Signaling relay {0} failed: {1}", relay.Name, ex.Message);
                    SignalingStatusChanged?.Invoke($"Relay {relay.Name} offline");
                }
            }
        }

        public async Task RegisterNetworkAsync(Network network, CancellationToken ct = default)
        {
            var topic = ComputeBlindTopic(network.NetworkID);
            topicToNetwork[topic] = network;

            foreach (var relay in Relays.Where(r => r.IsConnected)) {
                await relay.SubscribeTopicAsync(topic, ct).ConfigureAwait(false);
            }
            await AnnouncePresenceAsync(network, ct).ConfigureAwait(false);
        }

        public async Task AnnouncePresenceAsync(Network network, CancellationToken ct = default)
        {
            var env = new SignalingEnvelope {
                Kind = "announce"
            };
            await PublishEnvelopeAsync(network, env, ct).ConfigureAwait(false);
        }

        public async Task InitiatePeerConnectionAsync(Network network, string targetNodeId, CancellationToken ct = default)
        {
            await signalLock.WaitAsync(ct).ConfigureAwait(false);
            try {
                await InitiatePeerConnectionCoreAsync(network, targetNodeId, ct).ConfigureAwait(false);
            } finally {
                signalLock.Release();
            }
        }

        private async Task InitiatePeerConnectionCoreAsync(Network network, string targetNodeId, CancellationToken ct = default)
        {
            if (core.WebRtcAdapter == null) {
                return;
            }
            if (string.Equals(targetNodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return;
            }

            var key = $"{network.NetworkID}:{targetNodeId}";
            if (activeNegotiations.ContainsKey(key)) {
                return;
            }

            var peer = core.WebRtcAdapter.CreatePeerConnection(isOfferer: true, targetNodeId, IceServers);
            activeNegotiations[key] = peer;

            var localIce = AttachLocalIceBuffer(peer, network, targetNodeId);

            var transport = new WebRtcTransport(peer, incoming: false, ConnectionType.NodeConnection, targetNodeId);
            activeTransports[key] = transport;

            var offerSdp = await peer.CreateOfferAsync(ct).ConfigureAwait(false);
            await PublishEnvelopeAsync(network, new SignalingEnvelope {
                Kind = "offer",
                TargetNodeId = targetNodeId,
                Sdp = offerSdp
            }, ct).ConfigureAwait(false);

            await localIce.FlushAndEnableImmediateAsync(ct).ConfigureAwait(false);

            network.ConnectTo(transport);
        }

        private PendingLocalIceBuffer AttachLocalIceBuffer(IWebRtcPeerConnection peer, Network network, string targetNodeId)
        {
            var buffer = new PendingLocalIceBuffer(this, network);
            peer.LocalIceCandidateGenerated += (candidate, mid, mline) => {
                buffer.OnCandidate(new SignalingEnvelope {
                    Kind = "ice",
                    TargetNodeId = targetNodeId,
                    Candidate = candidate,
                    SdpMid = mid,
                    SdpMLineIndex = mline
                });
            };
            return buffer;
        }

        private sealed class PendingLocalIceBuffer(TrysteroSignalingService service, Network network)
        {
            private readonly object gate = new object();
            private readonly List<SignalingEnvelope> buffered = new List<SignalingEnvelope>();
            private bool ready;

            public void OnCandidate(SignalingEnvelope env)
            {
                lock (gate) {
                    if (!ready) {
                        buffered.Add(env);
                        return;
                    }
                }
                _ = service.PublishEnvelopeAsync(network, env);
            }

            public async Task FlushAndEnableImmediateAsync(CancellationToken ct = default)
            {
                List<SignalingEnvelope> toPublish;
                lock (gate) {
                    ready = true;
                    toPublish = buffered.ToList();
                    buffered.Clear();
                }
                foreach (var env in toPublish) {
                    await service.PublishEnvelopeAsync(network, env, ct).ConfigureAwait(false);
                }
            }
        }

        private async Task PublishEnvelopeAsync(Network network, SignalingEnvelope env, CancellationToken ct = default)
        {
            var topic = ComputeBlindTopic(network.NetworkID);
            var encrypted = EncryptSignalingEnvelope(network, env);

            foreach (var relay in Relays.Where(r => r.IsConnected)) {
                try {
                    await relay.PublishAsync(topic, encrypted, ct).ConfigureAwait(false);
                } catch (Exception ex) {
                    LoggingService.LogWarning("Failed to publish signaling message on {0}: {1}", relay.Name, ex.Message);
                }
            }
        }

        private void OnRelayMessageReceived(string topic, string encryptedPayloadBase64)
        {
            _ = Task.Run(() => HandleRelayMessageAsync(topic, encryptedPayloadBase64));
        }

        private async Task HandleRelayMessageAsync(string topic, string encryptedPayloadBase64)
        {
            Network network = null;
            if (!topicToNetwork.TryGetValue(topic, out network)) {
                network = topicToNetwork
                    .FirstOrDefault(kvp => kvp.Key.StartsWith(topic, StringComparison.OrdinalIgnoreCase))
                    .Value;
            }
            if (network == null) {
                return;
            }

            SignalingEnvelope env;
            try {
                env = DecryptSignalingEnvelope(network, encryptedPayloadBase64);
            } catch {
                return;
            }

            if (string.Equals(env.SenderNodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return;
            }
            if (!string.IsNullOrEmpty(env.TargetNodeId) &&
                !string.Equals(env.TargetNodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return;
            }
            if (!network.TrustedNodes.ContainsKey(env.SenderNodeId)) {
                return;
            }
            if (core.WebRtcAdapter == null) {
                return;
            }

            var key = $"{network.NetworkID}:{env.SenderNodeId}";

            await signalLock.WaitAsync().ConfigureAwait(false);
            try {
                switch (env.Kind) {
                    case "announce":
                        // Deterministic tie-breaker so only one peer sends the WebRTC offer
                        if (string.CompareOrdinal(core.MyNodeID, env.SenderNodeId) < 0 &&
                            !network.LocalConnections.Any(c => c.NodeRemote?.NodeID == env.SenderNodeId)) {
                            await InitiatePeerConnectionCoreAsync(network, env.SenderNodeId).ConfigureAwait(false);
                        }
                        break;

                    case "offer": {
                        if (activeNegotiations.TryGetValue(key, out var existingPeer)) {
                            if (string.CompareOrdinal(core.MyNodeID, env.SenderNodeId) < 0) {
                                break; // Our outbound offer wins tie-breaker
                            }
                            existingPeer.Dispose();
                        }

                        var peer = core.WebRtcAdapter.CreatePeerConnection(isOfferer: false, env.SenderNodeId, IceServers);
                        activeNegotiations[key] = peer;

                        var localIce = AttachLocalIceBuffer(peer, network, env.SenderNodeId);

                        var transport = new WebRtcTransport(peer, incoming: true, ConnectionType.NodeConnection, env.SenderNodeId) {
                            Network = network
                        };
                        activeTransports[key] = transport;

                        var added = 0;
                        peer.DataChannelOpened += () => {
                            if (Interlocked.Exchange(ref added, 1) == 0) {
                                _ = Task.Run(() => core.TransportManager.Add(transport));
                            }
                        };

                        var answerSdp = await peer.CreateAnswerAsync(env.Sdp).ConfigureAwait(false);
                        await PublishEnvelopeAsync(network, new SignalingEnvelope {
                            Kind = "answer",
                            TargetNodeId = env.SenderNodeId,
                            Sdp = answerSdp
                        }).ConfigureAwait(false);

                        await localIce.FlushAndEnableImmediateAsync().ConfigureAwait(false);

                        if (pendingIceCandidates.TryRemove(key, out var earlyRemoteIce)) {
                            foreach (var ice in earlyRemoteIce) {
                                await peer.AddIceCandidateAsync(ice.Candidate, ice.SdpMid, ice.SdpMLineIndex).ConfigureAwait(false);
                            }
                        }

                        if (peer.IsOpen && Interlocked.Exchange(ref added, 1) == 0) {
                            _ = Task.Run(() => core.TransportManager.Add(transport));
                        }
                        break;
                    }

                    case "answer": {
                        if (activeNegotiations.TryGetValue(key, out var peer)) {
                            await peer.SetRemoteAnswerAsync(env.Sdp).ConfigureAwait(false);
                            if (pendingIceCandidates.TryRemove(key, out var earlyRemoteIce)) {
                                foreach (var ice in earlyRemoteIce) {
                                    await peer.AddIceCandidateAsync(ice.Candidate, ice.SdpMid, ice.SdpMLineIndex).ConfigureAwait(false);
                                }
                            }
                        }
                        break;
                    }

                    case "ice": {
                        if (activeNegotiations.TryGetValue(key, out var peer)) {
                            await peer.AddIceCandidateAsync(env.Candidate, env.SdpMid, env.SdpMLineIndex).ConfigureAwait(false);
                        } else {
                            var list = pendingIceCandidates.GetOrAdd(key, _ => new List<SignalingEnvelope>());
                            list.Add(env);
                        }
                        break;
                    }
                }
            } finally {
                signalLock.Release();
            }
        }

        public void Dispose()
        {
            foreach (var peer in activeNegotiations.Values) {
                try { peer.Dispose(); } catch { }
            }
            activeNegotiations.Clear();
            activeTransports.Clear();
            pendingIceCandidates.Clear();
            signalLock.Dispose();

            foreach (var relay in Relays) {
                try { relay.Dispose(); } catch { }
            }
        }
    }
}
