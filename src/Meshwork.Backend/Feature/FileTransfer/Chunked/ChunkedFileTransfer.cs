using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileIndexing;

namespace Meshwork.Backend.Feature.FileTransfer.Chunked
{
    internal class ChunkedFileTransfer : FileTransferBase
    {
        private const int MaxPieceRetries = 3;

        private readonly Core.Core core;
        private readonly object syncLock = new object();
        private readonly HashSet<int> receivedPieces = new HashSet<int>();
        private readonly HashSet<int> inFlightPieces = new HashSet<int>();
        private readonly HashSet<int> uploadedPieces = new HashSet<int>();
        private readonly Dictionary<int, int> pieceRetryCounts = new Dictionary<int, int>();
        private readonly DateTime startedAt = DateTime.UtcNow;

        private FileTransferStatus status = FileTransferStatus.Queued;
        private ulong bytesDownloaded;
        private ulong bytesUploaded;
        private int uploadSpeedLimit;
        private int downloadSpeedLimit;
        private string tempFilePath;
        private string completedFilePath;
        private bool startCalled;
        private bool tempFileInitialized;

        public ChunkedFileTransfer(Core.Core core, IFile file)
        {
            this.core = core;
            this.file = file;
        }

        internal void SetTransferId(string transferId)
        {
            if (!string.IsNullOrWhiteSpace(transferId)) {
                id = transferId;
            }
        }

        public override string CompletedFilePath => completedFilePath;

        public override FileTransferDirection Direction =>
            file is LocalFile ? FileTransferDirection.Upload : FileTransferDirection.Download;

        public override FileTransferStatus Status => status;

        public override double Progress {
            get {
                if (status == FileTransferStatus.Completed) {
                    return 100.0;
                }
                if (file is LocalFile) {
                    if (file.Size == 0) return status == FileTransferStatus.Completed ? 100.0 : 0.0;
                    return Math.Min(100.0, bytesUploaded * 100.0 / Math.Max(1, file.Size));
                }
                if (file.Size == 0) {
                    return status == FileTransferStatus.Completed ? 100.0 : 0.0;
                }
                return Math.Min(100.0, bytesDownloaded * 100.0 / Math.Max(1, file.Size));
            }
        }

        public override ulong TotalDownloadSpeed {
            get {
                var elapsed = Math.Max(1.0, (DateTime.UtcNow - startedAt).TotalSeconds);
                return (ulong)(bytesDownloaded / elapsed);
            }
        }

        public override ulong TotalUploadSpeed {
            get {
                var elapsed = Math.Max(1.0, (DateTime.UtcNow - startedAt).TotalSeconds);
                return (ulong)(bytesUploaded / elapsed);
            }
        }

        public override ulong BytesDownloaded => bytesDownloaded;
        public override ulong BytesUploaded => bytesUploaded;

        public override int UploadSpeedLimit {
            get => uploadSpeedLimit;
            set => uploadSpeedLimit = value;
        }

        public override int DownloadSpeedLimit {
            get => downloadSpeedLimit;
            set => downloadSpeedLimit = value;
        }

        public override void AddPeer(Network network, Node node)
        {
            lock (syncLock) {
                if (peers.Any(p => p.Node.NodeID == node.NodeID && p.Network == network)) {
                    return;
                }
                peers.Add(new ChunkedFileTransferPeer(network, node));
            }
        }

        public override void Start()
        {
            lock (syncLock) {
                startCalled = true;
                if (status == FileTransferStatus.Completed || status == FileTransferStatus.Canceled) {
                    return;
                }

                if (file is LocalFile localFile) {
                    if (status == FileTransferStatus.Transfering) {
                        return;
                    }
                    if (localFile.Pieces == null || localFile.Pieces.Length == 0) {
                        status = FileTransferStatus.Hashing;
                        core.ShareHasher.HashFile(localFile, _ => DetailsReceived());
                    } else {
                        DetailsReceived();
                    }
                } else if (file is RemoteFile remoteFile) {
                    var alreadyActive = status == FileTransferStatus.Transfering || status == FileTransferStatus.Paused;
                    if (!alreadyActive) {
                        status = FileTransferStatus.WaitingForInfo;
                    }

                    foreach (ChunkedFileTransferPeer peer in peers.ToArray()) {
                        if (peer.Node.NodeID != core.MyNodeID && peer.Status == FileTransferPeerStatus.Queued) {
                            peer.SetState(FileTransferPeerStatus.Connecting);
                            peer.Network.SendRoutedMessage(
                                peer.Network.MessageBuilder.CreateRequestFileMessage(peer.Node, this));
                        }
                    }

                    if (!alreadyActive && remoteFile.Pieces != null && remoteFile.Pieces.Length > 0) {
                        DetailsReceived();
                    }
                }
            }
        }

