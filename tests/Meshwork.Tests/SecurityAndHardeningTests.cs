using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Common.Serialization;
using Xunit;

namespace Meshwork.Tests;

public class SecurityAndHardeningTests
{
    [Fact]
    public void MessagePackRejectsLz4DecompressionBomb()
    {
        // Construct a MessagePack Ext8 (0xC7) with type code 99 (Lz4Block) and uncompressed length = 100 MB (varint/int32)
        // MessagePack int32 marker 0xD2 followed by big-endian 100_000_000 (0x05F5E100)
        var payload = new byte[]
        {
            0xC7,       // Ext8
            0x06,       // 6 bytes of ext data
            99,         // Lz4Block extension code
            0xD2, 0x05, 0xF5, 0xE1, 0x00, // uncompressed length = 100,000,000 bytes (> 8 MB cap)
            0x00        // dummy compressed byte
        };

        var ex = Assert.Throws<InvalidOperationException>(() => MeshworkSerializer.Deserialize<NodeInfo>(payload.AsMemory(), compressed: true));
        Assert.Contains("exceeds limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MessageRejectsStaleTimestampAndHeaderVersionTampering()
    {
        using var alice = new TestNodeHarness("SecAlice", networkName: "SecNet");
        var fakeDest = new Node(alice.Network, CryptoIdentity.Generate().NodeId) { NickName = "Target" };
        var msg = alice.Network.MessageBuilder.CreateRequestKeyMessage(fakeDest);
        var wire = msg.GetAssembledData();

        // Tamper WireVersion byte (index 2) -> must fail deserialization / verification
        var badVersion = (byte[])wire.Clone();
        badVersion[2] ^= 0x01;
        Assert.ThrowsAny<Exception>(() => Message.Parse(alice.Network, badVersion, out _));

        // Craft a message whose timestamp (offset 22, 8-byte LE uint64 unix seconds) is 15 minutes in the past (> 600s MaxClockSkewSeconds)
        var stale = (byte[])wire.Clone();
        var staleSeconds = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 900);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(stale.AsSpan(22, 8), staleSeconds);
        // Re-sign stale bytes over [0..3] + [4..sigStart] (excludes mutable TTL at byte 3)
        var sigStart = stale.Length - CryptoIdentity.SignatureSize;
        var signable = new byte[sigStart - 1];
        Buffer.BlockCopy(stale, 0, signable, 0, 3);
        Buffer.BlockCopy(stale, 4, signable, 3, sigStart - 4);
        var newSig = alice.Core.Identity.Sign(signable);
        Buffer.BlockCopy(newSig, 0, stale, sigStart, CryptoIdentity.SignatureSize);

        var staleEx = Assert.Throws<FormatException>(() => Message.Parse(alice.Network, stale, out _));
        Assert.Contains("timestamp", staleEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProtectedChatRoomUsesPbkdf2MasterKeyAndFastHkdfPerMessage()
    {
        using var alice = new TestNodeHarness("ChatAlice", networkName: "ChatSecNet");
        var roomName = "#vault";
        var password = "correct-horse-battery-staple";

        var masterKey = Encryption.DeriveRoomMasterKey(roomName, password);
        var roomId = Encryption.ComputeProtectedRoomId(roomName, masterKey);

        // Must NOT be plain unsalted SHA-512 of roomName+password
        Assert.NotEqual(Meshwork.Common.Utils.SHA512Str(roomName), roomId);
        Assert.NotEqual(Meshwork.Common.Utils.SHA512Str(roomName + password), roomId);

        var room = new ChatRoom(alice.Network, roomId, roomName);
        Assert.True(room.HasPassword);
        Assert.False(room.TestPassword("wrong-password"));
        Assert.False(room.TestPassword(string.Empty));
        Assert.True(room.TestPassword(password));

        var contextSalt = System.Text.Encoding.UTF8.GetBytes(roomId);
        var ct1 = Encryption.EncryptWithMasterKey(masterKey, "hello world", contextSalt);
        var ct2 = Encryption.EncryptWithMasterKey(masterKey, "hello world", contextSalt);
        Assert.NotEqual(ct1, ct2); // fresh per-message random salt/nonce

        Assert.Equal("hello world", Encryption.DecryptWithMasterKey(masterKey, ct1, contextSalt));
        Assert.Equal("hello world", Encryption.DecryptWithMasterKey(masterKey, ct2, contextSalt));

        var wrongKey = Encryption.DeriveRoomMasterKey(roomName, "wrong-password");
        Assert.ThrowsAny<Exception>(() => Encryption.DecryptWithMasterKey(wrongKey, ct1, contextSalt));
    }

    [Fact]
    public void MemoVerifyPreservesUnreadFlagAndRejectsCrossAuthorOverwrite()
    {
        using var alice = new TestNodeHarness("MemoAlice", networkName: "MemoSecNet");
        using var mallory = new TestNodeHarness("MemoMallory", networkName: "MemoSecNet");

        var memo = new Memo(alice.Network)
        {
            Subject = "Original Notice",
            Text = "Signed by Alice"
        };
        memo.Sign();
        Assert.True(memo.Unread);

        // Verify() must NOT clear Unread
        Assert.True(memo.Verify());
        Assert.True(memo.Unread);

        alice.Network.PostMemo(memo);
        Assert.Single(alice.Network.Memos);

        // Mallory tries to overwrite Alice's memo ID with her own signed memo
        var spoofOnMallory = new Memo(mallory.Network, new MemoInfo
        {
            ID = memo.ID,
            FromNodeID = mallory.Core.MyNodeID,
            Subject = "Hijacked Notice",
            Text = "Tampered by Mallory",
            CreatedOn = DateTime.UtcNow
        });
        spoofOnMallory.Sign();
        Assert.True(spoofOnMallory.Verify());

        var spoofInfo = new MemoInfo
        {
            ID = spoofOnMallory.ID,
            FromNodeID = mallory.Core.MyNodeID,
            Subject = spoofOnMallory.Subject,
            Text = "Tampered by Mallory",
            CreatedOn = spoofOnMallory.CreatedOn,
            Signature = spoofOnMallory.Signature
        };
        var spoofMemoOnAlice = new Memo(alice.Network, spoofInfo);

        // Must be rejected without replacing Alice's original memo
        alice.Network.AddOrUpdateMemo(spoofMemoOnAlice);
        var stored = alice.Network.Memos.Single(m => m.ID == memo.ID);
        Assert.Equal("Original Notice", stored.Subject);
        Assert.Equal(alice.Core.MyNodeID, stored.Node.NodeID);
    }

    [Fact]
    public async Task SpoofedConnectionDownAndBadForwardedPacketDoNotBreakDirectNeighborLink()
    {
        using var alice = new TestNodeHarness("FwdAlice", networkName: "FwdSecNet");
        using var bob = new TestNodeHarness("FwdBob", networkName: "FwdSecNet");
        using var charlie = new TestNodeHarness("FwdCharlie", networkName: "FwdSecNet");

        TestNodeHarness.MutualTrust(alice, bob);
        TestNodeHarness.MutualTrust(bob, charlie);
        TestNodeHarness.MutualTrust(alice, charlie, allowAutoConnect: false);

        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, bob);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(bob, charlie);

        await TestNodeHarness.WaitUntilAsync(
            () => TestNodeHarness.IsE2EReady(alice.Network, charlie.Core.MyNodeID) &&
                  TestNodeHarness.IsE2EReady(charlie.Network, alice.Core.MyNodeID),
            timeoutMs: 12000,
            timeoutMessage: "3-node line topology did not become ready.");

        // 1. Charlie tries to spoof a ConnectionDown tearing down Alice <-> Bob!
        var spoofDown = charlie.Network.MessageBuilder.CreateConnectionDownMessage(alice.Core.MyNodeID, bob.Core.MyNodeID);
        charlie.Network.SendBroadcast(spoofDown, charlie.Network.LocalNode);

        // 2. Corrupt a forwarded packet from Charlie -> Alice and send directly over Bob's transport to Alice
        var fakeMsg = charlie.Network.MessageBuilder.CreateRequestKeyMessage(
            charlie.Network.GetNode(alice.Core.MyNodeID));
        var corruptWire = (byte[])fakeMsg.GetAssembledData().Clone();
        corruptWire[^1] ^= 0xFF; // break Charlie's Ed25519 signature while From == Charlie != Bob
        var bobToAlice = bob.Network.ReadyLocalConnections.Single(c => c.NodeRemote?.NodeID == alice.Core.MyNodeID);
        bobToAlice.Transport.SendMessage(corruptWire);

        // 3. Verify Alice's connection to Bob stays Ready AND subsequent valid DMs from Charlie still arrive!
        var dmTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Network.PrivateMessage += (net, from, text) =>
        {
            if (from.NodeID == charlie.Core.MyNodeID)
            {
                dmTcs.TrySetResult(text);
            }
        };

        await Task.Delay(250);
        Assert.Single(alice.Network.ReadyLocalConnections);
        Assert.Equal(bob.Core.MyNodeID, alice.Network.ReadyLocalConnections[0].NodeRemote.NodeID);

        charlie.Network.SendPrivateMessage(charlie.Network.GetNode(alice.Core.MyNodeID), "Still alive after corrupt forward!");
        var received = await dmTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Still alive after corrupt forward!", received);
    }

    [Fact]
    public void AckMethodRejectsUnexpectedSender()
    {
        using var alice = new TestNodeHarness("AckAlice", networkName: "AckNet");
        var bobId = CryptoIdentity.Generate().NodeId;
        var malloryId = CryptoIdentity.Generate().NodeId;
        var invoked = false;

        var msgId = "ack-test-message-id";
        var ack = new AckMethod(msgId, (_, _) => invoked = true, null)
        {
            ExpectedFromNodeId = bobId
        };

        alice.Network.RegisterAckMethod(msgId, ack);

        // Wrong sender must fail to consume the ACK
        Assert.False(alice.Network.TryConsumeAckMethod(msgId, malloryId, out _));
        Assert.False(invoked);

        // Expected sender succeeds and removes the ACK entry
        Assert.True(alice.Network.TryConsumeAckMethod(msgId, bobId, out var consumed));
        consumed.CallMethod(DateTime.UtcNow);
        Assert.True(invoked);
        Assert.False(alice.Network.TryConsumeAckMethod(msgId, bobId, out _));
    }
}
