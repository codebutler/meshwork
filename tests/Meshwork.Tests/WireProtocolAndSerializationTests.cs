using System;
using System.IO;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Collections;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Common.Serialization;
using Xunit;

namespace Meshwork.Tests;

public class WireProtocolAndSerializationTests
{
    [Fact]
    public void MessagePackUnionErrorRoundTripsThroughWirePacket()
    {
        using var harness = new TestNodeHarness("SerializerNode");
        var net = harness.Network;

        var msg = new Message(net, MessageType.CriticalError)
        {
            From = harness.Core.MyNodeID,
            To = Network.BroadcastNodeID,
            TTL = 4,
            Content = new InvalidNetworkNameError("WrongNet", "MeshworkTestNet")
        };

        var wireBytes = msg.GetAssembledData();
        Assert.True(wireBytes.Length >= Message.MinPacketSize);
        Assert.Equal((byte)'M', wireBytes[0]);
        Assert.Equal((byte)'W', wireBytes[1]);
        Assert.Equal(0x03, wireBytes[2]);

        var parsed = Message.Parse(net, wireBytes, out var senderId);
        Assert.Equal(harness.Core.MyNodeID, senderId);
        Assert.Equal(MessageType.CriticalError, parsed.Type);
        Assert.Equal((byte)4, parsed.TTL);

        var err = Assert.IsType<InvalidNetworkNameError>(parsed.Content);
        Assert.Equal("WrongNet", err.TheirName);
        Assert.Equal("MeshworkTestNet", err.OurName);
    }

    [Fact]
    public void WirePacketRejectsTamperedSignature()
    {
        using var harness = new TestNodeHarness("TamperCheck");
        var msg = new Message(harness.Network, MessageType.Ping)
        {
            From = harness.Core.MyNodeID,
            To = Network.BroadcastNodeID,
            TTL = 3,
            Content = 42UL
        };

        var wireBytes = msg.GetAssembledData();
        // Flip a byte inside the payload region
        wireBytes[Message.HeaderSize] ^= 0x42;

        Assert.Throws<InvalidSignatureException>(() =>
            Message.Parse(harness.Network, wireBytes, out _));
    }

    [Fact]
    public void MutableTtlDecrementPreservesEd25519SignatureValidity()
    {
        using var harness = new TestNodeHarness("TtlNode");
        var msg = new Message(harness.Network, MessageType.Ping)
        {
            From = harness.Core.MyNodeID,
            To = Network.BroadcastNodeID,
            TTL = 5,
            Content = 123456UL
        };

        var bytes = msg.GetAssembledData();
        var hop1 = Message.Parse(harness.Network, bytes, out _);
        Assert.True(hop1.DecrementTtl());
        Assert.Equal((byte)4, hop1.TTL);

        var reassembled = hop1.GetAssembledData();
        var hop2 = Message.Parse(harness.Network, reassembled, out _);
        Assert.Equal((byte)4, hop2.TTL);
        Assert.Equal(123456UL, Assert.IsType<ulong>(hop2.Content));
    }

    [Fact]
    public void PathUtilRejectsTraversalSegments()
    {
        Assert.Equal("/local/docs/readme.txt", PathUtil.CleanPath("/local/./docs/readme.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => PathUtil.CleanPath("/local/../../etc/passwd"));
        Assert.Throws<UnauthorizedAccessException>(() => PathUtil.CleanPath("..\\..\\secret"));
    }

    [Fact]
    public void MessageIdCollectionEvictsOldestAtCapacity()
    {
        var cache = new MessageIdCollection();
        for (int i = 0; i < 10_005; i++)
        {
            cache.Add($"id-{i}");
        }

        Assert.False(cache.ContainsKey("id-0"));
        Assert.False(cache.ContainsKey("id-4"));
        Assert.True(cache.ContainsKey("id-5"));
        Assert.True(cache.ContainsKey("id-10004"));
    }

    [Fact]
    public void JsonSettingsSerializerHonorsDontSerializeAttribute()
    {
        var sample = new SampleConfig { Name = "mesh", SecretRuntimeState = "ignore-me" };
        var json = Json.Serialize(sample);
        Assert.Contains("\"Name\"", json);
        Assert.DoesNotContain("ignore-me", json);
    }

    private sealed class SampleConfig
    {
        public string Name { get; set; } = string.Empty;

        [DontSerialize]
        public string SecretRuntimeState { get; set; } = string.Empty;
    }
}