        public override void DetailsReceived()
        {
            lock (syncLock) {
                if (!startCalled || status == FileTransferStatus.Canceled || status == FileTransferStatus.Completed) {
                    return;
                }

                if (file is LocalFile localFile) {
                    foreach (ChunkedFileTransferPeer peer in peers.ToArray()) {
                        peer.SetState(localFile.Size == 0 ? FileTransferPeerStatus.Completed : FileTransferPeerStatus.Transfering);
                        peer.Network.SendFileDetails(peer.Node, localFile);
                    }
                    status = localFile.Size == 0 ? FileTransferStatus.Completed : FileTransferStatus.Transfering;
                    return;
                }

                if (file is RemoteFile remoteFile) {
                    if (remoteFile.Size < 0) {
                        FailTransferLocked("Invalid negative remote file size.");
                        return;
                    }

                    var completedDir = string.IsNullOrWhiteSpace(core.Settings.CompletedDownloadDir)
                        ? Path.Combine(core.Settings.DataPath ?? Path.GetTempPath(), "Downloads")
                        : core.Settings.CompletedDownloadDir;
                    var incompleteDir = string.IsNullOrWhiteSpace(core.Settings.IncompleteDownloadDir)
                        ? Path.Combine(core.Settings.DataPath ?? Path.GetTempPath(), "Incomplete")
                        : core.Settings.IncompleteDownloadDir;

                    Directory.CreateDirectory(completedDir);
                    Directory.CreateDirectory(incompleteDir);

                    var safeName = Path.GetFileName(remoteFile.Name);
                    if (string.IsNullOrWhiteSpace(safeName) || safeName == "." || safeName == "..") {
                        FailTransferLocked("Invalid remote file name.");
                        return;
                    }

                    completedFilePath ??= Path.Combine(completedDir, safeName);
                    tempFilePath ??= Path.Combine(incompleteDir, $"{Id}_{safeName}.part");

                    if (remoteFile.Size == 0) {
                        var emptyHash = Common.Utils.SHA256Str(Array.Empty<byte>());
                        if (!string.IsNullOrEmpty(remoteFile.InfoHash) &&
                            !string.Equals(emptyHash, remoteFile.InfoHash, StringComparison.OrdinalIgnoreCase)) {
                            FailTransferLocked("Zero-byte file InfoHash mismatch.");
                            return;
                        }
                        System.IO.File.WriteAllBytes(completedFilePath, Array.Empty<byte>());
                        status = FileTransferStatus.Completed;
                        foreach (ChunkedFileTransferPeer peer in peers.ToArray()) {
                            peer.SetState(FileTransferPeerStatus.Completed, 100.0);
                        }
                        return;
                    }

                    if (remoteFile.Pieces == null || remoteFile.Pieces.Length == 0) {
                        FailTransferLocked("Remote file metadata is missing piece hashes.");
                        return;
                    }

                    var pieceLen = remoteFile.PieceLength > 0 ? remoteFile.PieceLength : ShareHasher.DefaultPieceLength;
                    var expectedPieceCount = (remoteFile.Size + pieceLen - 1) / pieceLen;
                    if (expectedPieceCount != remoteFile.Pieces.Length) {
                        FailTransferLocked($"Piece count mismatch (expected {expectedPieceCount}, got {remoteFile.Pieces.Length}).");
                        return;
                    }

                    if (!tempFileInitialized) {
                        using (var fs = new FileStream(tempFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) {
                            if (fs.Length != remoteFile.Size) {
                                fs.SetLength(remoteFile.Size);
                            }
                        }
                        tempFileInitialized = true;
                    }

                    if (status != FileTransferStatus.Paused) {
                        status = FileTransferStatus.Transfering;
                        RequestNextChunkLocked(remoteFile);
                    }
                }
            }
        }

        internal void HandleChunkData(Network network, Node sender, FileChunkDataInfo chunkInfo)
        {
            lock (syncLock) {
                if (status == FileTransferStatus.Canceled || status == FileTransferStatus.Completed || status == FileTransferStatus.Error) {
                    return;
                }
                if (!(file is RemoteFile remoteFile) || !tempFileInitialized) {
                    return;
                }
                if (remoteFile.Pieces == null || chunkInfo.PieceIndex < 0 || chunkInfo.PieceIndex >= remoteFile.Pieces.Length) {
                    return;
                }

                inFlightPieces.Remove(chunkInfo.PieceIndex);

                if (receivedPieces.Contains(chunkInfo.PieceIndex)) {
                    return;
                }

                var pieceLen = remoteFile.PieceLength > 0 ? remoteFile.PieceLength : ShareHasher.DefaultPieceLength;
                var offset = (long)chunkInfo.PieceIndex * pieceLen;
                var expectedLen = (int)Math.Min(pieceLen, remoteFile.Size - offset);
                var data = chunkInfo.Data ?? Array.Empty<byte>();
                if (offset < 0 || offset + expectedLen > remoteFile.Size || data.Length != expectedLen) {
                    HandleBadPieceLocked(remoteFile, chunkInfo.PieceIndex, $"Invalid chunk length on piece {chunkInfo.PieceIndex} (expected {expectedLen}, got {data.Length}).");
                    return;
                }

                var actualHash = Common.Utils.SHA256Str(data);
                var expectedHash = remoteFile.Pieces[chunkInfo.PieceIndex];
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase)) {
                    HandleBadPieceLocked(remoteFile, chunkInfo.PieceIndex, $"Hash mismatch on piece {chunkInfo.PieceIndex}.");
                    return;
                }

                using (var fs = new FileStream(tempFilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) {
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.Write(data, 0, data.Length);
                }

                receivedPieces.Add(chunkInfo.PieceIndex);
                bytesDownloaded += (ulong)data.Length;

                var peer = peers.OfType<ChunkedFileTransferPeer>().FirstOrDefault(p => p.Node.NodeID == sender.NodeID);
                peer?.SetState(FileTransferPeerStatus.Transfering, Progress, TotalDownloadSpeed, 0);

                if (receivedPieces.Count >= remoteFile.Pieces.Length) {
                    // Verify full-file SHA-256 InfoHash before promoting temp file
                    if (!string.IsNullOrEmpty(remoteFile.InfoHash)) {
                        using var verifyStream = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        var fullHash = Convert.ToHexString(SHA256.HashData(verifyStream));
                        if (!string.Equals(fullHash, remoteFile.InfoHash, StringComparison.OrdinalIgnoreCase)) {
                            FailTransferLocked("Full-file SHA-256 InfoHash verification failed.");
                            return;
                        }
                    }

                    var finalPath = ResolveNonClobberingPath(completedFilePath);
                    completedFilePath = finalPath;
                    System.IO.File.Move(tempFilePath, completedFilePath);
                    status = FileTransferStatus.Completed;
                    peer?.SetState(FileTransferPeerStatus.Completed, 100.0);
                    LoggingService.LogInfo("Completed verified download of {0} ({1} bytes)", remoteFile.Name, remoteFile.Size);
                    return;
                }

                if (status == FileTransferStatus.Transfering) {
                    ScheduleNextChunkLocked(remoteFile, data.Length);
                }
            }
        }

