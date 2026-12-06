using System;
using System.Linq;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Xunit;

namespace Meshwork.Tests;

public class RoutingAndTopologyTests
{
    [Fact]
    public async Task DijkstraPrefersRelayPathOverLeafNodeAndFallsBackWhenRelayDisconnects()
    {
        // Diamond topology:
        //      LeafPeer (CanRelay = false)
        //     /                           \
        // Alice                           Dave
        //     \                           /
        //      RelayPeer (CanRelay = true)
        using var alice = new TestNodeHarness("RtAlice", networkName: "DijkstraNet");
        using var leaf = new TestNodeHarness("RtLeaf", networkName: "DijkstraNet");
        using var relay = new TestNodeHarness("RtRelay", networkName: "DijkstraNet");
        using var dave = new TestNodeHarness("RtDave", networkName: "DijkstraNet");

        leaf.Network.LocalNode.CanRelay = false;
        relay.Network.LocalNode.CanRelay = true;

        TestNodeHarness.MutualTrust(alice, leaf);
        TestNodeHarness.MutualTrust(leaf, dave);
        TestNodeHarness.MutualTrust(alice, relay);
        TestNodeHarness.MutualTrust(relay, dave);
        TestNodeHarness.MutualTrust(alice, dave, allowAutoConnect: false);

        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, leaf);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(leaf, dave);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, relay);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(relay, dave);

        await TestNodeHarness.WaitUntilAsync(
            () => alice.Network.TryGetNode(dave.Core.MyNodeID, out _) &&
                  alice.Network.TryGetNode(leaf.Core.MyNodeID, out var leafOnAlice) && !leafOnAlice.CanRelay &&
                  alice.Network.TryGetNode(relay.Core.MyNodeID, out var relayOnAlice) && relayOnAlice.CanRelay &&
                  alice.Network.GetBestPath(dave.Core.MyNodeID) is { HopCount: 2 } path &&
                  path.NodeIds.Contains(relay.Core.MyNodeID),
            timeoutMs: 12000,
            timeoutMessage: "Alice did not compute 2-hop relay path through RelayPeer.");

        var bestViaRelay = alice.Network.GetBestPath(dave.Core.MyNodeID);
        Assert.NotNull(bestViaRelay);
        Assert.Equal(3, bestViaRelay!.NodeIds.Count);
        Assert.Equal(alice.Core.MyNodeID, bestViaRelay.NodeIds[0]);
        Assert.Equal(relay.Core.MyNodeID, bestViaRelay.NodeIds[1]);
        Assert.Equal(dave.Core.MyNodeID, bestViaRelay.NodeIds[2]);
        Assert.True(bestViaRelay.TotalCost < 1000.0, $"Expected low relay cost, got {bestViaRelay.TotalCost}");

        // Now disconnect RelayPeer -> Dijkstra must fall back to LeafPeer (penalized >= 1000, not banned)
        foreach (var conn in alice.Network.LocalConnections.Where(c => c.NodeRemote?.NodeID == relay.Core.MyNodeID))
        {
            conn.Disconnect();
        }

        await TestNodeHarness.WaitUntilAsync(
            () => alice.Network.GetBestPath(dave.Core.MyNodeID) is { HopCount: 2 } p &&
                  p.NodeIds.Contains(leaf.Core.MyNodeID),
            timeoutMs: 10000,
            timeoutMessage: "Alice did not fall back to LeafPeer when RelayPeer disconnected.");

        var fallbackPath = alice.Network.GetBestPath(dave.Core.MyNodeID);
        Assert.NotNull(fallbackPath);
        Assert.Equal(leaf.Core.MyNodeID, fallbackPath!.NodeIds[1]);
        Assert.True(fallbackPath.TotalCost >= 1000.0, $"Expected leaf transit penalty >= 1000, got {fallbackPath.TotalCost}");
    }

    [Fact]
    public async Task DijkstraPrefersLowerLatencyDirectNeighborRoute()
    {
        // Diamond where both Bob and Carol can relay, but Carol has much higher RTT
        using var alice = new TestNodeHarness("LatAlice", networkName: "LatencyNet");
        using var fastHop = new TestNodeHarness("LatFast", networkName: "LatencyNet");
        using var slowHop = new TestNodeHarness("LatSlow", networkName: "LatencyNet");
        using var dest = new TestNodeHarness("LatDest", networkName: "LatencyNet");

        TestNodeHarness.MutualTrust(alice, fastHop);
        TestNodeHarness.MutualTrust(fastHop, dest);
        TestNodeHarness.MutualTrust(alice, slowHop);
        TestNodeHarness.MutualTrust(slowHop, dest);
        TestNodeHarness.MutualTrust(alice, dest, allowAutoConnect: false);

        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, fastHop);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(fastHop, dest);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, slowHop);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(slowHop, dest);

        static bool HasEdge(Network net, string a, string b) =>
            net.Connections.Any(c =>
                (string.Equals(c.NodeLocal?.NodeID, a, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(c.NodeRemote?.NodeID, b, StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(c.NodeLocal?.NodeID, b, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(c.NodeRemote?.NodeID, a, StringComparison.OrdinalIgnoreCase)));

        await TestNodeHarness.WaitUntilAsync(
            () => alice.Network.ReadyLocalConnections.Length == 2 &&
                  alice.Network.TryGetNode(dest.Core.MyNodeID, out _) &&
                  HasEdge(alice.Network, fastHop.Core.MyNodeID, dest.Core.MyNodeID) &&
                  HasEdge(alice.Network, slowHop.Core.MyNodeID, dest.Core.MyNodeID),
            timeoutMs: 12000,
            timeoutMessage: "Diamond topology did not propagate both second-hop edges to Alice.");

        var fastConn = alice.Network.ReadyLocalConnections.First(c => c.NodeRemote?.NodeID == fastHop.Core.MyNodeID);
        var slowConn = alice.Network.ReadyLocalConnections.First(c => c.NodeRemote?.NodeID == slowHop.Core.MyNodeID);

        fastConn.Latency = 5;
        slowConn.Latency = 250;
        alice.Network.InvalidateRoutingTable();

        var path = alice.Network.GetBestPath(dest.Core.MyNodeID);
        Assert.NotNull(path);
        Assert.Equal(fastHop.Core.MyNodeID, path!.NodeIds[1]);

        // Flip latencies and verify Dijkstra immediately switches to slowHop (now faster)
        fastConn.Latency = 300;
        slowConn.Latency = 4;
        alice.Network.InvalidateRoutingTable();

        var flipped = alice.Network.GetBestPath(dest.Core.MyNodeID);
        Assert.NotNull(flipped);
        Assert.Equal(slowHop.Core.MyNodeID, flipped!.NodeIds[1]);
    }

    [Fact]
    public void IsolatedNodeBroadcastAndUnreachableUnicastDoNotThrow()
    {
        using var solo = new TestNodeHarness("Solo", networkName: "SoloNet");
        var fakePeer = new Node(solo.Network, CryptoIdentity.Generate().NodeId) { NickName = "Ghost" };

        // SendBroadcast with 0 connections must not throw ArgumentOutOfRangeException
        var memo = new Memo(solo.Network)
        {
            Subject = "Solo Memo",
            Text = "No neighbors yet"
        };
        memo.Sign();
        var pingBroadcast = solo.Network.MessageBuilder.CreateAddMemoMessage(memo);
        solo.Network.SendBroadcast(pingBroadcast, solo.Network.LocalNode);

        // Unreachable known node in Nodes (no graph path) must return null route and drop cleanly without throwing
        solo.Network.AddNode(fakePeer);
        Assert.Null(solo.Network.GetBestPath(fakePeer.NodeID));
        var msg = solo.Network.MessageBuilder.CreateRequestKeyMessage(fakePeer);
        solo.Network.SendRoutedMessage(msg);
    }
}
