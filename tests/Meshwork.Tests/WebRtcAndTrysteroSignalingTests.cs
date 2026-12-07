using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Transport.WebRtc;
using Xunit;

namespace Meshwork.Tests;

public class WebRtcAndTrysteroSignalingTests
{
    [Fact]
    public void TrysteroBlindTopicAndEncryptedSignalingEnvelopeVerify()
    {
        using var alice = new TestNodeHarness("SigAlice", networkName: "WebRtcRoom");
        using var bob = new TestNodeHarness("SigBob", networkName: "WebRtcRoom");

        var topicA = TrysteroSignalingService.ComputeBlindTopic(alice.Network.NetworkID);
        var topicB = TrysteroSignalingService.ComputeBlindTopic(bob.Network.NetworkID);
        Assert.Equal(64, topicA.Length);
        Assert.Equal(topicA, topicB);
        Assert.NotEqual(alice.Network.NetworkID, topicA);

        var envelope = new SignalingEnvelope
        {
            Kind = "offer",
            TargetNodeId = bob.Core.MyNodeID,
            Sdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n"
        };

        var encrypted = alice.Core.SignalingService.EncryptSignalingEnvelope(alice.Network, envelope);
        var decrypted = bob.Core.SignalingService.DecryptSignalingEnvelope(bob.Network, encrypted);

        Assert.Equal("offer", decrypted.Kind);
        Assert.Equal(alice.Core.MyNodeID, decrypted.SenderNodeId);
        Assert.Equal(bob.Core.MyNodeID, decrypted.TargetNodeId);
        Assert.Equal(envelope.Sdp, decrypted.Sdp);

        // Tamper encrypted base64 payload and ensure AEAD rejects
        var raw = Convert.FromBase64String(encrypted);
        raw[^1] ^= 0xFF;
        Assert.ThrowsAny<Exception>(() =>
            bob.Core.SignalingService.DecryptSignalingEnvelope(bob.Network, Convert.ToBase64String(raw)));
    }

    [Fact]
    public void LanDiscoveryServiceSignsAndVerifiesMulticastBeacons()
    {
        using var alice = new TestNodeHarness("LanAlice", networkName: "LanNet");
        using var bob = new TestNodeHarness("LanBob", networkName: "LanNet");

        var beacon = alice.Core.LanDiscovery.CreateSignedBeacon(alice.Network, 17332);
        var jsonBytes = System.Text.Encoding.UTF8.GetBytes(Meshwork.Common.Serialization.Json.Serialize(beacon));

        var nearby = bob.Core.LanDiscovery.ProcessBeaconBytes(jsonBytes, IPAddress.Loopback);
        Assert.NotNull(nearby);
        Assert.Equal(alice.Core.MyNodeID, nearby.NodeId);
        Assert.Equal(17332, nearby.Port);
        Assert.Equal("LanAlice", nearby.NickName);

        // Tamper signature
        beacon.TcpPort = 19999;
        var tamperedBytes = System.Text.Encoding.UTF8.GetBytes(Meshwork.Common.Serialization.Json.Serialize(beacon));
        Assert.Null(bob.Core.LanDiscovery.ProcessBeaconBytes(tamperedBytes, IPAddress.Loopback));
    }

