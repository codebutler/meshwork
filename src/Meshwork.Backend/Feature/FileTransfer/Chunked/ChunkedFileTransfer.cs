using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileIndexing;

namespace Meshwork.Backend.Feature.FileTransfer.Chunked
{
    internal class ChunkedFileTransfer : FileTransferBase
    {
        private readonly Core.Core core;
        private readonly object syncLock = new object();
        private readonly HashSet<int> receivedPieces = new HashSet<int>();
        private readonly DateTime startedAt = DateTime.UtcNow;

        private FileTransferStatus status = FileTransferStatus.Queued;
        private ulong bytesDownloaded;
        private ulong bytesUploaded;
        private int uploadSpeedLimit;
        private int downloadSpeedLimit;
        private string tempFilePath;
        private string completedFilePath;
        private bool startCalled;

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

        public string CompletedFilePath => completedFilePath;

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
                if (status == FileTransferStatus.Completed) {
                    return;
                }

                if (file is LocalFile localFile) {
                    if (localFile.Pieces == null || localFile.Pieces.Length == 0) {
                        status = FileTransferStatus.Hashing;
                        core.ShareHasher.HashFile(localFile, _ => DetailsReceived());
                    } else {
                        DetailsReceived();
                    }
                } else if (file is RemoteFile remoteFile) {
                    status = FileTransferStatus.WaitingForInfo;
                    foreach (ChunkedFileTransferPeer peer in peers.ToArray()) {
                        if (peer.Node.NodeID != core.MyNodeID) {
                            peer.SetState(FileTransferPeerStatus.Connecting);
                            peer.Network.SendRoutedMessage(
                                peer.Network.MessageBuilder.CreateRequestFileMessage(peer.Node, this));
                        }
                    }

                    if (remoteFile.Pieces != null && remoteFile.Pieces.Length > 0) {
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
                    status = FileTransferStatus.Transfering;
                    foreach (ChunkedFileTransferPeer peer in peers.ToArray()) {
                        peer.SetState(FileTransferPeerStatus.Transfering);
                        peer.Network.SendFileDetails(peer.Node, localFile);
                    }
                    return;
                }

                if (file is RemoteFile remoteFile) {
                    var completedDir = string.IsNullOrWhiteSpace(core.Settings.CompletedDownloadDir)
                        ? Path.Combine(core.Settings.DataPath ?? Path.GetTempPath(), "Downloads")
                        : core.Settings.CompletedDownloadDir;
                    var incompleteDir = string.IsNullOrWhiteSpace(core.Settings.IncompleteDownloadDir)
                        ? Path.Combine(core.Settings.DataPath ?? Path.GetTempPath(), "Incomplete")
                        : core.Settings.IncompleteDownloadDir;

                    Directory.CreateDirectory(completedDir);
                    Directory.CreateDirectory(incompleteDir);

                    var safeName = Path.GetFileName(remoteFile.Name);
                    completedFilePath = Path.Combine(completedDir, safeName);
                    tempFilePath = Path.Combine(incompleteDir, $"{Id}_{safeName}.part");

                    if (remoteFile.Size == 0 || remoteFile.Pieces == null || remoteFile.Pieces.Length == 0) {
                        System.IO.File.WriteAllBytes(completedFilePath, Array.Empty<byte>());
                        status = FileTransferStatus.Completed;
                        foreach (ChunkedFileTransferPeer peer in peers.ToArray()) {
                            peer.SetState(FileTransferPeerStatus.Completed, 100.0);
                        }
                        return;
                    }

                    using (var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) {
                        fs.SetLength(remoteFile.Size);
                    }

                    status = FileTransferStatus.Transfering;
                    RequestNextChunkLocked(remoteFile);
                }
            }
        }

        internal void HandleChunkData(Network network, Node sender, FileChunkDataInfo chunkInfo)
        {
            lock (syncLock) {
                if (status == FileTransferStatus.Canceled || status == FileTransferStatus.Completed) {
                    return;
                }
                if (!(file is RemoteFile remoteFile)) {
                    return;
                }
                if (remoteFile.Pieces == null || chunkInfo.PieceIndex < 0 || chunkInfo.PieceIndex >= remoteFile.Pieces.Length) {
                    return;
                }
                if (receivedPieces.Contains(chunkInfo.PieceIndex)) {
                    return;
                }

                var actualHash = Common.Utils.SHA256Str(chunkInfo.Data ?? Array.Empty<byte>());
                var expectedHash = remoteFile.Pieces[chunkInfo.PieceIndex];
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase)) {
                    statusDetail = $"Hash mismatch on piece {chunkInfo.PieceIndex}";
                    status = FileTransferStatus.Error;
                    LoggingService.LogError("Chunk hash mismatch on transfer {0} piece {1}", Id, chunkInfo.PieceIndex);
                    return;
                }

                var pieceLen = remoteFile.PieceLength > 0 ? remoteFile.PieceLength : ShareHasher.DefaultPieceLength;
                var offset = (long)chunkInfo.PieceIndex * pieceLen;
                using (var fs = new FileStream(tempFilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) {
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.Write(chunkInfo.Data, 0, chunkInfo.Data.Length);
                }

                receivedPieces.Add(chunkInfo.PieceIndex);
                bytesDownloaded += (ulong)chunkInfo.Data.Length;

                var peer = peers.OfType<ChunkedFileTransferPeer>().FirstOrDefault(p => p.Node.NodeID == sender.NodeID);
                peer?.SetState(FileTransferPeerStatus.Transfering, Progress, TotalDownloadSpeed, 0);

                if (receivedPieces.Count >= remoteFile.Pieces.Length) {
                    if (System.IO.File.Exists(completedFilePath)) {
                        System.IO.File.Delete(completedFilePath);
                    }
                    System.IO.File.Move(tempFilePath, completedFilePath);
                    status = FileTransferStatus.Completed;
                    peer?.SetState(FileTransferPeerStatus.Completed, 100.0);
                    LoggingService.LogInfo("Completed verified download of {0} ({1} bytes)", remoteFile.Name, remoteFile.Size);
                    return;
                }

                if (status == FileTransferStatus.Transfering) {
                    RequestNextChunkLocked(remoteFile);
                }
            }
        }

        internal void RecordUploadedBytes(Node receiver, int count)
        {
            lock (syncLock) {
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

        private void RequestNextChunkLocked(RemoteFile remoteFile)
        {
            if (peers.Count == 0) {
                status = FileTransferStatus.NoPeers;
                return;
            }

            for (var i = 0; i < remoteFile.Pieces.Length; i++) {
                if (!receivedPieces.Contains(i)) {
                    var peer = (ChunkedFileTransferPeer)peers[i % peers.Count];
                    peer.SetState(FileTransferPeerStatus.Transfering);
                    peer.Network.SendRoutedMessage(
                        peer.Network.MessageBuilder.CreateRequestFileChunkMessage(
                            peer.Node, remoteFile.RemoteFullPath, Id, i));
                    return;
                }
            }
        }

        public override void Cancel()
        {
            lock (syncLock) {
                status = FileTransferStatus.Canceled;
                if (!string.IsNullOrEmpty(tempFilePath) && System.IO.File.Exists(tempFilePath)) {
                    try { System.IO.File.Delete(tempFilePath); } catch { }
                }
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
                    if (file is RemoteFile remoteFile) {
                        RequestNextChunkLocked(remoteFile);
                    }
                }
            }
        }

        public override void ErrorReceived(Node node, FileTransferError error)
        {
            lock (syncLock) {
                statusDetail = error?.Message ?? "Transfer error";
                status = FileTransferStatus.Error;
            }
        }
    }
}
