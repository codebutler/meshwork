using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;
using Xunit;

namespace Meshwork.Tests;

public class MeshNetworkIntegrationTests
{
    [Fact]
    public async Task ThreeNodeLineTopologySupportsMultiHopE2EChatMemoSearchAndChunkedTransfer()
    {
        using var nodeA = new TestNodeHarness("Alice");
        using var nodeB = new TestNodeHarness("Bob");
        using var nodeC = new TestNodeHarness("Charlie");

        // Share a 192 KB binary file (3 x 64 KB chunks) on Alice before connecting
        var payloadBytes = RandomNumberGenerator.GetBytes(192 * 1024 + 513);
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(payloadBytes));
        var sharedFilePath = Path.Combine(nodeA.SharedDir, "testpayload.bin");
        await File.WriteAllBytesAsync(sharedFilePath, payloadBytes);

        nodeA.Settings.LastShareScan = DateTime.MinValue;
        nodeA.Core.RescanSharedDirectories();
        await TestNodeHarness.WaitUntilAsync(
            () => !nodeA.Core.ShareBuilder.Going &&
                  !nodeA.Core.ShareHasher.Going &&
                  nodeA.Network.LocalNode.Files > 0,
            timeoutMs: 15000,
            timeoutMessage: "Alice failed to index and hash shared file.");

        // Line topology: Alice <-> Bob <-> Charlie (AllowAutoConnect=false so A & C only route through B)
        TestNodeHarness.MutualTrust(nodeA, nodeB, allowAutoConnect: false);
        TestNodeHarness.MutualTrust(nodeB, nodeC, allowAutoConnect: false);
        TestNodeHarness.MutualTrust(nodeA, nodeC, allowAutoConnect: false);

        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(nodeA, nodeB);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(nodeB, nodeC);

        // Wait for Hello propagation + multi-hop E2E X25519 key exchange between Alice & Charlie through Bob
        await TestNodeHarness.WaitUntilAsync(
            () => TestNodeHarness.IsE2EReady(nodeA.Network, nodeC.Core.MyNodeID) &&
                  TestNodeHarness.IsE2EReady(nodeC.Network, nodeA.Core.MyNodeID),
            timeoutMs: 15000,
            timeoutMessage: "Multi-hop E2E session key exchange between Alice and Charlie did not complete.");

        // Confirm line topology only has 1 direct TCP link on A and C, and 2 on B
        Assert.Single(nodeA.Network.LocalConnections);
        Assert.Single(nodeC.Network.LocalConnections);
        Assert.Equal(2, nodeB.Network.LocalConnections.Length);

        // 1. Multi-hop E2E Private Message: Alice -> Charlie via Bob
        var dmTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeC.Network.PrivateMessage += (net, from, text) =>
        {
            if (from.NodeID == nodeA.Core.MyNodeID)
            {
                dmTcs.TrySetResult(text);
            }
        };
        var charlieOnAlice = nodeA.Network.GetNode(nodeC.Core.MyNodeID);
        nodeA.Network.SendPrivateMessage(charlieOnAlice, "Hello over multi-hop E2E!");
        var receivedDm = await dmTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Hello over multi-hop E2E!", receivedDm);

        // 2. Password-protected Chat Room across the mesh
        var roomTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeA.Network.JoinOrCreateChat("#secret-room", "roompass");
        nodeC.Network.JoinOrCreateChat("#secret-room", "roompass");

        var aliceRoom = nodeA.Network.ChatRooms.First(r => r.Name == "#secret-room");
        var charlieRoom = nodeC.Network.ChatRooms.First(r => r.Name == "#secret-room");

        nodeC.Network.ChatMessage += (room, from, text) =>
        {
            if (room.Id == charlieRoom.Id && from.NodeID == nodeA.Core.MyNodeID)
            {
                roomTcs.TrySetResult(text);
            }
        };
        await TestNodeHarness.WaitUntilAsync(() => charlieRoom.Users.ContainsKey(nodeA.Core.MyNodeID), 10000);
        nodeA.Network.SendChatMessage(aliceRoom, "Encrypted room check");
        Assert.Equal("Encrypted room check", await roomTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        // 3. Ed25519 Signed Memo broadcast & signature verification
        var memoTcs = new TaskCompletionSource<Memo>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeC.Network.MemoAdded += (net, memo) =>
        {
            if (memo.Subject == "Integration Memo")
            {
                memoTcs.TrySetResult(memo);
            }
        };
        var postedMemo = new Memo(nodeA.Network)
        {
            Subject = "Integration Memo",
            Text = "Signed with Ed25519!"
        };
        postedMemo.Sign();
        nodeA.Network.PostMemo(postedMemo);
        var receivedMemo = await memoTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(receivedMemo.Verify());
        Assert.Equal("Signed with Ed25519!", receivedMemo.Text);

        // 4. Multi-hop Mesh File Search + 64 KB SHA-256 Chunked File Transfer: Charlie searches & downloads from Alice
        var search = nodeC.Core.FileSearchManager.NewFileSearch("testpayload", nodeC.Network.NetworkID);
        await TestNodeHarness.WaitUntilAsync(() => search.Results.Count > 0, timeoutMs: 10000);

        var fileResult = search.Results.First(r => r.Type == SearchResultType.File && r.Name == "testpayload.bin");
        var transferTcs = new TaskCompletionSource<IFileTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeC.Core.FileTransferManager.NewFileTransfer += t => transferTcs.TrySetResult(t);
        fileResult.Download();

        var transfer = await transferTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestNodeHarness.WaitUntilAsync(
            () => transfer.Status == FileTransferStatus.Completed,
            timeoutMs: 20000,
            timeoutMessage: $"Chunked transfer did not complete. Status={transfer.Status}, Detail={transfer.StatusDetail}");

        var downloadedPath = Path.Combine(nodeC.CompletedDir, "testpayload.bin");
        Assert.True(File.Exists(downloadedPath));
        var downloadedBytes = await File.ReadAllBytesAsync(downloadedPath);
        Assert.Equal(expectedSha256, Convert.ToHexString(SHA256.HashData(downloadedBytes)));
    }
}
