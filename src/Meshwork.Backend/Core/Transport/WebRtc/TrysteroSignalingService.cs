using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Meshwork.Backend.Core.Collections;
using Meshwork.Common.Serialization;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;

namespace Meshwork.Backend.Core.Transport.WebRtc
{
    public interface ISignalingRelay : IDisposable
    {
        string Name { get; }
        string Url { get; }
        bool IsConnected { get; }
        Task ConnectAsync(CancellationToken ct = default);
        Task SubscribeTopicAsync(string blindTopicHex, CancellationToken ct = default);
        Task PublishAsync(string blindTopicHex, string encryptedPayloadBase64, CancellationToken ct = default);
        event Action<string, string> MessageReceived; // (blindTopicHex, encryptedPayloadBase64)
    }

    public sealed class SignalingEnvelope
    {
        public string MessageId { get; set; }
        public string SessionId { get; set; }
        public string Kind { get; set; } // "announce", "key_request", "offer", "answer", "ice"
        public string SenderNodeId { get; set; }
        public string SenderNickName { get; set; }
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
            var canonical = Json.Serialize(new object[] {
                MessageId ?? string.Empty,
                SessionId ?? string.Empty,
                Kind ?? string.Empty,
                SenderNodeId ?? string.Empty,
                SenderNickName ?? string.Empty,
                TargetNodeId ?? string.Empty,
                NetworkId ?? string.Empty,
                Sdp ?? string.Empty,
                Candidate ?? string.Empty,
                SdpMid ?? string.Empty,
                SdpMLineIndex?.ToString() ?? string.Empty,
                TimestampMs
            });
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
        public string Url => Name;
        public bool IsConnected { get; private set; }

