//
// ShareWatcher.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2008 FileFind.net (http://filefind.net)
//

// XXX:
// CRAP. Directories can have more than one local path, becuase they get merged.
// We dont want to store this in the db at all, local_path should be nil for directories.
//


using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using Meshwork.Backend.Core;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;

namespace Meshwork.Backend.Feature.FileIndexing
{
	public class ShareWatcher
	{
	    private readonly Core.Core core;
	    Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>();
		
		bool running;
		AutoResetEvent mutex = new AutoResetEvent(false);
		Thread changedFilesThread;
		Dictionary<string, ChangedFileInfo> changedFiles = new Dictionary<string, ChangedFileInfo>();

		public ShareWatcher (Core.Core core)
		{
		    this.core = core;
		}

		public void Start ()
		{
			if (running || OperatingSystem.IsBrowser()) {
				return;
			}
			running = true;
			changedFilesThread = new Thread(ChangedFileWatcher) {
				IsBackground = true
			};
			changedFilesThread.Start();

			lock (watchers) {
				foreach (var path in core.Settings.SharedDirectories) {
					if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || watchers.ContainsKey(path)) {
						continue;
					}
					try {
						var watcher = new FileSystemWatcher(path) {
							IncludeSubdirectories = true
						};
						watcher.Created += watcher_Changed;
						watcher.Changed += watcher_Changed;
						watcher.Deleted += watcher_Deleted;
						watchers.Add(path, watcher);
						watcher.EnableRaisingEvents = true;
					} catch (Exception ex) {
						LoggingService.LogWarning("Could not watch shared directory {0}: {1}", path, ex.Message);
					}
				}
			}
		}

		public void Stop ()
		{
			running = false;
			mutex.Set();

			lock (watchers) {
				foreach (var watcher in watchers.Values) {
					try {
						watcher.EnableRaisingEvents = false;
						watcher.Created -= watcher_Changed;
						watcher.Changed -= watcher_Changed;
						watcher.Deleted -= watcher_Deleted;
						watcher.Dispose();
					} catch {
					}
				}
				watchers.Clear();
			}

			var t = changedFilesThread;
			if (t != null && t.IsAlive) {
				t.Join(TimeSpan.FromSeconds(2));
			}
			changedFilesThread = null;
		}

		private void watcher_Changed (object sender, FileSystemEventArgs args)
		{
			try {
				if (Directory.Exists(args.FullPath)) {
					HandleDirectoryChanged(args.FullPath);
				} else {
					lock (changedFiles) {
						if (!changedFiles.ContainsKey(args.FullPath)) {
							var info = new ChangedFileInfo();
							info.LastChangeSeen = DateTime.Now;
							info.FileSize = new FileInfo(args.FullPath).Length;
							changedFiles.Add(args.FullPath, info);
						} else {
							var info = changedFiles[args.FullPath];
							info.LastChangeSeen = DateTime.Now;
						}
					}
					mutex.Set();
				}
			} catch (Exception ex) {
				LoggingService.LogError(ex);
			}
		}	
		
		private void ChangedFileWatcher ()
		{
			try {
				while (running) {
					var count = 0;
					lock (changedFiles) {
						count = changedFiles.Count;
					}
					if (count == 0) {
						mutex.WaitOne();
					} else {
						Thread.Sleep(1000);
					}
					if (!running) {
						break;
					}
					lock (changedFiles) {
						var toRemove = new List<string>();
						foreach (var pair in changedFiles) {
							if ((DateTime.Now - pair.Value.LastChangeSeen).TotalSeconds >= 5) {
								try {
									if (!File.Exists(pair.Key)) {
										toRemove.Add(pair.Key);
										continue;
									}
									var size = new FileInfo(pair.Key).Length;
									if (size == pair.Value.FileSize) {
										HandleFileChanged(pair.Key);
										toRemove.Add(pair.Key);
									} else {
										pair.Value.FileSize = size;
									}
								} catch (IOException) {
									toRemove.Add(pair.Key);
								}
							}
						}
						foreach (var key in toRemove) {
							changedFiles.Remove(key);
						}
					}
				}
			} catch (Exception ex) {
				LoggingService.LogError(ex);
			}
		}

