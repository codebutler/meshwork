using System;
using System.Net;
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
}