        public Task ConnectAsync(CancellationToken ct = default)
        {
            if (!IsConnected) {
                IsConnected = true;
                hub.MessageBroadcast += OnHubBroadcast;
            }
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
    /// Minimal BIP-340 Schnorr (secp256k1) implementation for Nostr NIP-01 event signing and verification.
    /// </summary>
    public static class Bip340Schnorr
    {
        private static readonly X9ECParameters Secp256k1 = ECNamedCurveTable.GetByName("secp256k1");
        private static readonly Org.BouncyCastle.Math.EC.ECCurve Curve = Secp256k1.Curve;
        private static readonly Org.BouncyCastle.Math.EC.ECPoint G = Secp256k1.G;
        private static readonly BigInteger N = Secp256k1.N;
        private static readonly BigInteger P = Curve.Field.Characteristic;
        private static readonly BigInteger PPlus1Div4 = P.Add(BigInteger.One).ShiftRight(2);

        public static byte[] GeneratePrivateKey()
        {
            while (true) {
                var bytes = RandomNumberGenerator.GetBytes(32);
                var d = new BigInteger(1, bytes);
                if (d.SignValue > 0 && d.CompareTo(N) < 0) {
                    return bytes;
                }
            }
        }

        public static byte[] GetPublicKeyXOnly(byte[] privateKey32)
        {
            var d = new BigInteger(1, privateKey32);
            if (d.SignValue <= 0 || d.CompareTo(N) >= 0) {
                throw new ArgumentException("Invalid secp256k1 private key.", nameof(privateKey32));
            }
            var pt = G.Multiply(d).Normalize();
            return ToBytes32(pt.AffineXCoord.ToBigInteger());
        }

        public static byte[] Sign(byte[] privateKey32, byte[] msg32, byte[] auxRand32 = null)
        {
            if (privateKey32 == null || privateKey32.Length != 32) {
                throw new ArgumentException("Private key must be 32 bytes.", nameof(privateKey32));
            }
            if (msg32 == null || msg32.Length != 32) {
                throw new ArgumentException("Message hash must be 32 bytes.", nameof(msg32));
            }

            var d0 = new BigInteger(1, privateKey32);
            if (d0.SignValue <= 0 || d0.CompareTo(N) >= 0) {
                throw new ArgumentException("Private key out of range.", nameof(privateKey32));
            }

            var pPoint = G.Multiply(d0).Normalize();
            var d = HasEvenY(pPoint) ? d0 : N.Subtract(d0);
            var px = ToBytes32(pPoint.AffineXCoord.ToBigInteger());

            auxRand32 ??= RandomNumberGenerator.GetBytes(32);
            var auxHash = TaggedHash("BIP0340/aux", auxRand32);
            var dBytes = ToBytes32(d);
            var t = new byte[32];
            for (int i = 0; i < 32; i++) {
                t[i] = (byte)(dBytes[i] ^ auxHash[i]);
            }

            var rand = TaggedHash("BIP0340/nonce", t, px, msg32);
            var k0 = new BigInteger(1, rand).Mod(N);
            if (k0.SignValue == 0) {
                throw new CryptographicException("BIP-340 nonce k0 was zero.");
            }

            var rPoint = G.Multiply(k0).Normalize();
            var k = HasEvenY(rPoint) ? k0 : N.Subtract(k0);
            var rx = ToBytes32(rPoint.AffineXCoord.ToBigInteger());

            var eHash = TaggedHash("BIP0340/challenge", rx, px, msg32);
            var e = new BigInteger(1, eHash).Mod(N);
            var s = k.Add(e.Multiply(d)).Mod(N);

            var sig = new byte[64];
            Buffer.BlockCopy(rx, 0, sig, 0, 32);
            Buffer.BlockCopy(ToBytes32(s), 0, sig, 32, 32);
            return sig;
        }

        public static bool Verify(byte[] pubKeyXOnly32, byte[] msg32, byte[] sig64)
        {
            if (pubKeyXOnly32 == null || pubKeyXOnly32.Length != 32 ||
                msg32 == null || msg32.Length != 32 ||
                sig64 == null || sig64.Length != 64) {
                return false;
            }

            var pPoint = LiftX(pubKeyXOnly32);
            if (pPoint == null) {
                return false;
            }

            var rxBytes = sig64.AsSpan(0, 32).ToArray();
            var r = new BigInteger(1, rxBytes);
            var s = new BigInteger(1, sig64.AsSpan(32, 32).ToArray());
            if (r.CompareTo(P) >= 0 || s.CompareTo(N) >= 0) {
                return false;
            }

            var eHash = TaggedHash("BIP0340/challenge", rxBytes, pubKeyXOnly32, msg32);
            var e = new BigInteger(1, eHash).Mod(N);

            // R = s*G - e*P
            var negE = N.Subtract(e).Mod(N);
            var rPoint = G.Multiply(s).Add(pPoint.Multiply(negE)).Normalize();
            if (rPoint.IsInfinity || !HasEvenY(rPoint)) {
                return false;
            }

            return rPoint.AffineXCoord.ToBigInteger().Equals(r);
        }

        private static Org.BouncyCastle.Math.EC.ECPoint LiftX(byte[] xBytes32)
        {
            var x = new BigInteger(1, xBytes32);
            if (x.CompareTo(P) >= 0) {
                return null;
            }

            // y^2 = x^3 + 7 mod p
            var c = x.ModPow(BigInteger.Three, P).Add(BigInteger.ValueOf(7)).Mod(P);
            var y = c.ModPow(PPlus1Div4, P);
            if (!y.ModPow(BigInteger.Two, P).Equals(c)) {
                return null;
            }
            if (y.TestBit(0)) {
                y = P.Subtract(y);
            }
            return Curve.CreatePoint(x, y);
        }

        private static bool HasEvenY(Org.BouncyCastle.Math.EC.ECPoint normalized) =>
            !normalized.AffineYCoord.ToBigInteger().TestBit(0);

        private static byte[] TaggedHash(string tag, params byte[][] parts)
        {
            var tagHash = SHA256.HashData(Encoding.UTF8.GetBytes(tag));
            using var ms = new MemoryStream();
            ms.Write(tagHash, 0, tagHash.Length);
            ms.Write(tagHash, 0, tagHash.Length);
            foreach (var p in parts) {
                ms.Write(p, 0, p.Length);
            }
            return SHA256.HashData(ms.ToArray());
        }

        private static byte[] ToBytes32(BigInteger value)
        {
            var raw = value.ToByteArrayUnsigned();
            if (raw.Length == 32) {
                return raw;
            }
            var padded = new byte[32];
            if (raw.Length < 32) {
                Buffer.BlockCopy(raw, 0, padded, 32 - raw.Length, raw.Length);
            } else {
                Buffer.BlockCopy(raw, raw.Length - 32, padded, 0, 32);
            }
            return padded;
        }
    }

    /// <summary>
    /// Nostr NIP-01 WebSocket relay for Trystero-style serverless WebRTC signaling.
    /// Uses compliant secp256k1 BIP-340 Schnorr signatures and relaxed JSON escaping.
    /// Relays only observe blind SHA-256 topic hashes and ChaCha20-Poly1305 encrypted blobs.
    /// </summary>
    public sealed class NostrSignalingRelay : ISignalingRelay
    {
        private const int EphemeralMeshworkKind = 29332;
        private const int MaxWebSocketMessageBytes = 512 * 1024;
        private static readonly JsonSerializerOptions Nip01JsonOptions = new JsonSerializerOptions {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };

        private readonly Uri relayUri;
        private readonly byte[] ephemeralSecpPrivateKey = Bip340Schnorr.GeneratePrivateKey();
        private readonly string ephemeralPubKeyHex;
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, byte> subscribedTopics = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private ClientWebSocket ws;
        private CancellationTokenSource cts;
        private Task receiveTask;

        public event Action<string, string> MessageReceived;

        public NostrSignalingRelay(string relayUrl)
        {
            relayUri = new Uri(relayUrl);
            ephemeralPubKeyHex = Convert.ToHexString(Bip340Schnorr.GetPublicKeyXOnly(ephemeralSecpPrivateKey)).ToLowerInvariant();
            Name = $"Nostr ({relayUri.Host})";
        }

        public string Name { get; }
        public string Url => relayUri.ToString();
        public bool IsConnected => ws?.State == WebSocketState.Open;

        public static (string PubKeyHex, string IdHex, string SigHex, string EventMessageJson) BuildSignedNip01Event(
            string blindTopicHex,
            string content,
            byte[] secpPrivateKey32 = null,
            long? createdAtUnix = null)
        {
            var privKey = secpPrivateKey32 ?? Bip340Schnorr.GeneratePrivateKey();
            var pubKeyHex = Convert.ToHexString(Bip340Schnorr.GetPublicKeyXOnly(privKey)).ToLowerInvariant();
            var createdAt = createdAtUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var tags = new[] { new[] { "x", blindTopicHex } };

            var canonicalEventArray = JsonSerializer.Serialize(new object[] {
                0,
                pubKeyHex,
                createdAt,
                EphemeralMeshworkKind,
                tags,
                content
            }, Nip01JsonOptions);

            var idBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalEventArray));
            var idHex = Convert.ToHexString(idBytes).ToLowerInvariant();
            var sigBytes = Bip340Schnorr.Sign(privKey, idBytes);
            var sigHex = Convert.ToHexString(sigBytes).ToLowerInvariant();

            var evt = new Dictionary<string, object> {
                ["id"] = idHex,
                ["pubkey"] = pubKeyHex,
                ["created_at"] = createdAt,
                ["kind"] = EphemeralMeshworkKind,
                ["tags"] = tags,
                ["content"] = content,
                ["sig"] = sigHex
            };

            var msgJson = JsonSerializer.Serialize(new object[] { "EVENT", evt }, Nip01JsonOptions);
            return (pubKeyHex, idHex, sigHex, msgJson);
        }

