using System;
using System.IO;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileIndexing;

namespace Meshwork.Backend.Feature.FileTransfer.Chunked
{
    internal class ChunkedFileTransferProvider : IFileTransferProvider
    {
        private readonly Core.Core core;

        public ChunkedFileTransferProvider(Core.Core core)
        {
            this.core = core;
        }

        public int GlobalUploadSpeedLimit { get; set; }
        public int GlobalDownloadSpeedLimit { get; set; }

        public IFileTransfer CreateFileTransfer(IFile file)
        {
            return new ChunkedFileTransfer(core, file);
        }

        public void HandleChunkRequest(Network network, Node requester, RequestFileChunkInfo info)
        {
            if (!network.AllowUploading) {
                network.SendNonCriticalError(requester, new ChunkTransferError("Uploading is disabled.", info.TransferId));
                return;
            }

            if (core.FileTransferManager.GetTransferById(info.TransferId) is ChunkedFileTransfer existingTransfer) {
                if (existingTransfer.Status == FileTransferStatus.Canceled || existingTransfer.Status == FileTransferStatus.Paused) {
                    network.SendNonCriticalError(requester, new ChunkTransferError($"Transfer is {existingTransfer.Status}.", info.TransferId));
                    return;
                }
            }

            var localPath = PathUtil.Join("/local", info.FullPath);
            if (!(core.FileSystem.GetFile(localPath) is LocalFile localFile) || !File.Exists(localFile.LocalPath)) {
                network.SendNonCriticalError(requester, new FileNotFoundError(info.FullPath, info.TransferId));
                return;
            }

            var pieceLength = localFile.PieceLength > 0 ? localFile.PieceLength : ShareHasher.DefaultPieceLength;
            var offset = (long)info.PieceIndex * pieceLength;
            if (info.PieceIndex < 0 || offset < 0 || offset >= localFile.Size) {
                network.SendNonCriticalError(requester, new FileNotFoundError(info.FullPath, info.TransferId));
                return;
            }

            var toRead = (int)Math.Min(pieceLength, localFile.Size - offset);
            var buffer = new byte[toRead];
            int read = 0;
            using (var fs = new FileStream(localFile.LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                if (offset + toRead > fs.Length) {
                    network.SendNonCriticalError(requester, new ChunkTransferError("Shared file changed on disk; please rescan.", info.TransferId));
                    return;
                }
                fs.Seek(offset, SeekOrigin.Begin);
                while (read < toRead) {
                    var n = fs.Read(buffer, read, toRead - read);
                    if (n == 0) break;
                    read += n;
                }
            }

            if (read != toRead) {
                network.SendNonCriticalError(requester, new ChunkTransferError("Shared file truncated during read.", info.TransferId));
                return;
            }

            network.SendRoutedMessage(
                network.MessageBuilder.CreateFileChunkDataMessage(requester, info.TransferId, info.PieceIndex, buffer));

            if (core.FileTransferManager.GetTransferById(info.TransferId) is ChunkedFileTransfer transfer) {
                transfer.RecordUploadedBytes(requester, info.PieceIndex, buffer.Length);
            }
        }

        public void HandleChunkData(Network network, Node sender, FileChunkDataInfo info)
        {
            if (core.FileTransferManager.GetTransferById(info.TransferId) is ChunkedFileTransfer transfer) {
                transfer.HandleChunkData(network, sender, info);
            }
        }
    }
}
