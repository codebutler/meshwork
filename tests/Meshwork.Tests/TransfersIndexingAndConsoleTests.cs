using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileIndexing;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;
using Meshwork.Backend.Feature.FileTransfer.Chunked;
using Meshwork.Common;
using Xunit;
using ConsoleSettings = Meshwork.Client.Console.Settings;

namespace Meshwork.Tests;

public class TransfersIndexingAndConsoleTests
{
    [Fact]
    public async Task ChunkedTransferRejectsCorruptFullFileHashAndDoesNotCancelCompletedTransferOnRemove()
    {
        using var uploader = new TestNodeHarness("TxUp", networkName: "TransferSecNet");
        using var downloader = new TestNodeHarness("TxDown", networkName: "TransferSecNet");

        var payload = new byte[40 * 1024]; // 40 KB
        RandomNumberGenerator.Fill(payload);
        var sharedFile = Path.Combine(uploader.SharedDir, "verified-sample.bin");
        await File.WriteAllBytesAsync(sharedFile, payload);

        uploader.Settings.LastShareScan = DateTime.MinValue;
        uploader.Core.RescanSharedDirectories();
        await TestNodeHarness.WaitUntilAsync(
            () => uploader.Core.FileSystem.GetFile("/local/Shared/verified-sample.bin") is LocalFile lf &&
                  !string.IsNullOrEmpty(lf.InfoHash),
            timeoutMs: 10000,
            timeoutMessage: "Uploader did not finish hashing shared file.");

        TestNodeHarness.MutualTrust(uploader, downloader);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(uploader, downloader);

        // 1. Browse remote directory, download valid file, and verify RemoveTransfer does NOT mutate Completed -> Canceled
        var search = downloader.Core.FileSearchManager.NewFileSearch("verified-sample", downloader.Network.NetworkID);
        await TestNodeHarness.WaitUntilAsync(() => search.Results.Count > 0, timeoutMs: 10000);
        var fileResult = search.Results.First(r => r.Type == SearchResultType.File && r.Name == "verified-sample.bin");

        var transferTcs = new TaskCompletionSource<IFileTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);
        downloader.Core.FileTransferManager.NewFileTransfer += t => transferTcs.TrySetResult(t);
        fileResult.Download();

        var goodTransfer = await transferTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestNodeHarness.WaitUntilAsync(
            () => goodTransfer.Status == FileTransferStatus.Completed,
            timeoutMs: 12000,
            timeoutMessage: $"Valid download did not complete (status={goodTransfer.Status}, detail={goodTransfer.StatusDetail}).");

        downloader.Core.FileTransferManager.RemoveTransfer(goodTransfer);
        Assert.Equal(FileTransferStatus.Completed, goodTransfer.Status);

        // 2. Corrupt full-file InfoHash (piece hashes still match, but claimed full-file InfoHash is wrong)
        var localOnUploader = (LocalFile)uploader.Core.FileSystem.GetFile("/local/Shared/verified-sample.bin");
        var uploaderNodeOnDown = downloader.Network.GetNode(uploader.Core.MyNodeID);
        var fakeDir = new RemoteDirectory(downloader.Core, $"/{downloader.Network.NetworkID}/{uploader.Core.MyNodeID}/Shared");
        var badHashFile = new RemoteFile(fakeDir, new SharedFileListing
        {
            Name = "tampered-final.bin",
            Size = localOnUploader.Size,
            InfoHash = new string('A', 64), // mismatched full-file SHA-256
            PieceLength = localOnUploader.PieceLength,
            Pieces = localOnUploader.Pieces
        });
        var badTransfer = new ChunkedFileTransfer(downloader.Core, badHashFile);
        badTransfer.AddPeer(downloader.Network, uploaderNodeOnDown);
        // Feed the actual bytes directly as chunk 0 (valid piece hash, wrong full-file InfoHash)
        badTransfer.Start();
        badTransfer.HandleChunkData(downloader.Network, uploaderNodeOnDown, new FileChunkDataInfo
        {
            TransferId = badTransfer.Id,
            PieceIndex = 0,
            Data = payload
        });

