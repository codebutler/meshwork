using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileIndexing;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;
using Meshwork.Backend.Feature.FileTransfer.Chunked;
using Meshwork.Library.Hyena.Query;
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
        var parsedDeep = UserQueryParser.Parse(deepQuery, new QueryFieldSet());
        Assert.NotNull(parsedDeep);

        // SearchFiles gracefully handles deeply nested queries without crashing
        var deepResult = node.Core.FileSystem.SearchFiles(deepQuery);
        Assert.NotNull(deepResult.Files);

        // Case-insensitive infohash: lookup matches both uppercase and lowercase hex
        var lowerMatch = node.Core.FileSystem.SearchFiles($"infohash:{indexed.InfoHash.ToLowerInvariant()}");
        var upperMatch = node.Core.FileSystem.SearchFiles($"infohash:{indexed.InfoHash.ToUpperInvariant()}");
        Assert.Single(lowerMatch.Files);
        Assert.Single(upperMatch.Files);
        Assert.Equal("report-2026.txt", lowerMatch.Files[0].Name);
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