    [Fact]
    public async Task SipSorceryWebRtcDataChannelEstablishesEncryptedMeshConnectionViaTrystero()
    {
        using var alice = new TestNodeHarness("RtcAlice", "RtcMesh", new SipSorceryWebRtcAdapter(IPAddress.Loopback));
        using var bob = new TestNodeHarness("RtcBob", "RtcMesh", new SipSorceryWebRtcAdapter(IPAddress.Loopback));

        TestNodeHarness.MutualTrust(alice, bob, allowAutoConnect: false);

        alice.Core.SignalingService.IceServers = Array.Empty<string>();
        bob.Core.SignalingService.IceServers = Array.Empty<string>();

        var hub = new InMemorySignalingHub();
        alice.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "test-hub-a"));
        bob.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "test-hub-b"));

        await alice.Core.SignalingService.StartAsync();
        await bob.Core.SignalingService.StartAsync();
        await alice.Core.SignalingService.RegisterNetworkAsync(alice.Network);
        await bob.Core.SignalingService.RegisterNetworkAsync(bob.Network);

        await alice.Core.SignalingService.InitiatePeerConnectionAsync(alice.Network, bob.Core.MyNodeID);

        await TestNodeHarness.WaitUntilAsync(
            () => TestNodeHarness.IsE2EReady(alice.Network, bob.Core.MyNodeID) &&
                  TestNodeHarness.IsE2EReady(bob.Network, alice.Core.MyNodeID),
            timeoutMs: 15000,
            timeoutMessage: "WebRTC DataChannel handshake and E2E exchange did not complete.");

        var dmTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.Network.PrivateMessage += (net, from, text) =>
        {
            if (from.NodeID == alice.Core.MyNodeID)
            {
                dmTcs.TrySetResult(text);
            }
        };

        var bobNode = alice.Network.GetNode(bob.Core.MyNodeID);
        alice.Network.SendPrivateMessage(bobNode, "Hello via SIPSorcery WebRTC DataChannel!");
        Assert.Equal("Hello via SIPSorcery WebRTC DataChannel!", await dmTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task SipSorceryWebRtcResolvesSimultaneousOfferGlareCleanly()
    {
        using var alice = new TestNodeHarness("GlareAlice", "GlareMesh", new SipSorceryWebRtcAdapter(IPAddress.Loopback));
        using var bob = new TestNodeHarness("GlareBob", "GlareMesh", new SipSorceryWebRtcAdapter(IPAddress.Loopback));

        TestNodeHarness.MutualTrust(alice, bob, allowAutoConnect: false);

        alice.Core.SignalingService.IceServers = Array.Empty<string>();
        bob.Core.SignalingService.IceServers = Array.Empty<string>();

        var hub = new InMemorySignalingHub();
        alice.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "glare-hub-a"));
        bob.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "glare-hub-b"));

        await alice.Core.SignalingService.StartAsync();
        await bob.Core.SignalingService.StartAsync();
        await alice.Core.SignalingService.RegisterNetworkAsync(alice.Network);
        await bob.Core.SignalingService.RegisterNetworkAsync(bob.Network);

        // Force simultaneous glare: BOTH peers initiate outbound offers to each other at once!
        await Task.WhenAll(
            alice.Core.SignalingService.InitiatePeerConnectionAsync(alice.Network, bob.Core.MyNodeID),
            bob.Core.SignalingService.InitiatePeerConnectionAsync(bob.Network, alice.Core.MyNodeID));

        await TestNodeHarness.WaitUntilAsync(
            () => TestNodeHarness.IsE2EReady(alice.Network, bob.Core.MyNodeID) &&
                  TestNodeHarness.IsE2EReady(bob.Network, alice.Core.MyNodeID),
            timeoutMs: 15000,
            timeoutMessage: "Simultaneous WebRTC glare did not resolve to an encrypted E2E connection.");
    }

    [Fact]
    public async Task ConnectToPeerAutomaticallyChoosesLanTcpOrNatTraversalTransport()
    {
        // Case 1: Peer discovered on LAN -> ConnectToPeerAsync chooses direct local TCP automatically
        using var lanA = new TestNodeHarness("AutoLanA", networkName: "AutoTransportNet");
        using var lanB = new TestNodeHarness("AutoLanB", networkName: "AutoTransportNet");
        TestNodeHarness.MutualTrust(lanA, lanB, allowAutoConnect: false);

        var beacon = lanB.Core.LanDiscovery.CreateSignedBeacon(lanB.Network, lanB.Core.TcpListener.LocalPort);
        lanA.Core.LanDiscovery.ProcessBeaconBytes(
            Encoding.UTF8.GetBytes(Meshwork.Common.Serialization.Json.Serialize(beacon)),
            IPAddress.Loopback);

        var lanTarget = new Node(lanA.Network, lanB.Core.MyNodeID) { NickName = "AutoLanB" };
        var lanStatus = await lanA.Network.ConnectToPeerAsync(lanTarget);
        Assert.Contains("local network", lanStatus, StringComparison.OrdinalIgnoreCase);

        await TestNodeHarness.WaitUntilAsync(
            () => TestNodeHarness.IsE2EReady(lanA.Network, lanB.Core.MyNodeID),
            timeoutMs: 10000,
            timeoutMessage: "Auto LAN TCP connection did not become ready.");

        // Calling ConnectToPeerAsync again on an already-connected peer is a clean no-op
        var alreadyStatus = await lanA.Network.ConnectToPeerAsync(lanA.Network.GetNode(lanB.Core.MyNodeID));
        Assert.Contains("Already directly connected", alreadyStatus, StringComparison.OrdinalIgnoreCase);

        // Case 2: Peer has no LAN/TCP destination -> ConnectToPeerAsync automatically falls back to P2P DataChannel
        using var natA = new TestNodeHarness("AutoNatA", "AutoNatNet", new SipSorceryWebRtcAdapter(IPAddress.Loopback));
        using var natB = new TestNodeHarness("AutoNatB", "AutoNatNet", new SipSorceryWebRtcAdapter(IPAddress.Loopback));
        TestNodeHarness.MutualTrust(natA, natB, allowAutoConnect: false);
        natA.Core.SignalingService.IceServers = Array.Empty<string>();
        natB.Core.SignalingService.IceServers = Array.Empty<string>();

        var hub = new InMemorySignalingHub();
        natA.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "auto-hub-a"));
        natB.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "auto-hub-b"));
        await natB.Core.SignalingService.StartAsync();
        await natB.Core.SignalingService.RegisterNetworkAsync(natB.Network);

        var natTarget = new Node(natA.Network, natB.Core.MyNodeID) { NickName = "AutoNatB" };
        var natStatus = await natA.Network.ConnectToPeerAsync(natTarget);
        Assert.Contains("Connecting to AutoNatB", natStatus, StringComparison.OrdinalIgnoreCase);

        await TestNodeHarness.WaitUntilAsync(
            () => TestNodeHarness.IsE2EReady(natA.Network, natB.Core.MyNodeID) &&
                  TestNodeHarness.IsE2EReady(natB.Network, natA.Core.MyNodeID),
            timeoutMs: 15000,
            timeoutMessage: "Auto P2P fallback connection did not become ready.");
    }

    [Fact]
    public void Bip340SchnorrAndNostrNip01EventSigningVerifyCorrectly()
    {
        var privKey = Bip340Schnorr.GeneratePrivateKey();
        var pubKey = Bip340Schnorr.GetPublicKeyXOnly(privKey);
        var msgHash = SHA256.HashData(Encoding.UTF8.GetBytes("meshwork-bip340-vector"));

        var sig = Bip340Schnorr.Sign(privKey, msgHash);
        Assert.Equal(64, sig.Length);
        Assert.True(Bip340Schnorr.Verify(pubKey, msgHash, sig));

        // Tamper signature -> must reject
        var badSig = (byte[])sig.Clone();
        badSig[0] ^= 0x80;
        Assert.False(Bip340Schnorr.Verify(pubKey, msgHash, badSig));

        // Tamper message -> must reject
        var badMsg = (byte[])msgHash.Clone();
        badMsg[^1] ^= 0x01;
        Assert.False(Bip340Schnorr.Verify(pubKey, badMsg, sig));

        // Build full NIP-01 EVENT frame with base64 '+' character (must NOT be \u002B-escaped!)
        var topic = TrysteroSignalingService.ComputeBlindTopic("test-network-id");
        var content = "a+b/c=d==";
        var built = NostrSignalingRelay.BuildSignedNip01Event(topic, content, privKey, createdAtUnix: 1700000000);

        Assert.Contains("\"a+b/c=d==\"", built.EventMessageJson);
        Assert.DoesNotContain("\\u002B", built.EventMessageJson, StringComparison.OrdinalIgnoreCase);

        // Verify BIP-340 signature over the NIP-01 event id
        var idBytes = Convert.FromHexString(built.IdHex);
        var sigBytes = Convert.FromHexString(built.SigHex);
        Assert.True(Bip340Schnorr.Verify(pubKey, idBytes, sigBytes));

        // Verify JSON structure ["EVENT", { id, pubkey, created_at, kind, tags, content, sig }]
        using var doc = JsonDocument.Parse(built.EventMessageJson);
        Assert.Equal("EVENT", doc.RootElement[0].GetString());
        Assert.Equal(built.IdHex, doc.RootElement[1].GetProperty("id").GetString());
        Assert.Equal(built.PubKeyHex, doc.RootElement[1].GetProperty("pubkey").GetString());
        Assert.Equal(built.SigHex, doc.RootElement[1].GetProperty("sig").GetString());
    }

    [Fact]
    public void WebTorrentTrackerInfoHashIsExactly20Latin1Bytes()
    {
        var topic = TrysteroSignalingService.ComputeBlindTopic("my-secret-mesh");
        var infoHash = WebTorrentTrackerRelay.ToTrackerInfoHash20(topic);
        Assert.Equal(20, infoHash.Length);
        Assert.Equal(20, Encoding.Latin1.GetByteCount(infoHash));
        Assert.Equal(infoHash, WebTorrentTrackerRelay.ToTrackerInfoHash20(topic));
    }

    [Fact]
    public void LanDiscoveryRejectsReplayedStaleTimestampBeacon()
    {
        using var alice = new TestNodeHarness("LanReplayAlice", networkName: "LanReplayNet");
        using var bob = new TestNodeHarness("LanReplayBob", networkName: "LanReplayNet");

        // Older beacon at port 17332 from 192.168.1.50
        var olderBeacon = alice.Core.LanDiscovery.CreateSignedBeacon(alice.Network, 17332);
        var olderBytes = Encoding.UTF8.GetBytes(Meshwork.Common.Serialization.Json.Serialize(olderBeacon));

        System.Threading.Thread.Sleep(15);

        // Newer beacon at port 18444 from 192.168.1.99
        var newerBeacon = alice.Core.LanDiscovery.CreateSignedBeacon(alice.Network, 18444);
        Assert.True(newerBeacon.TimestampMs > olderBeacon.TimestampMs);
        var newerBytes = Encoding.UTF8.GetBytes(Meshwork.Common.Serialization.Json.Serialize(newerBeacon));

        var accepted = bob.Core.LanDiscovery.ProcessBeaconBytes(newerBytes, IPAddress.Parse("192.168.1.99"));
        Assert.NotNull(accepted);
        Assert.Equal(18444, accepted!.Port);
        Assert.Equal(IPAddress.Parse("192.168.1.99"), accepted.Address);

        // Replaying the older signed beacon must be rejected (cannot hijack IP/port back to .50:17332)
        var replayed = bob.Core.LanDiscovery.ProcessBeaconBytes(olderBytes, IPAddress.Parse("192.168.1.50"));
        Assert.Null(replayed);

        var current = Assert.Single(bob.Core.LanDiscovery.DiscoveredPeers);
        Assert.Equal(18444, current.Port);
        Assert.Equal(IPAddress.Parse("192.168.1.99"), current.Address);
    }

    [Fact]
    public async Task TrustingPeerKeyAutomaticallyDiscoversAndConnectsWithoutManualAction()
    {
        var hub = new InMemorySignalingHub();
        using var alice = new TestNodeHarness("AutoAlice", networkName: "AutoDiscoveryNet",
            webRtcAdapter: new SipSorceryWebRtcAdapter(IPAddress.Loopback));
        using var bob = new TestNodeHarness("AutoBob", networkName: "AutoDiscoveryNet",
            webRtcAdapter: new SipSorceryWebRtcAdapter(IPAddress.Loopback));

        alice.Core.SignalingService.IceServers = Array.Empty<string>();
        bob.Core.SignalingService.IceServers = Array.Empty<string>();
        alice.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "AliceAutoRelay"));
        bob.Core.SignalingService.AddRelay(new InMemorySignalingRelay(hub, "BobAutoRelay"));

        // Start background discovery BEFORE either side trusts the other
        alice.Core.SignalingService.StartBackgroundDiscovery(TimeSpan.FromSeconds(30));
        bob.Core.SignalingService.StartBackgroundDiscovery(TimeSpan.FromSeconds(30));

        await TestNodeHarness.WaitUntilAsync(() =>
            alice.Core.SignalingService.Relays[0].IsConnected &&
            bob.Core.SignalingService.Relays[0].IsConnected);

        // Now simply add each other's public key — no manual Announce or Connect calls!
        alice.Network.AddTrustedNode(new TrustedNodeInfo(new PublicKey("AutoBob", bob.Core.MyNodeID)));
        await Task.Delay(150);
        bob.Network.AddTrustedNode(new TrustedNodeInfo(new PublicKey("AutoAlice", alice.Core.MyNodeID)));

        // Both peers should automatically discover each other (including higher-NodeID instant reply-announce)
        // and establish an encrypted E2E Meshwork link.
        await TestNodeHarness.WaitUntilAsync(() =>
            alice.Network.Nodes.TryGetValue(bob.Core.MyNodeID, out var bobOnAlice) && bobOnAlice.FinishedKeyExchange &&
            bob.Network.Nodes.TryGetValue(alice.Core.MyNodeID, out var aliceOnBob) && aliceOnBob.FinishedKeyExchange,
            timeoutMs: 12000);

        string? received = null;
        bob.Network.PrivateMessage += (_, _, msg) => received = msg;
        alice.Network.SendPrivateMessage(alice.Network.Nodes[bob.Core.MyNodeID], "Hello automatically discovered friend!");

        await TestNodeHarness.WaitUntilAsync(() => received == "Hello automatically discovered friend!", timeoutMs: 8000);
        Assert.Equal("Hello automatically discovered friend!", received);
    }
}