        Assert.Equal(FileTransferStatus.Error, badTransfer.Status);
        Assert.False(File.Exists(Path.Combine(downloader.Settings.CompletedDownloadDir, "tampered-final.bin")));
    }

    [Fact]
    public async Task ChunkedTransferEnforcesAllowUploadingFalse()
    {
        using var uploader = new TestNodeHarness("NoUp", networkName: "NoUploadNet");
        using var downloader = new TestNodeHarness("NoDown", networkName: "NoUploadNet");

        var sharedFile = Path.Combine(uploader.SharedDir, "private.txt");
        await File.WriteAllTextAsync(sharedFile, "Should not upload when AllowUploading is false.");

        uploader.Settings.LastShareScan = DateTime.MinValue;
        uploader.Core.RescanSharedDirectories();
        await TestNodeHarness.WaitUntilAsync(
            () => uploader.Core.FileSystem.GetFile("/local/Shared/private.txt") is LocalFile lf &&
                  !string.IsNullOrEmpty(lf.InfoHash),
            timeoutMs: 10000);

        uploader.Network.AllowUploading = false;

        TestNodeHarness.MutualTrust(uploader, downloader);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(uploader, downloader);

        var transferTcs = new TaskCompletionSource<IFileTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);
        downloader.Core.FileTransferManager.NewFileTransfer += t => transferTcs.TrySetResult(t);

        var search = downloader.Core.FileSearchManager.NewFileSearch("private", downloader.Network.NetworkID);
        await TestNodeHarness.WaitUntilAsync(() => search.Results.Count > 0, timeoutMs: 10000);
        search.Results.First(r => r.Type == SearchResultType.File).Download();

        var transfer = await transferTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestNodeHarness.WaitUntilAsync(
            () => transfer.Status == FileTransferStatus.Error,
            timeoutMs: 10000,
            timeoutMessage: $"Expected transfer to fail when AllowUploading=false, got {transfer.Status}.");
        Assert.Contains("Uploading is disabled", transfer.StatusDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileSystemSearchHandlesMalformedDeepQueriesAndCaseInsensitiveInfoHash()
    {
        using var node = new TestNodeHarness("SearchNode", networkName: "SearchNet");
        var samplePath = Path.Combine(node.SharedDir, "report-2026.txt");
        await File.WriteAllTextAsync(samplePath, "Meshwork SQLite query safety test content.");

        node.Settings.LastShareScan = DateTime.MinValue;
        node.Core.RescanSharedDirectories();
        await TestNodeHarness.WaitUntilAsync(
            () => !node.Core.ShareHasher.Going &&
                  node.Core.FileSystem.GetFile("/local/Shared/report-2026.txt") is LocalFile lf &&
                  !string.IsNullOrEmpty(lf.InfoHash) &&
                  lf.Pieces != null && lf.Pieces.Length > 0,
            timeoutMs: 10000);

        var indexed = (LocalFile)node.Core.FileSystem.GetFile("/local/Shared/report-2026.txt");

        // Empty/whitespace queries return empty cleanly
        var emptyResult = node.Core.FileSystem.SearchFiles("   ");
        Assert.Empty(emptyResult.Files);

        // Deeply nested parentheses (> MaxParenDepth = 32) must not stack overflow (safely capped or rejected)
        var deepQuery = new string('(', 500) + "report" + new string(')', 500);
        var parsedDeep = FileSearchQueryParser.Parse(deepQuery);
        Assert.NotNull(parsedDeep);

        // SearchFiles safely rejects >512-char queries without crashing, and caps >MaxParenDepth within the limit
        var deepResult = node.Core.FileSystem.SearchFiles(deepQuery);
        Assert.NotNull(deepResult.Files);

        var deepWithinLimit = new string('(', 100) + "report" + new string(')', 100);
        var deepWithinLimitResult = node.Core.FileSystem.SearchFiles(deepWithinLimit);
        Assert.Single(deepWithinLimitResult.Files);
        Assert.Equal("report-2026.txt", deepWithinLimitResult.Files[0].Name);

        // Case-insensitive infohash: lookup matches both uppercase and lowercase hex
        var lowerMatch = node.Core.FileSystem.SearchFiles($"infohash:{indexed.InfoHash.ToLowerInvariant()}");
        var upperMatch = node.Core.FileSystem.SearchFiles($"infohash:{indexed.InfoHash.ToUpperInvariant()}");
        Assert.Single(lowerMatch.Files);
        Assert.Single(upperMatch.Files);
        Assert.Equal("report-2026.txt", lowerMatch.Files[0].Name);

        // Boolean operators, field filters, size comparisons, negation, and SQL injection safety
        Assert.Single(node.Core.FileSystem.SearchFiles("type:file size:>10 report").Files);
        Assert.Empty(node.Core.FileSystem.SearchFiles("type:file size:>10000 report").Files);
        Assert.Empty(node.Core.FileSystem.SearchFiles("report -2026").Files);
        Assert.Single(node.Core.FileSystem.SearchFiles("nonexistent OR \"report-2026\"").Files);
        Assert.Empty(node.Core.FileSystem.SearchFiles("' OR 1=1 --").Files);
    }

    [Fact]
    public void StunClientParsesXorMappedAndLegacyMappedAddresses()
    {
        var req = StunClient.BuildBindingRequest(out var txId);
        Assert.Equal(20, req.Length);
        Assert.Equal(12, txId.Length);

        // Build RFC 5389 Binding Success Response with XOR-MAPPED-ADDRESS for 203.0.113.42
        var expectedIpv4 = IPAddress.Parse("203.0.113.42");
        var respXor = new byte[20 + 12];
        BinaryPrimitives.WriteUInt16BigEndian(respXor.AsSpan(0, 2), 0x0101); // Binding Success
        BinaryPrimitives.WriteUInt16BigEndian(respXor.AsSpan(2, 2), 12);     // Attr length
        BinaryPrimitives.WriteUInt32BigEndian(respXor.AsSpan(4, 4), 0x2112A442);
        txId.CopyTo(respXor, 8);
        BinaryPrimitives.WriteUInt16BigEndian(respXor.AsSpan(20, 2), 0x0020); // XOR-MAPPED-ADDRESS
        BinaryPrimitives.WriteUInt16BigEndian(respXor.AsSpan(22, 2), 8);
        respXor[25] = 0x01; // IPv4
        var rawIp = expectedIpv4.GetAddressBytes();
        for (int i = 0; i < 4; i++) {
            respXor[28 + i] = (byte)(rawIp[i] ^ respXor[4 + i]);
        }

        Assert.Equal(expectedIpv4, StunClient.ParseBindingResponse(respXor, txId));

        // Mismatched transaction ID must be rejected
        var wrongTx = new byte[12];
        wrongTx[0] = (byte)(txId[0] ^ 0xFF);
        Assert.Null(StunClient.ParseBindingResponse(respXor, wrongTx));

        // Legacy MAPPED-ADDRESS (0x0001) fallback
        var expectedLegacy = IPAddress.Parse("198.51.100.7");
        var respLegacy = new byte[20 + 12];
        BinaryPrimitives.WriteUInt16BigEndian(respLegacy.AsSpan(0, 2), 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(respLegacy.AsSpan(2, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(respLegacy.AsSpan(4, 4), 0x2112A442);
        txId.CopyTo(respLegacy, 8);
        BinaryPrimitives.WriteUInt16BigEndian(respLegacy.AsSpan(20, 2), 0x0001); // MAPPED-ADDRESS
        BinaryPrimitives.WriteUInt16BigEndian(respLegacy.AsSpan(22, 2), 8);
        respLegacy[25] = 0x01;
        expectedLegacy.GetAddressBytes().CopyTo(respLegacy, 28);

        Assert.Equal(expectedLegacy, StunClient.ParseBindingResponse(respLegacy, txId));

        // IPv6 XOR-MAPPED-ADDRESS
        var expectedIpv6 = IPAddress.Parse("2001:db8::1");
        var respV6 = new byte[20 + 24];
        BinaryPrimitives.WriteUInt16BigEndian(respV6.AsSpan(0, 2), 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(respV6.AsSpan(2, 2), 24);
        BinaryPrimitives.WriteUInt32BigEndian(respV6.AsSpan(4, 4), 0x2112A442);
        txId.CopyTo(respV6, 8);
        BinaryPrimitives.WriteUInt16BigEndian(respV6.AsSpan(20, 2), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(respV6.AsSpan(22, 2), 20);
        respV6[25] = 0x02; // IPv6
        var rawV6 = expectedIpv6.GetAddressBytes();
        for (int i = 0; i < 16; i++) {
            respV6[28 + i] = (byte)(rawV6[i] ^ respV6[4 + i]);
        }

        Assert.Equal(expectedIpv6, StunClient.ParseBindingResponse(respV6, txId));
    }

    [Fact]
    public async Task ShareWatcherStartsAndStopsCleanlyWithoutDeadlock()
    {
        using var node = new TestNodeHarness("WatchNode", networkName: "WatchNet");
        var watcher = new ShareWatcher(node.Core);
        watcher.Start();
        await Task.Delay(100);

        var stopTask = Task.Run(() => watcher.Stop());
        var completed = await Task.WhenAny(stopTask, Task.Delay(3000));
        Assert.Same(stopTask, completed);
        await stopTask;
    }

    [Fact]
    public void ConsoleClientSettingsReadSettingsPreservesDataPathAndOs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "meshwork-console-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsPath = Path.Combine(tempDir, "daemon.json");
            var created = new ConsoleSettings
            {
                FileName = settingsPath,
                NickName = "DaemonNode",
                PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64()
            };
            created.Networks.Add(new NetworkInfo { NetworkName = "DaemonNet" });
            created.SaveSettings();

            var loaded = ConsoleSettings.ReadSettings(settingsPath);
            Assert.Equal(Path.GetFullPath(tempDir), loaded.DataPath);
            Assert.Equal("DaemonNode", loaded.NickName);
            Assert.False(string.IsNullOrWhiteSpace(loaded.OperatingSystem));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
