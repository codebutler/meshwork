//
// ShareHasher.cs: Hashes files in the user's share using 64 KB SHA-256 pieces
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2007 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Meshwork.Backend.Core;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;

namespace Meshwork.Backend.Feature.FileIndexing
{
	public delegate void ShareHasherTaskEventHandler(ShareHasherTask task);

	public class ShareHasher
	{
		public const int DefaultPieceLength = 64 * 1024;

		private readonly Dictionary<Thread, ShareHasherTask> threads = new Dictionary<Thread, ShareHasherTask>();
		private readonly AutoResetEvent mutex = new AutoResetEvent(false);
		private readonly List<ShareHasherTask> queue = new List<ShareHasherTask>();
		private readonly ShareHasherTaskComparer comparer = new ShareHasherTaskComparer();
		private readonly int threadCount;
		private CancellationTokenSource cts;

		public event EventHandler QueueChanged;
		public event ShareHasherTaskEventHandler StartedHashingFile;
		public event ShareHasherTaskEventHandler FinishedHashingFile;

		internal ShareHasher()
		{
			threadCount = Math.Max(1, Math.Min(Environment.ProcessorCount, 4));
		}

		internal void HashFile(LocalFile file)
		{
			HashFile(file, null);
		}

		internal void HashFile(LocalFile file, AsyncCallback callback)
		{
			if (file.LocalPath == null)
				throw new ArgumentNullException(nameof(file));

			if (!File.Exists(file.LocalPath))
				throw new ArgumentException("File does not exist");

			lock (queue) {
				foreach (var existingTask in queue) {
					if (existingTask.File.LocalPath == file.LocalPath)
						return;
				}
				var task = new ShareHasherTask(file, callback);
				queue.Add(task);
				queue.Sort(comparer);
			}
			QueueChanged?.Invoke(this, EventArgs.Empty);
			mutex.Set();
		}

		public void HashFileNow(LocalFile file)
		{
			Hash(new ShareHasherTask(file, null), CancellationToken.None);
		}

		internal void Start()
		{
			lock (threads) {
				if (cts != null) {
					return;
				}
				cts = new CancellationTokenSource();
				var token = cts.Token;
				while (threads.Count < threadCount) {
					var thread = new Thread(() => DoHashing(token)) {
						IsBackground = true
					};
					threads.Add(thread, null);
					thread.Start();
				}
			}
		}

		internal void Stop()
		{
			List<Thread> workers;
			lock (threads) {
				cts?.Cancel();
				workers = new List<Thread>(threads.Keys);
				threads.Clear();
			}

			for (var i = 0; i < workers.Count; i++) {
				mutex.Set();
			}

			foreach (var thread in workers) {
				try {
					thread.Join(TimeSpan.FromSeconds(1));
				} catch {
					// Ignore join errors
				}
			}

			cts?.Dispose();
			cts = null;
		}

		private void DoHashing(CancellationToken ct)
		{
			try {
				while (!ct.IsCancellationRequested) {
					WaitUntilAvailable(ct);
					if (ct.IsCancellationRequested) {
						break;
					}

					ShareHasherTask task;
					lock (queue) {
						if (queue.Count == 0)
							continue;

						task = queue[0];
						queue.RemoveAt(0);
					}
					QueueChanged?.Invoke(this, EventArgs.Empty);

					lock (threads) {
						if (threads.ContainsKey(Thread.CurrentThread)) {
							threads[Thread.CurrentThread] = task;
						}
					}

					try {
						Hash(task, ct);
					} catch (OperationCanceledException) {
						break;
					} catch (Exception ex) {
						LoggingService.LogError("Problem while hashing file.", ex);
					}

					lock (threads) {
						if (threads.ContainsKey(Thread.CurrentThread)) {
							threads[Thread.CurrentThread] = null;
						}
					}
				}
			} catch (OperationCanceledException) {
				// Shutdown requested
			} catch (Exception ex) {
				LoggingService.LogError("Unexpected error in ShareHasher worker", ex);
			}
		}

		public int FilesRemaining {
			get {
				lock (queue) {
					return queue.Count;
				}
			}
		}

		public bool Going {
			get {
				bool hasQueued;
				lock (queue) {
					hasQueued = queue.Count > 0;
				}
				bool hasWorkers;
				int active = 0;
				lock (threads) {
					hasWorkers = threads.Count > 0;
					foreach (var t in threads.Values) {
						if (t != null) active++;
					}
				}
				return hasWorkers && (hasQueued || active > 0);
			}
		}

		public int CurrentFileCount {
			get {
				var r = 0;
				lock (threads) {
					foreach (var task in threads.Values) {
						if (task != null)
							r++;
					}
				}
				return r;
			}
		}

		public string CurrentFiles {
			get {
				var builder = new StringBuilder();
				lock (threads) {
					foreach (var task in threads.Values) {
						if (task != null) {
							builder.AppendLine(task.File.LocalPath);
						}
					}
				}
				return builder.ToString();
			}
		}

		private void Hash(ShareHasherTask task, CancellationToken ct)
		{
			ct.ThrowIfCancellationRequested();
			StartedHashingFile?.Invoke(task);

			var pieceHashes = new List<string>();
			using var fullSha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			using var fullSha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);

			using (var stream = new FileStream(task.File.LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
				var buffer = new byte[DefaultPieceLength];
				int read;
				while ((read = ReadFullChunk(stream, buffer, DefaultPieceLength)) > 0) {
					ct.ThrowIfCancellationRequested();
					var slice = buffer.AsSpan(0, read);
					fullSha256.AppendData(slice);
					fullSha1.AppendData(slice);
					var pieceHash = SHA256.HashData(slice);
					pieceHashes.Add(Convert.ToHexString(pieceHash));
				}
			}

			var infoHash = Convert.ToHexString(fullSha256.GetHashAndReset());
			var sha1 = Convert.ToHexString(fullSha1.GetHashAndReset()).ToLowerInvariant();

			task.File.Update(infoHash, sha1, DefaultPieceLength, pieceHashes.ToArray());

			FinishedHashingFile?.Invoke(task);
			task.Callback?.Invoke(null);
		}

		private static int ReadFullChunk(Stream stream, byte[] buffer, int chunkSize)
		{
			var total = 0;
			while (total < chunkSize) {
				var n = stream.Read(buffer, total, chunkSize - total);
				if (n == 0) {
					break;
				}
				total += n;
			}
			return total;
		}

		private void WaitUntilAvailable(CancellationToken ct)
		{
			while (!ct.IsCancellationRequested) {
				lock (queue) {
					if (queue.Count > 0) {
						return;
					}
				}
				mutex.WaitOne(250);
			}
		}

		private class ShareHasherTaskComparer : Comparer<ShareHasherTask>
		{
			public override int Compare(ShareHasherTask first, ShareHasherTask second)
			{
				return first.File.Size.CompareTo(second.File.Size);
			}
		}
	}

	public class ShareHasherTask
	{
		public ShareHasherTask(LocalFile file)
		{
			File = file;
		}

		public ShareHasherTask(LocalFile file, AsyncCallback callback)
		{
			File = file;
			Callback = callback;
		}

		public LocalFile File { get; }
		public AsyncCallback Callback { get; }
	}
}
