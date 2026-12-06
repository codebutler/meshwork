//
// ShareBuilder.cs: Index shared directories
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2007 FileFind.net (http://filefind.net)
//

using System;
using System.Collections;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using ErrorEventHandler = System.IO.ErrorEventHandler;

namespace Meshwork.Backend.Feature.FileIndexing
{
	public delegate void ShareBuilderFileEventHandler(ShareBuilder builder, string filePath);

	public class ShareBuilder
	{
		private readonly Core.Core core;
		private CancellationTokenSource cts;
		private Task indexTask;

		public event EventHandler StartedIndexing;
		public event EventHandler FinishedIndexing;
		public event EventHandler StoppedIndexing;
		public event ShareBuilderFileEventHandler IndexingFile;
		public event ErrorEventHandler ErrorIndexing;

		private readonly object syncLock = new object();

		internal ShareBuilder(Core.Core core)
		{
			this.core = core;
		}

		public bool Going {
			get {
				lock (syncLock) {
					return indexTask != null && !indexTask.IsCompleted;
				}
			}
		}

		internal void Start(bool force = false)
		{
			lock (syncLock) {
				if (indexTask != null && !indexTask.IsCompleted) {
					throw new InvalidOperationException("Already in progress.");
				}
				cts?.Dispose();
				cts = new CancellationTokenSource();
				var token = cts.Token;
				indexTask = Task.Run(() => DoStart(token, force), token);
			}
		}

		private void DoStart(CancellationToken ct, bool force)
		{
			LoggingService.LogInfo("Started re-index of shared files...");

			StartedIndexing?.Invoke(this, EventArgs.Empty);

			LocalDirectory myDirectory = core.FileSystem.RootDirectory.MyDirectory;

			core.FileSystem.PurgeMissing();

			foreach (LocalDirectory dir in myDirectory.Directories) {
				if (ct.IsCancellationRequested) {
					return;
				}
				if (!((IList)core.Settings.SharedDirectories).Contains(dir.LocalPath)) {
					dir.Delete();
				}
			}

			var lastScanAgo = DateTime.Now - core.Settings.LastShareScan;
			if (force || Math.Abs(lastScanAgo.TotalHours) >= 1) {
				LoggingService.LogDebug("Starting directory scan. Last scan was {0} minutes ago.", Math.Abs(lastScanAgo.TotalMinutes));
				foreach (var directoryName in core.Settings.SharedDirectories) {
					if (ct.IsCancellationRequested) {
						return;
					}
					var info = new DirectoryInfo(directoryName);
					if (Directory.Exists(directoryName)) {
						ProcessDirectory(myDirectory, info, ct);
					} else {
						LoggingService.LogWarning("Directory does not exist: {0}.", info.FullName);
					}
				}

				core.Settings.LastShareScan = DateTime.Now;
			} else {
				LoggingService.LogDebug("Skipping directory scan because last scan was {0} minutes ago.", Math.Abs(lastScanAgo.TotalMinutes));
			}

			LoggingService.LogInfo("Finished re-index of shared files...");

			if (!ct.IsCancellationRequested) {
				FinishedIndexing?.Invoke(this, EventArgs.Empty);
			}
		}

		internal void Stop()
		{
			CancellationTokenSource toCancel;
			Task toWait;
			lock (syncLock) {
				toCancel = cts;
				toWait = indexTask;
				cts = null;
				indexTask = null;
			}

			if (toCancel != null) {
				toCancel.Cancel();
				try {
					toWait?.Wait(TimeSpan.FromSeconds(2));
				} catch {
					// Ignore cancellation wait errors
				}
				toCancel.Dispose();

				LoggingService.LogInfo("Aborted re-index of shared files...");
				StoppedIndexing?.Invoke(this, EventArgs.Empty);
			}
		}

		private void ProcessDirectory(LocalDirectory parentDirectory, DirectoryInfo directoryInfo, CancellationToken ct)
		{
			if (parentDirectory == null) {
				throw new ArgumentNullException(nameof(parentDirectory));
			}
			if (directoryInfo == null) {
				throw new ArgumentNullException(nameof(directoryInfo));
			}
			if (ct.IsCancellationRequested) {
				return;
			}

			try {
				if (!directoryInfo.Name.StartsWith(".", StringComparison.Ordinal)) {
					var directory = (LocalDirectory)parentDirectory.GetSubdirectory(directoryInfo.Name);
					if (directory == null) {
						directory = parentDirectory.CreateSubDirectory(core.FileSystem, directoryInfo.Name, directoryInfo.FullName);
					}

					foreach (var fileInfo in directoryInfo.GetFiles()) {
						if (ct.IsCancellationRequested) {
							return;
						}
						if (!fileInfo.Name.StartsWith(".", StringComparison.Ordinal)) {
							IndexingFile?.Invoke(this, fileInfo.FullName);

							var file = (LocalFile)directory.GetFile(fileInfo.Name);
							if (file == null) {
								file = directory.CreateFile(fileInfo);
							} else if (file.Size != fileInfo.Length) {
								// File size changed on disk: recreate entry so it gets re-hashed cleanly
								file.Delete();
								file = directory.CreateFile(fileInfo);
							}
							if (string.IsNullOrEmpty(file.InfoHash)) {
								core.ShareHasher.HashFile(file);
							}
						}
					}

					foreach (var subDirectoryInfo in directoryInfo.GetDirectories()) {
						if (ct.IsCancellationRequested) {
							return;
						}
						ProcessDirectory(directory, subDirectoryInfo, ct);
					}
				}
			} catch (OperationCanceledException) {
				// Canceled cleanly
			} catch (Exception ex) {
				LoggingService.LogError("Error while re-indexing shared files:", ex);
				ErrorIndexing?.Invoke(this, new ErrorEventArgs(ex));
			}
		}
	}
}