		object directoryChangeLock = new object();
		private void HandleDirectoryChanged (string path)
		{
			// Do these one at a time.
			lock (directoryChangeLock) {
				var info = new DirectoryInfo(path);
				IDirectoryItem item = GetFromLocalPath(path);
				if (item == null && info != null) {
					// New Directory!

					var parentDirectory = GetParentDirectory(info);
					if (parentDirectory != null) {
						LoggingService.LogDebug("NEW DIR !! " + path);
						parentDirectory.CreateSubDirectory(core.FileSystem, info.Name, info.FullName);
					} else {
						// No parent directory, this happens because
						// we can get events out of order.
						LoggingService.LogDebug("NEW DIR NO PARENT !! " + path);
						CreateDirectoryForLocalPath(path);
					}
				}
			}
		}

		private void HandleFileChanged (string path)
		{
			if (!File.Exists(path)) {
				return;
			}
			var info = new FileInfo(path);
			IDirectoryItem item = GetFromLocalPath(path);

			if (item == null) {
				var parentDirectory = GetParentDirectory(info);
				if (parentDirectory != null && !info.Name.StartsWith(".", StringComparison.Ordinal)) {
					var newFile = parentDirectory.CreateFile(info);
					core.ShareHasher.HashFile(newFile);
				}
			} else if (item is LocalFile existingFile) {
				core.ShareHasher.HashFile(existingFile);
			}
		}

		private void watcher_Deleted (object sender, FileSystemEventArgs args)
		{
			try {
				var item = GetFromLocalPath(args.FullPath);
				if (item != null) {
					item.Delete();
				}
			} catch (Exception ex) {
				LoggingService.LogError(ex);
			}
		}

		private class ChangedFileInfo
		{
			public long FileSize;
			public DateTime LastChangeSeen;
		}

		// XXX: Move this elsewhere.
		private ILocalDirectoryItem GetFromLocalPath (string localPath)
		{
			LoggingService.LogDebug("GET FROM LOCAL !!! " + localPath);
			return core.FileSystem.UseConnection<ILocalDirectoryItem>(delegate (IDbConnection connection) {
				var cmd = connection.CreateCommand();
				cmd.CommandText = "SELECT * FROM directoryitems WHERE local_path = @local_path";
				core.FileSystem.AddParameter(cmd, "@local_path", localPath);
				var ds = core.FileSystem.ExecuteDataSet(cmd);
				if (ds.Tables[0].Rows.Count > 0) {
					var type = ds.Tables[0].Rows[0]["type"].ToString();
					if (type == "F") {
						return LocalFile.FromDataRow(core.FileSystem, ds.Tables[0].Rows[0]);
					}
				    return LocalDirectory.FromDataRow(core.FileSystem, ds.Tables[0].Rows[0]);
				}
			    return null;
			});
		}

		// XXX: Move this too!
		private void CreateDirectoryForLocalPath (string localPath)
		{
			/*
			DirectoryInfo directoryInfo = new DirectoryInfo(localPath);
			Directory directory;

			while (directory == null) {
				if (Core.SharedDirectories.Contains(directoryInfo.FullName)) {
					// We've gone up too high, give up!
					throw new Exception("Eeep");
				}

				directory = (MFS.Directory) GetFromLocalPath(directoryInfo.FullName);
				if (directory != null) {
					
					// OK, We have a place to start. Create from here.

				} else {
					directoryInfo = directoryInfo.Parent;
				}
			}

			*/
		}

		// XXX: Move this too!
		private LocalDirectory GetParentDirectory (FileSystemInfo info)
		{
			var directoryInfo = (info is FileInfo) ? ((FileInfo)info).Directory : (DirectoryInfo)info;

			LoggingService.LogDebug("GET PARENT DIRECTORY " + directoryInfo.FullName);

			if (core.Settings.SharedDirectories.Contains(directoryInfo.FullName)) {
				return core.MyDirectory;
			}
		    return (LocalDirectory)GetFromLocalPath(directoryInfo.Parent.FullName);
		}
	}
}