        private void HandleBadPieceLocked(RemoteFile remoteFile, int pieceIndex, string reason)
        {
            pieceRetryCounts.TryGetValue(pieceIndex, out var attempts);
            attempts++;
            pieceRetryCounts[pieceIndex] = attempts;
            LoggingService.LogWarning("Transfer {0}: {1} (attempt {2}/{3})", Id, reason, attempts, MaxPieceRetries);

            if (attempts >= MaxPieceRetries || peers.Count == 0) {
                FailTransferLocked(reason);
                return;
            }

            if (status == FileTransferStatus.Transfering) {
                RequestPieceFromPeerLocked(remoteFile, pieceIndex, attempts);
            }
        }

        private void FailTransferLocked(string detail)
        {
            statusDetail = detail;
            status = FileTransferStatus.Error;
            inFlightPieces.Clear();
            DeleteTempFileSafe();
            LoggingService.LogError("Transfer {0} failed: {1}", Id, detail);
        }

        private void DeleteTempFileSafe()
        {
            if (!string.IsNullOrEmpty(tempFilePath) && System.IO.File.Exists(tempFilePath)) {
                try { System.IO.File.Delete(tempFilePath); } catch { }
            }
        }

        private static string ResolveNonClobberingPath(string targetPath)
        {
            if (!System.IO.File.Exists(targetPath)) {
                return targetPath;
            }
            var dir = Path.GetDirectoryName(targetPath) ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(targetPath);
            var ext = Path.GetExtension(targetPath);
            for (var i = 1; i < 10_000; i++) {
                var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
                if (!System.IO.File.Exists(candidate)) {
                    return candidate;
                }
            }
            return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
        }

