//
// FileTransferManager.cs: Keeps track of ongoing file transfers
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2007 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using System.IO;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Core.Transport;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileTransfer.Chunked;

namespace Meshwork.Backend.Feature.FileTransfer
{
	public delegate void FileTransferEventHandler(IFileTransfer transfer);
	public delegate void FileTransferErrorEventHandler(IFileTransfer transfer, Exception ex);
	public delegate void FileTransferPeerEventHandler(IFileTransfer transfer, IFileTransferPeer peer);

	public class FileTransferManager
	{
		public event FileTransferEventHandler NewFileTransfer;
		public event FileTransferEventHandler FileTransferRemoved;

		private readonly IFileTransferProvider provider;
		private readonly List<IFileTransfer> transfers = new List<IFileTransfer>();
		private readonly object syncLock = new object();

		internal FileTransferManager(Core.Core core)
		{
			provider = new ChunkedFileTransferProvider(core);
		}

		internal IFileTransfer StartTransfer(Network network, Node node, IFile file, string transferId = null)
		{
			if (node.NodeID == network.Core.MyNodeID) {
				throw new ArgumentException("You cannot start a file transfer with yourself.");
			}

			if (!(file is LocalFile) && !string.IsNullOrWhiteSpace(network.Core.Settings.CompletedDownloadDir)) {
				var safeFileName = Path.GetFileName(file.Name);
				if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName == "." || safeFileName == "..") {
					throw new ArgumentException("Invalid remote file name.");
				}
				if (File.Exists(Path.Combine(network.Core.Settings.CompletedDownloadDir, safeFileName))) {
					throw new Exception("A file by that name already exists in your download directory.");
				}
			}

			IFileTransfer transfer;
			lock (syncLock) {
				if (!string.IsNullOrEmpty(transferId)) {
					transfer = GetTransferById(transferId);
				} else {
					transfer = file is LocalFile ? null : GetTransfer(file);
				}
				if (transfer == null) {
					transfer = provider.CreateFileTransfer(file);
					if (!string.IsNullOrEmpty(transferId) && transfer is ChunkedFileTransfer chunked) {
						chunked.SetTransferId(transferId);
					}
					transfers.Add(transfer);
					RaiseNewTransfer(transfer);
				}
			}

			transfer.AddPeer(network, node);
			transfer.Start();

			return transfer;
		}

		public void RemoveTransfer(IFileTransfer transfer)
		{
			lock (syncLock) {
				if (!transfers.Contains(transfer)) {
					throw new ArgumentException("Unknown transfer");
				}
				if (transfer.Status != FileTransferStatus.Completed && transfer.Status != FileTransferStatus.Canceled) {
					transfer.Cancel();
				}
				transfers.Remove(transfer);
			}
			RaiseTransferRemoved(transfer);
		}

		public IList<IFileTransfer> Transfers {
			get {
				lock (syncLock) {
					return transfers.ToArray();
				}
			}
		}

		internal IFileTransfer GetTransferById(string transferId)
		{
			if (string.IsNullOrEmpty(transferId)) {
				return null;
			}
			lock (syncLock) {
				return transfers.Find(t => t.Id == transferId);
			}
		}

		internal IFileTransfer GetTransferFromInfoHash(string infoHash)
		{
			if (string.IsNullOrEmpty(infoHash)) {
				throw new ArgumentNullException(nameof(infoHash));
			}
			lock (syncLock) {
				foreach (var transfer in transfers) {
					if (transfer.File.InfoHash == infoHash) {
						return transfer;
					}
				}
			}
			return null;
		}

		internal IFileTransfer GetTransfer(string filePath)
		{
			lock (syncLock) {
				return transfers.Find(t => t.File.FullPath == filePath);
			}
		}

		internal IFileTransfer GetTransfer(IFile file)
		{
			if (file == null) {
				return null;
			}
			var byPath = GetTransfer(file.FullPath);
			if (byPath != null) {
				return byPath;
			}
			if (!(file is LocalFile) && !string.IsNullOrEmpty(file.InfoHash)) {
				lock (syncLock) {
					return transfers.Find(t =>
						!(t.File is LocalFile) &&
						t.Status != FileTransferStatus.Completed &&
						t.Status != FileTransferStatus.Canceled &&
						t.Status != FileTransferStatus.Error &&
						string.Equals(t.File?.InfoHash, file.InfoHash, StringComparison.OrdinalIgnoreCase));
				}
			}
			return null;
		}

		internal void HandleChunkRequest(Network network, Node requester, RequestFileChunkInfo info)
		{
			((ChunkedFileTransferProvider)provider).HandleChunkRequest(network, requester, info);
		}

		internal void HandleChunkData(Network network, Node sender, FileChunkDataInfo info)
		{
			((ChunkedFileTransferProvider)provider).HandleChunkData(network, sender, info);
		}

		internal void NewIncomingConnection(ITransport transport)
		{
			LoggingService.LogInfo("Received incoming transfer transport: {0}", transport);
		}

		internal IFileTransferProvider Provider => provider;

		private void RaiseNewTransfer(IFileTransfer transfer)
		{
			NewFileTransfer?.Invoke(transfer);
		}

		private void RaiseTransferRemoved(IFileTransfer transfer)
		{
			FileTransferRemoved?.Invoke(transfer);
		}
	}
}