        public async Task ConnectAsync(CancellationToken ct = default)
        {
            subscribedTopics.Clear();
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
            if (!IsConnected || !subscribedTopics.TryAdd(blindTopicHex, 0)) {
                return;
            }
            var subId = blindTopicHex[..Math.Min(16, blindTopicHex.Length)];
            var req = JsonSerializer.Serialize(new object[] {
                "REQ",
                subId,
                new Dictionary<string, object> {
                    ["kinds"] = new[] { EphemeralMeshworkKind },
                    ["#x"] = new[] { blindTopicHex }
                }
            }, Nip01JsonOptions);
            await SendTextAsync(req, ct).ConfigureAwait(false);
        }

        public async Task PublishAsync(string blindTopicHex, string encryptedPayloadBase64, CancellationToken ct = default)
        {
            if (!IsConnected) {
                return;
            }

            var (_, _, _, msg) = BuildSignedNip01Event(blindTopicHex, encryptedPayloadBase64, ephemeralSecpPrivateKey);
            await SendTextAsync(msg, ct).ConfigureAwait(false);
        }

        private async Task SendTextAsync(string text, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await sendLock.WaitAsync(ct).ConfigureAwait(false);
            try {
                if (ws?.State == WebSocketState.Open) {
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
            } finally {
                sendLock.Release();
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            using var ms = new MemoryStream();
            try {
                while (!ct.IsCancellationRequested && ws?.State == WebSocketState.Open) {
                    var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) {
                        break;
                    }
                    if (ms.Length + result.Count > MaxWebSocketMessageBytes) {
                        ms.SetLength(0);
                        LoggingService.LogWarning("Nostr relay {0} frame exceeded max size {1}; closing.", Name, MaxWebSocketMessageBytes);
                        break;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) {
                        continue;
                    }

                    var raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    ms.SetLength(0);

                    try {
                        using var doc = JsonDocument.Parse(raw);
                        var root = doc.RootElement;
                        if (root.ValueKind == JsonValueKind.Array &&
                            root.GetArrayLength() >= 3 &&
                            root[0].GetString() == "EVENT") {
                            var evt = root[2];
                            if (!evt.TryGetProperty("content", out var contentEl)) {
                                continue;
                            }
                            var content = contentEl.GetString();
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
            try { sendLock.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// WebTorrent WebSocket tracker relay for Trystero-compatible swarm matchmaking.
    /// Uses 20-byte binary/Latin-1 info_hash, serialized WebSocket writes, and offer/answer frame handling.
    /// </summary>
    public sealed class WebTorrentTrackerRelay : ISignalingRelay
    {
        private const int MaxWebSocketMessageBytes = 512 * 1024;
        private readonly Uri trackerUri;
        private readonly string peerId = "-MW0300-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, string> latin1ToHexTopic = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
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
        public string Url => trackerUri.ToString();
        public bool IsConnected => ws?.State == WebSocketState.Open;

        public static string ToTrackerInfoHash20(string blindTopicHex)
        {
            var hex40 = blindTopicHex.Length >= 40 ? blindTopicHex[..40] : blindTopicHex.PadRight(40, '0');
            var raw20 = Convert.FromHexString(hex40);
            return Encoding.Latin1.GetString(raw20);
        }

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
            var ih = ToTrackerInfoHash20(blindTopicHex);
            latin1ToHexTopic[ih] = blindTopicHex;
            return PublishAsync(blindTopicHex, string.Empty, ct);
        }

        public async Task PublishAsync(string blindTopicHex, string encryptedPayloadBase64, CancellationToken ct = default)
        {
            if (!IsConnected) {
                return;
            }

            var infoHash20 = ToTrackerInfoHash20(blindTopicHex);
            latin1ToHexTopic[infoHash20] = blindTopicHex;

            var payload = new Dictionary<string, object> {
                ["action"] = "announce",
                ["info_hash"] = infoHash20,
                ["peer_id"] = peerId,
                ["numwant"] = 10
            };
            if (!string.IsNullOrEmpty(encryptedPayloadBase64)) {
                payload["offers"] = new[] {
                    new Dictionary<string, object> {
                        ["offer_id"] = Encoding.Latin1.GetString(RandomNumberGenerator.GetBytes(20)),
                        ["offer"] = new Dictionary<string, string> {
                            ["type"] = "offer",
                            ["sdp"] = encryptedPayloadBase64
                        }
                    }
                };
            }

            var bytes = Encoding.UTF8.GetBytes(Json.Serialize(payload));
            await sendLock.WaitAsync(ct).ConfigureAwait(false);
            try {
                if (ws?.State == WebSocketState.Open) {
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
            } finally {
                sendLock.Release();
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            using var ms = new MemoryStream();
            try {
                while (!ct.IsCancellationRequested && ws?.State == WebSocketState.Open) {
                    var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) {
                        break;
                    }
                    if (ms.Length + result.Count > MaxWebSocketMessageBytes) {
                        ms.SetLength(0);
                        break;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) {
                        continue;
                    }

                    var raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    ms.SetLength(0);

                    try {
                        using var doc = JsonDocument.Parse(raw);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("info_hash", out var ihEl)) {
                            continue;
                        }
                        var rawIh = ihEl.GetString();
                        if (string.IsNullOrEmpty(rawIh)) {
                            continue;
                        }
                        var resolvedTopic = latin1ToHexTopic.TryGetValue(rawIh, out var fullHex) ? fullHex : rawIh;

                        string payload = null;
                        if (root.TryGetProperty("offer", out var offerEl) && offerEl.TryGetProperty("sdp", out var offerSdp)) {
                            payload = offerSdp.GetString();
                        } else if (root.TryGetProperty("answer", out var answerEl) && answerEl.TryGetProperty("sdp", out var answerSdp)) {
                            payload = answerSdp.GetString();
                        }

                        if (!string.IsNullOrEmpty(payload)) {
                            MessageReceived?.Invoke(resolvedTopic, payload);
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
            try { sendLock.Dispose(); } catch { }
        }
    }

    public sealed class TrysteroSignalingService : IDisposable
    {
        public static readonly string[] DefaultIceServers = {
            "stun:stun.l.google.com:19302",
            "stun:stun.cloudflare.com:3478"
        };

        private const long MaxEnvelopeSkewMs = 60_000;
        private static readonly TimeSpan StaleNegotiationTimeout = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan UntrustedPromptCooldown = TimeSpan.FromMinutes(2);
        private static readonly byte[] RoomKeyHkdfInfo = Encoding.UTF8.GetBytes("meshwork-trystero-signal-v3");

        private readonly Core core;
        private readonly List<ISignalingRelay> relays = new List<ISignalingRelay>();
        private readonly ConcurrentDictionary<string, Network> topicToNetwork = new ConcurrentDictionary<string, Network>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, IWebRtcPeerConnection> activeNegotiations = new ConcurrentDictionary<string, IWebRtcPeerConnection>();
        private readonly ConcurrentDictionary<string, DateTime> activeNegotiationStartedUtc = new ConcurrentDictionary<string, DateTime>();
        private readonly ConcurrentDictionary<string, string> activeSessionIds = new ConcurrentDictionary<string, string>();
        private readonly ConcurrentDictionary<string, WebRtcTransport> activeTransports = new ConcurrentDictionary<string, WebRtcTransport>();
        private readonly ConcurrentDictionary<string, List<SignalingEnvelope>> pendingIceCandidates = new ConcurrentDictionary<string, List<SignalingEnvelope>>();
        private readonly ConcurrentDictionary<string, DateTime> lastReplyAnnounceUtc = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> promptedUntrustedKeysUtc = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly MessageIdCollection seenEnvelopeIds = new MessageIdCollection();
        private readonly SemaphoreSlim signalLock = new SemaphoreSlim(1, 1);
        private readonly object relayLock = new object();
        private CancellationTokenSource discoveryCts;
        private Task discoveryTask;

        public static readonly TimeSpan DefaultDiscoveryInterval = TimeSpan.FromSeconds(25);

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
                if (relays.Any(r => string.Equals(r.Name, relay.Name, StringComparison.OrdinalIgnoreCase))) {
                    return;
                }
                relays.Add(relay);
            }
            relay.MessageReceived += OnRelayMessageReceived;
        }

        public bool RemoveRelay(ISignalingRelay relay)
        {
            if (relay == null) {
                return false;
            }
            bool removed;
            lock (relayLock) {
                removed = relays.Remove(relay);
            }
            if (removed) {
                relay.MessageReceived -= OnRelayMessageReceived;
                try { relay.Dispose(); } catch { }
            }
            return removed;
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

            if (string.IsNullOrEmpty(envelope.MessageId)) {
                envelope.MessageId = Guid.NewGuid().ToString("N");
            }
            envelope.SenderNodeId = core.MyNodeID;
            if (string.IsNullOrEmpty(envelope.SenderNickName)) {
                envelope.SenderNickName = network.LocalNode?.NickName ?? core.Settings?.NickName ?? string.Empty;
            }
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
                string.IsNullOrEmpty(envelope.SignatureBase64) ||
                !string.Equals(envelope.NetworkId, network.NetworkID, StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidSignatureException();
            }

            if (Math.Abs(Common.Utils.GetUnixTimestampMs() - envelope.TimestampMs) > MaxEnvelopeSkewMs) {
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

            var currentRelays = Relays;
            var tasks = currentRelays.Select(async relay => {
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
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        public void StartBackgroundDiscovery(TimeSpan? heartbeatInterval = null)
        {
            var interval = heartbeatInterval ?? DefaultDiscoveryInterval;
            lock (relayLock) {
                if (discoveryCts != null && !discoveryCts.IsCancellationRequested) {
                    return;
                }
                discoveryCts = new CancellationTokenSource();
                var ct = discoveryCts.Token;
                discoveryTask = Task.Run(() => BackgroundDiscoveryLoopAsync(interval, ct));
            }
        }

        public void StopBackgroundDiscovery()
        {
            CancellationTokenSource ctsToStop;
            lock (relayLock) {
                ctsToStop = discoveryCts;
                discoveryCts = null;
                discoveryTask = null;
            }
            if (ctsToStop != null) {
                try { ctsToStop.Cancel(); } catch { }
                try { ctsToStop.Dispose(); } catch { }
            }
        }

        public void TriggerNetworkDiscovery(Network network)
        {
            TriggerPeerDiscovery(network, null);
        }

        public void TriggerPeerDiscovery(Network network, string targetNodeId)
        {
            if (network == null || Relays.Length == 0) {
                return;
            }

            _ = Task.Run(async () => {
                try {
                    var topic = ComputeBlindTopic(network.NetworkID);
                    topicToNetwork[topic] = network;
                    if (!Relays.Any(r => r.IsConnected)) {
                        await StartAsync().ConfigureAwait(false);
                    }
                    await RegisterNetworkAsync(network).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(targetNodeId)) {
                        await SendKeyIntroductionAsync(network, targetNodeId).ConfigureAwait(false);
                    }
                } catch (Exception ex) {
                    LoggingService.LogDebug("TriggerPeerDiscovery error: {0}", ex.Message);
                }
            });
        }

        public async Task SendKeyIntroductionAsync(Network network, string targetNodeId, CancellationToken ct = default)
        {
            if (network == null || string.IsNullOrWhiteSpace(targetNodeId) ||
                string.Equals(targetNodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return;
            }

            var env = new SignalingEnvelope {
                Kind = "key_request",
                TargetNodeId = targetNodeId,
                SenderNickName = network.LocalNode?.NickName ?? core.Settings?.NickName ?? string.Empty
            };
            await PublishEnvelopeAsync(network, env, ct).ConfigureAwait(false);
        }

        private async Task BackgroundDiscoveryLoopAsync(TimeSpan interval, CancellationToken ct)
        {
            var firstCycle = true;
            while (!ct.IsCancellationRequested) {
                try {
                    if (Relays.Length > 0) {
                        await StartAsync(ct).ConfigureAwait(false);

                        foreach (var network in core.Networks) {
                            if (ct.IsCancellationRequested) {
                                break;
                            }
                            var topic = ComputeBlindTopic(network.NetworkID);
                            topicToNetwork[topic] = network;

                            var offlineTrustedPeers = network.TrustedNodes.Values
                                .Where(t =>
                                    t.AllowAutoConnect &&
                                    !network.LocalConnections.Any(c =>
                                        string.Equals(c.NodeRemote?.NodeID, t.NodeId, StringComparison.OrdinalIgnoreCase)))
                                .ToList();

                            if (firstCycle || offlineTrustedPeers.Count > 0) {
                                await AnnouncePresenceAsync(network, ct).ConfigureAwait(false);
                            }

                            // Re-introduce our Ed25519 key to offline friends so one-way adds
                            // trigger the Incoming Public Key prompt even if the friend opened Meshwork later.
                            foreach (var offlinePeer in offlineTrustedPeers) {
                                if (ct.IsCancellationRequested) {
                                    break;
                                }
                                await SendKeyIntroductionAsync(network, offlinePeer.NodeId, ct).ConfigureAwait(false);
                            }
                        }
                        firstCycle = false;
                    }
                } catch (OperationCanceledException) {
                    break;
                } catch (Exception ex) {
                    LoggingService.LogDebug("Background signaling discovery cycle error: {0}", ex.Message);
                }

                try {
                    await Task.Delay(interval, ct).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    break;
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

        private void CleanupPeerSession(string key, IWebRtcPeerConnection peer, WebRtcTransport transport)
        {
            string removedSessionId = null;
            if (activeNegotiations.TryGetValue(key, out var curPeer) && ReferenceEquals(curPeer, peer)) {
                activeNegotiations.TryRemove(key, out _);
                activeNegotiationStartedUtc.TryRemove(key, out _);
                activeSessionIds.TryRemove(key, out removedSessionId);
            }
            if (activeTransports.TryGetValue(key, out var curTransport) && ReferenceEquals(curTransport, transport)) {
                activeTransports.TryRemove(key, out _);
            }
            if (!string.IsNullOrEmpty(removedSessionId)) {
                pendingIceCandidates.TryRemove($"{key}:{removedSessionId}", out _);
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
            if (activeNegotiations.TryGetValue(key, out var existingPeer)) {
                if (existingPeer.IsOpen) {
                    return;
                }
                if (activeNegotiationStartedUtc.TryGetValue(key, out var startedAt) &&
                    (DateTime.UtcNow - startedAt) < StaleNegotiationTimeout) {
                    return;
                }
                // Tear down stale unanswered negotiation so reconnects never stay wedged
                if (activeTransports.TryRemove(key, out var staleTransport)) {
                    try { staleTransport.Disconnect(); } catch { }
                }
                activeNegotiations.TryRemove(key, out _);
                activeNegotiationStartedUtc.TryRemove(key, out _);
                activeSessionIds.TryRemove(key, out _);
                try { existingPeer.Dispose(); } catch { }
            }

            var sessionId = Guid.NewGuid().ToString("N");
            var peer = core.WebRtcAdapter.CreatePeerConnection(isOfferer: true, targetNodeId, IceServers);
            activeNegotiations[key] = peer;
            activeNegotiationStartedUtc[key] = DateTime.UtcNow;
            activeSessionIds[key] = sessionId;

            var localIce = AttachLocalIceBuffer(peer, network, targetNodeId, sessionId);

            var transport = new WebRtcTransport(peer, incoming: false, ConnectionType.NodeConnection, targetNodeId);
            activeTransports[key] = transport;

            // Ensure reconnects are never wedged after disconnect or close
            transport.Disconnected += (_, _) => CleanupPeerSession(key, peer, transport);
            peer.ConnectionClosed += _ => CleanupPeerSession(key, peer, transport);

            try {
                var offerSdp = await peer.CreateOfferAsync(ct).ConfigureAwait(false);
                await PublishEnvelopeAsync(network, new SignalingEnvelope {
                    SessionId = sessionId,
                    Kind = "offer",
                    TargetNodeId = targetNodeId,
                    Sdp = offerSdp
                }, ct).ConfigureAwait(false);

                await localIce.FlushAndEnableImmediateAsync(ct).ConfigureAwait(false);

                network.ConnectTo(transport);
            } catch {
                CleanupPeerSession(key, peer, transport);
                try { transport.Disconnect(); } catch { }
                try { peer.Dispose(); } catch { }
                throw;
            }
        }

        private PendingLocalIceBuffer AttachLocalIceBuffer(IWebRtcPeerConnection peer, Network network, string targetNodeId, string sessionId)
        {
            var buffer = new PendingLocalIceBuffer(this, network);
            peer.LocalIceCandidateGenerated += (candidate, mid, mline) => {
                buffer.OnCandidate(new SignalingEnvelope {
                    SessionId = sessionId,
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
            _ = Task.Run(async () => {
                try {
                    await HandleRelayMessageAsync(topic, encryptedPayloadBase64).ConfigureAwait(false);
                } catch (Exception ex) {
                    LoggingService.LogWarning("Unhandled signaling receive error: {0}", ex.Message);
                }
            });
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

            // Deduplicate across multiple relays and block envelope replays
            var dedupeKey = !string.IsNullOrEmpty(env.MessageId)
                ? env.MessageId
                : $"{env.Kind}:{env.SenderNodeId}:{env.TimestampMs}:{env.SignatureBase64}";
            seenEnvelopeIds.Purge();
            if (seenEnvelopeIds.ContainsKey(dedupeKey)) {
                return;
            }
            seenEnvelopeIds.Add(dedupeKey);

            if (string.Equals(env.SenderNodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return;
            }
            if (!string.IsNullOrEmpty(env.TargetNodeId) &&
                !string.Equals(env.TargetNodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                return;
            }

            var key = $"{network.NetworkID}:{env.SenderNodeId}";

            // Handle one-way friend introductions ("key_request") before the trusted-only filter
            // so adding a friend on one side pops up the Incoming Public Key dialog on the other side!
            if (string.Equals(env.Kind, "key_request", StringComparison.OrdinalIgnoreCase)) {
                if (!string.Equals(env.TargetNodeId, core.MyNodeID, StringComparison.OrdinalIgnoreCase)) {
                    return;
                }

                if (!network.TryGetTrustedNode(env.SenderNodeId, out var alreadyTrusted)) {
                    var now = DateTime.UtcNow;
                    var shouldPrompt = !promptedUntrustedKeysUtc.TryGetValue(key, out var lastPrompt) ||
                                       (now - lastPrompt) >= UntrustedPromptCooldown;
                    if (!shouldPrompt) {
                        return;
                    }
                    promptedUntrustedKeysUtc[key] = now;

                    var nick = string.IsNullOrWhiteSpace(env.SenderNickName)
                        ? $"Peer-{env.SenderNodeId[..Math.Min(8, env.SenderNodeId.Length)]}"
                        : env.SenderNickName.Trim();
                    var keyInfo = new Protocol.KeyInfo { Info = nick, Key = env.SenderNodeId };
                    var accepted = network.RaiseReceivedKey((Node)null, keyInfo);
                    if (!accepted) {
                        return;
                    }

                    alreadyTrusted = new TrustedNodeInfo(nick, env.SenderNodeId, env.SenderNodeId);
                    network.AddTrustedNode(alreadyTrusted);
                    core.Settings.SyncNetworkInfoAndSave(core);
                }

                if (core.WebRtcAdapter == null || !alreadyTrusted.AllowAutoConnect ||
                    network.LocalConnections.Any(c => string.Equals(c.NodeRemote?.NodeID, env.SenderNodeId, StringComparison.OrdinalIgnoreCase))) {
                    return;
                }

                await signalLock.WaitAsync().ConfigureAwait(false);
                try {
                    if (string.CompareOrdinal(core.MyNodeID, env.SenderNodeId) < 0) {
                        await InitiatePeerConnectionCoreAsync(network, env.SenderNodeId).ConfigureAwait(false);
                    } else {
                        var now = DateTime.UtcNow;
                        var shouldReply = !lastReplyAnnounceUtc.TryGetValue(key, out var lastReply) ||
                                          (now - lastReply) >= TimeSpan.FromSeconds(5);
                        if (shouldReply) {
                            lastReplyAnnounceUtc[key] = now;
                            await PublishEnvelopeAsync(network, new SignalingEnvelope {
                                Kind = "announce",
                                TargetNodeId = env.SenderNodeId
                            }).ConfigureAwait(false);
                        }
                    }
                } finally {
                    signalLock.Release();
                }
                return;
            }

            if (!network.TryGetTrustedNode(env.SenderNodeId, out var trustedSender)) {
                return;
            }
            if (core.WebRtcAdapter == null) {
                return;
            }

            await signalLock.WaitAsync().ConfigureAwait(false);
            try {
                switch (env.Kind) {
                    case "announce":
                        if (!trustedSender.AllowAutoConnect ||
                            network.LocalConnections.Any(c => string.Equals(c.NodeRemote?.NodeID, env.SenderNodeId, StringComparison.OrdinalIgnoreCase))) {
                            break;
                        }
                        // Deterministic tie-breaker so only the lower NodeID peer sends the WebRTC offer.
                        // If we are the higher NodeID peer, immediately send a rate-limited reply announce
                        // so the lower NodeID peer discovers us right away without waiting for a heartbeat.
                        if (string.CompareOrdinal(core.MyNodeID, env.SenderNodeId) < 0) {
                            await InitiatePeerConnectionCoreAsync(network, env.SenderNodeId).ConfigureAwait(false);
                        } else {
                            var now = DateTime.UtcNow;
                            var shouldReply = !lastReplyAnnounceUtc.TryGetValue(key, out var lastReply) ||
                                              (now - lastReply) >= TimeSpan.FromSeconds(5);
                            if (shouldReply) {
                                lastReplyAnnounceUtc[key] = now;
                                await PublishEnvelopeAsync(network, new SignalingEnvelope {
                                    Kind = "announce",
                                    TargetNodeId = env.SenderNodeId
                                }).ConfigureAwait(false);
                            }
                        }
                        break;

                    case "offer": {
                        if (activeNegotiations.TryGetValue(key, out var existingPeer)) {
                            if (string.CompareOrdinal(core.MyNodeID, env.SenderNodeId) < 0) {
                                break; // Our outbound offer wins tie-breaker
                            }
                            if (activeTransports.TryRemove(key, out var existingTransport)) {
                                try { existingTransport.Disconnect(); } catch { }
                            }
                            activeNegotiations.TryRemove(key, out _);
                            activeSessionIds.TryRemove(key, out _);
                            try { existingPeer.Dispose(); } catch { }
                        }

                        var sessionId = string.IsNullOrEmpty(env.SessionId) ? Guid.NewGuid().ToString("N") : env.SessionId;
                        var peer = core.WebRtcAdapter.CreatePeerConnection(isOfferer: false, env.SenderNodeId, IceServers);
                        activeNegotiations[key] = peer;
                        activeNegotiationStartedUtc[key] = DateTime.UtcNow;
                        activeSessionIds[key] = sessionId;

                        var localIce = AttachLocalIceBuffer(peer, network, env.SenderNodeId, sessionId);

                        var transport = new WebRtcTransport(peer, incoming: true, ConnectionType.NodeConnection, env.SenderNodeId) {
                            Network = network
                        };
                        activeTransports[key] = transport;

                        transport.Disconnected += (_, _) => CleanupPeerSession(key, peer, transport);
                        peer.ConnectionClosed += _ => CleanupPeerSession(key, peer, transport);

                        var added = 0;
                        peer.DataChannelOpened += () => {
                            if (Interlocked.Exchange(ref added, 1) == 0) {
                                _ = Task.Run(() => core.TransportManager.Add(transport));
                            }
                        };

                        try {
                            var answerSdp = await peer.CreateAnswerAsync(env.Sdp).ConfigureAwait(false);
                            await PublishEnvelopeAsync(network, new SignalingEnvelope {
                                SessionId = sessionId,
                                Kind = "answer",
                                TargetNodeId = env.SenderNodeId,
                                Sdp = answerSdp
                            }).ConfigureAwait(false);

                            await localIce.FlushAndEnableImmediateAsync(CancellationToken.None).ConfigureAwait(false);

                            if (pendingIceCandidates.TryRemove($"{key}:{sessionId}", out var earlyRemoteIce)) {
                                foreach (var ice in earlyRemoteIce) {
                                    await peer.AddIceCandidateAsync(ice.Candidate, ice.SdpMid, ice.SdpMLineIndex).ConfigureAwait(false);
                                }
                            }

                            if (peer.IsOpen && Interlocked.Exchange(ref added, 1) == 0) {
                                _ = Task.Run(() => core.TransportManager.Add(transport));
                            }
                        } catch {
                            CleanupPeerSession(key, peer, transport);
                            try { transport.Disconnect(); } catch { }
                            try { peer.Dispose(); } catch { }
                            throw;
                        }
                        break;
                    }

                    case "answer": {
                        if (activeNegotiations.TryGetValue(key, out var peer)) {
                            activeSessionIds.TryGetValue(key, out var currentSessionId);
                            if (!string.IsNullOrEmpty(currentSessionId) &&
                                !string.IsNullOrEmpty(env.SessionId) &&
                                !string.Equals(env.SessionId, currentSessionId, StringComparison.Ordinal)) {
                                break; // Ignore stale answer from a superseded glare attempt
                            }
                            await peer.SetRemoteAnswerAsync(env.Sdp).ConfigureAwait(false);
                            var iceBucketKey = $"{key}:{currentSessionId ?? env.SessionId ?? string.Empty}";
                            if (pendingIceCandidates.TryRemove(iceBucketKey, out var earlyRemoteIce)) {
                                foreach (var ice in earlyRemoteIce) {
                                    await peer.AddIceCandidateAsync(ice.Candidate, ice.SdpMid, ice.SdpMLineIndex).ConfigureAwait(false);
                                }
                            }
                        }
                        break;
                    }

                    case "ice": {
                        if (activeNegotiations.TryGetValue(key, out var peer) &&
                            (!activeSessionIds.TryGetValue(key, out var currentSessionId) ||
                             string.IsNullOrEmpty(env.SessionId) ||
                             string.Equals(env.SessionId, currentSessionId, StringComparison.Ordinal))) {
                            await peer.AddIceCandidateAsync(env.Candidate, env.SdpMid, env.SdpMLineIndex).ConfigureAwait(false);
                        } else {
                            // Buffer ICE candidates keyed by session so candidates arriving before a glare-winning offer are preserved
                            var iceBucketKey = $"{key}:{env.SessionId ?? string.Empty}";
                            var list = pendingIceCandidates.GetOrAdd(iceBucketKey, _ => new List<SignalingEnvelope>());
                            if (list.Count < 64) {
                                list.Add(env);
                            }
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
            StopBackgroundDiscovery();
            foreach (var peer in activeNegotiations.Values) {
                try { peer.Dispose(); } catch { }
            }
            activeNegotiations.Clear();
            activeNegotiationStartedUtc.Clear();
            activeTransports.Clear();
            pendingIceCandidates.Clear();
            signalLock.Dispose();

            foreach (var relay in Relays) {
                try { relay.Dispose(); } catch { }
            }
        }
    }
}