        internal void RecordUploadedBytes(Node receiver, int pieceIndex, int count)
        {
            lock (syncLock) {
                if (!uploadedPieces.Add(pieceIndex)) {
                    return;
                }
                bytesUploaded += (ulong)count;
                var peer = peers.OfType<ChunkedFileTransferPeer>().FirstOrDefault(p => p.Node.NodeID == receiver.NodeID);
                if (bytesUploaded >= (ulong)file.Size) {
                    status = FileTransferStatus.Completed;
                    peer?.SetState(FileTransferPeerStatus.Completed, 100.0, 0, TotalUploadSpeed);
                } else {
                    peer?.SetState(FileTransferPeerStatus.Transfering, Progress, 0, TotalUploadSpeed);
                }
            }
        }

        private int GetEffectiveDownloadLimitBytesPerSec()
        {
            var globalLimit = core.FileTransferManager?.Provider?.GlobalDownloadSpeedLimit ?? 0;
            if (downloadSpeedLimit > 0 && globalLimit > 0) {
                return Math.Min(downloadSpeedLimit, globalLimit);
            }
            return downloadSpeedLimit > 0 ? downloadSpeedLimit : globalLimit;
        }

        private void ScheduleNextChunkLocked(RemoteFile remoteFile, int lastChunkBytes)
        {
            var limitBps = GetEffectiveDownloadLimitBytesPerSec();
            if (limitBps > 0 && lastChunkBytes > 0) {
                var delayMs = (int)Math.Clamp((lastChunkBytes * 1000.0) / limitBps, 5, 2000);
                _ = System.Threading.Tasks.Task.Run(async () => {
                    await System.Threading.Tasks.Task.Delay(delayMs).ConfigureAwait(false);
                    lock (syncLock) {
                        if (status == FileTransferStatus.Transfering) {
                            RequestNextChunkLocked(remoteFile);
                        }
                    }
                });
                return;
            }
            RequestNextChunkLocked(remoteFile);
        }

        private void RequestNextChunkLocked(RemoteFile remoteFile)
        {
            if (peers.Count == 0) {
                status = FileTransferStatus.NoPeers;
                return;
            }

            // Swarm across up to 4 peers concurrently when multiple peers hold the same file
            var maxInFlight = Math.Min(Math.Max(1, peers.Count), 4);
            if (GetEffectiveDownloadLimitBytesPerSec() > 0) {
                maxInFlight = 1;
            }

            for (var i = 0; i < remoteFile.Pieces.Length && inFlightPieces.Count < maxInFlight; i++) {
                if (!receivedPieces.Contains(i) && !inFlightPieces.Contains(i)) {
                    RequestPieceFromPeerLocked(remoteFile, i, 0);
                }
            }
        }

        private void RequestPieceFromPeerLocked(RemoteFile remoteFile, int pieceIndex, int retryOffset)
        {
            inFlightPieces.Add(pieceIndex);
            var peer = (ChunkedFileTransferPeer)peers[(pieceIndex + retryOffset) % peers.Count];
            peer.SetState(FileTransferPeerStatus.Transfering);
            peer.Network.SendRoutedMessage(
                peer.Network.MessageBuilder.CreateRequestFileChunkMessage(
                    peer.Node, remoteFile.RemoteFullPath, Id, pieceIndex));
        }

        public override void Cancel()
        {
            lock (syncLock) {
                status = FileTransferStatus.Canceled;
                inFlightPieces.Clear();
                DeleteTempFileSafe();
            }
        }

        public override void Pause()
        {
            lock (syncLock) {
                if (status == FileTransferStatus.Transfering) {
                    status = FileTransferStatus.Paused;
                }
            }
        }

        public override void Resume()
        {
            lock (syncLock) {
                if (status == FileTransferStatus.Paused) {
                    status = FileTransferStatus.Transfering;
                    if (file is RemoteFile remoteFile && tempFileInitialized) {
                        RequestNextChunkLocked(remoteFile);
                    }
                }
            }
        }

        public override void ErrorReceived(Node node, FileTransferError error)
        {
            lock (syncLock) {
                FailTransferLocked(error?.Message ?? "Transfer error");
            }
        }
    }
}
