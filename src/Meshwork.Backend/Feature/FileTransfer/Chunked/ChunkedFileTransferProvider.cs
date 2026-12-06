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
            var localPath = PathUtil.Join("/local", info.FullPath);
            if (!(core.FileSystem.GetFile(localPath) is LocalFile localFile) || !File.Exists(localFile.LocalPath)) {
                network.SendNonCriticalError(requester, new FileNotFoundError(info.FullPath, info.TransferId));
                return;
            }

            var pieceLength = localFile.PieceLength > 0 ? localFile.PieceLength : ShareHasher.DefaultPieceLength;
            var offset = (long)info.PieceIndex * pieceLength;
            if (offset < 0 || offset >= localFile.Size) {
                network.SendNonCriticalError(requester, new FileNotFoundError(info.FullPath, info.TransferId));
                return;
            }

            var toRead = (int)Math.Min(pieceLength, localFile.Size - offset);
            var buffer = new byte[toRead];
            using (var fs = new FileStream(localFile.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                fs.Seek(offset, SeekOrigin.Begin);
                var read = 0;
                while (read < toRead) {
                    var n = fs.Read(buffer, read, toRead - read);
                    if (n == 0) break;
                    read += n;
                }
            }

            network.SendRoutedMessage(
                network.MessageBuilder.CreateFileChunkDataMessage(requester, info.TransferId, info.PieceIndex, buffer));

            if (core.FileTransferManager.GetTransferById(info.TransferId) is ChunkedFileTransfer transfer) {
                transfer.RecordUploadedBytes(requester, buffer.Length);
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
