using Meshwork.Backend.Core;

namespace Meshwork.Backend.Feature.FileTransfer.Chunked
{
    internal class ChunkedFileTransferPeer : FileTransferPeerBase
    {
        private FileTransferPeerStatus status = FileTransferPeerStatus.Queued;
        private string statusDetail = string.Empty;
        private double progress;
        private ulong uploadSpeed;
        private ulong downloadSpeed;

        public ChunkedFileTransferPeer(Network network, Node node)
        {
            this.network = network;
            this.node = node;
        }

        public override ulong UploadSpeed => uploadSpeed;
        public override ulong DownloadSpeed => downloadSpeed;
        public override FileTransferPeerStatus Status => status;
        public override string StatusDetail => statusDetail;
        public override double Progress => progress;

        internal void SetState(FileTransferPeerStatus newStatus, double newProgress = -1, ulong dlSpeed = 0, ulong ulSpeed = 0, string detail = null)
        {
            status = newStatus;
            if (newProgress >= 0) {
                progress = newProgress;
            }
            downloadSpeed = dlSpeed;
            uploadSpeed = ulSpeed;
            if (detail != null) {
                statusDetail = detail;
            }
        }
    }
}
