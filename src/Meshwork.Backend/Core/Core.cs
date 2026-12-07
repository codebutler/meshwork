//
// Core.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006-2008 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Meshwork.Backend.Core.Destination;
using Meshwork.Backend.Core.Transport;
using Meshwork.Backend.Core.Transport.WebRtc;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileIndexing;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;
using Meshwork.Platform;

namespace Meshwork.Backend.Core
{
	public delegate void MessageInfoEventHandler(MessageInfo info);
	public delegate string PasswordPromptEventHandler();

	public class Core
	{
		private readonly List<Network> networks = new List<Network>();
		private readonly ShareWatcher shareWatcher;
		private readonly TransportManager transportManager;
		private readonly List<ITransportListener> transportListeners = new List<ITransportListener>();
		private readonly KeyManager keyManager;
		private ISettings settings;
		private bool started;
		private readonly List<PluginInfo> loadedPlugins = new List<PluginInfo>();
		private readonly List<FailedTransportListener> failedTransportListeners = new List<FailedTransportListener>();

		public event EventHandler Started;
		public event EventHandler FinishedLoading;
		public event MessageInfoEventHandler MessageReceived;
		public event MessageInfoEventHandler MessageSent;
		public event NetworkEventHandler NetworkAdded;
		public event NetworkEventHandler NetworkRemoved;
		public event EventHandler PasswordPrompt;

		public static readonly int ProtocolVersion = 300;

		public Core(ISettings settings, IPlatform platform, IWebRtcAdapter webRtcAdapter = null)
		{
			Settings = settings ?? throw new ArgumentNullException(nameof(settings));
			Platform = platform ?? throw new ArgumentNullException(nameof(platform));

			keyManager = new KeyManager(settings);
			Identity = keyManager.Identity;

			FileSystem = new FileSystemProvider(this);

			ShareBuilder = new ShareBuilder(this);
			ShareBuilder.FinishedIndexing += ShareBuilder_FinishedIndexing;

			shareWatcher = new ShareWatcher(this);
			ShareHasher = new ShareHasher();

			transportManager = new TransportManager(this);
			FileTransferManager = new FileTransferManager(this);
			FileSearchManager = new FileSearchManager(this);
			DestinationManager = new DestinationManager(this);

			DestinationManager.RegisterSource(new TCPIPv4DestinationSource(this));
			DestinationManager.RegisterSource(new TCPIPv6DestinationSource(this));

			WebRtcAdapter = webRtcAdapter ?? (OperatingSystem.IsBrowser() ? null : new SipSorceryWebRtcAdapter());
			SignalingService = new TrysteroSignalingService(this);
			LanDiscovery = new LanDiscoveryService(this);

			if (!OperatingSystem.IsBrowser() && Settings.TcpListenPort >= 0) {
				TcpListener = new TcpTransportListener(this, Settings.TcpListenPort);
				transportListeners.Add(TcpListener);
			}

			FinishedLoading?.Invoke(null, EventArgs.Empty);
		}

		public void Start()
		{
			if (started) {
				throw new InvalidOperationException("You already called Start()!");
			}

			foreach (var networkInfo in settings.Networks) {
				AddNetwork(networkInfo);
			}

			foreach (var listener in transportListeners) {
				try {
					listener.StartListening();
				} catch (Exception ex) {
					LoggingService.LogError($"Listener failed to start: {listener}", ex);
					failedTransportListeners.Add(new FailedTransportListener(listener, ex));
				}
			}

			if (!OperatingSystem.IsBrowser()) {
				ShareHasher.Start();
				RescanSharedDirectories();
				shareWatcher.Start();
			}

			if (Settings.AutoDiscoveryEnabled) {
				StartAutoDiscovery();
			}

			started = true;

			FileTransferManager.Provider.GlobalDownloadSpeedLimit =
				settings.EnableGlobalDownloadSpeedLimit ? settings.GlobalDownloadSpeedLimit * 1024 : 0;
			FileTransferManager.Provider.GlobalUploadSpeedLimit =
				settings.EnableGlobalUploadSpeedLimit ? settings.GlobalUploadSpeedLimit * 1024 : 0;

			Started?.Invoke(null, EventArgs.Empty);
		}

		private void StartAutoDiscovery()
		{
			if (Settings.SignalingRelays != null) {
				foreach (var rawUrl in Settings.SignalingRelays) {
					var url = rawUrl?.Trim();
					if (string.IsNullOrEmpty(url)) {
						continue;
					}
					if (SignalingService.Relays.Any(r => string.Equals(r.Url, url, StringComparison.OrdinalIgnoreCase))) {
						continue;
					}
					try {
						ISignalingRelay relay = url.Contains("tracker", StringComparison.OrdinalIgnoreCase)
							? new WebTorrentTrackerRelay(url)
							: new NostrSignalingRelay(url);
						SignalingService.AddRelay(relay);
					} catch (Exception ex) {
						LoggingService.LogWarning("Invalid signaling relay URL '{0}': {1}", url, ex.Message);
					}
				}
			}

			if (SignalingService.Relays.Length > 0) {
				SignalingService.StartBackgroundDiscovery();
			}

			if (!OperatingSystem.IsBrowser()) {
				LanDiscovery.NearbyNodeDiscovered -= OnAutoDiscoveryLanPeer;
				LanDiscovery.NearbyNodeDiscovered += OnAutoDiscoveryLanPeer;
				try {
					LanDiscovery.Start();
				} catch (Exception ex) {
					LoggingService.LogDebug("Auto-start LAN discovery skipped: {0}", ex.Message);
				}
			}
		}

		private void OnAutoDiscoveryLanPeer(NearbyNode peer)
		{
			if (peer == null || peer.Port <= 0 || string.Equals(peer.NodeId, MyNodeID, StringComparison.OrdinalIgnoreCase)) {
				return;
			}
			// Deterministic lower-NodeID tie-breaker to avoid duplicate simultaneous LAN TCP dials
			if (string.CompareOrdinal(MyNodeID, peer.NodeId) >= 0) {
				return;
			}

			foreach (var network in Networks) {
				if (network.TryGetTrustedNode(peer.NodeId, out var trusted) &&
				    trusted.AllowAutoConnect &&
				    !network.LocalConnections.Any(c => string.Equals(c.NodeRemote?.NodeID, peer.NodeId, StringComparison.OrdinalIgnoreCase))) {
					try {
						var transport = new TcpTransport(peer.Address, peer.Port, ConnectionType.NodeConnection);
						network.ConnectTo(transport);
					} catch (Exception ex) {
						LoggingService.LogDebug("LAN auto-connect to {0} failed: {1}", peer.NickName, ex.Message);
					}
				}
			}
		}

		public FileSystemProvider FileSystem { get; }
		public MyDirectory MyDirectory => FileSystem.RootDirectory.MyDirectory;
		public CryptoIdentity Identity { get; }
		public KeyManager KeyManager => keyManager;
		public string MyNodeID => Identity.NodeId;

		public FileSearchManager FileSearchManager { get; }
		public IAvatarManager AvatarManager { get; set; }
		public DestinationManager DestinationManager { get; }
		public IPlatform Platform { get; set; }
		public ShareHasher ShareHasher { get; }
		public ShareBuilder ShareBuilder { get; }
		public TcpTransportListener TcpListener { get; }
		public IWebRtcAdapter WebRtcAdapter { get; set; }
		public TrysteroSignalingService SignalingService { get; }
		public LanDiscoveryService LanDiscovery { get; }

		public bool IsLocalNode(Node node) => node.NodeID == MyNodeID;

		internal Node CreateLocalNode(Network network)
		{
			var node = new Node(network, MyNodeID) {
				NickName = string.IsNullOrWhiteSpace(Settings.NickName) ? "MeshworkUser" : Settings.NickName,
				RealName = Settings.RealName ?? string.Empty,
				Email = Settings.Email ?? string.Empty,
				Verified = true
			};

			var entryAssembly = Assembly.GetEntryAssembly();
			var attrs = entryAssembly?.GetCustomAttributes(typeof(AssemblyTitleAttribute), true);
			if (attrs != null && attrs.Length > 0) {
				var attr = (AssemblyTitleAttribute)attrs[0];
				var asmName = entryAssembly.GetName();
				node.ClientName = attr.Title;
				node.ClientVersion = asmName.Version?.ToString() ?? "3.0.0";
			} else {
				node.ClientName = Settings.ClientName ?? "Meshwork";
				node.ClientVersion = Settings.ClientVersion ?? "3.0.0";
			}

			node.OperatingSystem = Platform.VersionInfo;
			return node;
		}

		public PluginInfo[] Plugins => loadedPlugins.ToArray();

		public void Stop()
		{
			ShareBuilder.Stop();
			ShareHasher.Stop();
			shareWatcher.Stop();
			LanDiscovery.NearbyNodeDiscovered -= OnAutoDiscoveryLanPeer;
			LanDiscovery.Stop();
			SignalingService.Dispose();

			foreach (var network in Networks) {
				network.Stop();
			}

			foreach (var listener in transportListeners) {
				listener.StopListening();
			}

			foreach (var transport in TransportManager.Transports) {
				transport.Disconnect();
			}

			FileSystem.CloseAllConnections();
		}

		public void LoadPlugin(string fileName)
		{
			try {
				if (fileName == null) {
					throw new ArgumentNullException(nameof(fileName));
				}

				var info = new PluginInfo(fileName);
				foreach (var cInfo in loadedPlugins) {
					if (cInfo.Type == info.Type) {
						throw new Exception("Plugin already loaded.");
					}
				}

				info.CreateInstance();
				loadedPlugins.Add(info);
			} catch (Exception ex) {
				LoggingService.LogError("Failed to load plugin", ex);
			}
		}

		public void UnloadPlugin(PluginInfo info)
		{
			if (info == null) {
				throw new ArgumentNullException(nameof(info));
			}

			info.DestroyInstance();
			loadedPlugins.Remove(info);
		}

		private void ShareBuilder_FinishedIndexing(object sender, EventArgs args)
		{
			try {
				FileSystem.InvalidateCache();
				foreach (var network in Networks) {
					network.SendInfoToTrustedNodes();
				}
			} catch (Exception ex) {
				LoggingService.LogError(ex);
			}
		}

		public Network AddNetwork(NetworkInfo networkInfo)
		{
			lock (networks) {
				foreach (var thisNetwork in networks) {
					if (thisNetwork.NetworkID == networkInfo.NetworkId) {
						throw new Exception("That network has already been added.");
					}
				}
			}

			var network = Network.FromNetworkInfo(this, networkInfo);
			lock (networks) {
				networks.Add(network);
			}

			NetworkAdded?.Invoke(network);
			network.Start();
			if (started && Settings.AutoDiscoveryEnabled) {
				SignalingService.TriggerNetworkDiscovery(network);
			}
			return network;
		}

		public void RemoveNetwork(Network network)
		{
			if (network == null) {
				return;
			}
			network.Stop();
			lock (networks) {
				networks.Remove(network);
			}
			NetworkRemoved?.Invoke(network);
		}

		public Network GetNetwork(string networkId)
		{
			lock (networks) {
				return networks.FirstOrDefault(network => network.NetworkID == networkId);
			}
		}

		internal void ConnectTo(ITransport transport, TransportCallback connectCallback)
		{
			if (transport == null) {
				throw new ArgumentNullException(nameof(transport));
			}
			if (transport.Network == null) {
				throw new ArgumentNullException(nameof(transport));
			}

			if (transport.ConnectionType == ConnectionType.NodeConnection) {
				var connection = new LocalNodeConnection(transport);
				transport.Operation = connection;
				transport.Network.AddConnection(connection);
				transportManager.Add(transport, delegate {
					connection.Start();
					connectCallback?.Invoke(transport);
				});
			} else {
				transportManager.Add(transport, connectCallback);
			}
		}

		public int CountTransports(ulong connectionType)
		{
			return transportManager.Transports.Count(transport => transport.ConnectionType == connectionType);
		}

		public TransportManager TransportManager => transportManager;
		public FileTransferManager FileTransferManager { get; }
		public Network[] Networks {
			get {
				lock (networks) {
					return networks.ToArray();
				}
			}
		}

		public void RescanSharedDirectories(bool force = true)
		{
			if (OperatingSystem.IsBrowser()) {
				return;
			}
			if (ShareBuilder.Going) {
				LoggingService.LogDebug("Starting scan over!!");
				ShareBuilder.Stop();
			}
			ShareBuilder.Start(force);
		}

		public void RaiseMessageSent(MessageInfo info) => MessageSent?.Invoke(info);
		public void RaiseMessageReceived(MessageInfo info) => MessageReceived?.Invoke(info);

		public FailedTransportListener[] FailedTransportListeners => failedTransportListeners.ToArray();

		public ISettings Settings {
			get => settings;
			set {
				if (value == null) {
					throw new ArgumentNullException(nameof(value));
				}
				if (settings != null) {
					throw new InvalidOperationException("Settings already set!");
				}
				settings = value;
				ReloadSettings();
			}
		}

		public void ReloadSettings()
		{
			if (settings.Plugins != null) {
				foreach (var fileName in settings.Plugins) {
					LoadPlugin(fileName);
				}
			}

			DestinationManager?.SyncFromSettings();

			foreach (var listener in transportListeners) {
				if (listener is TcpTransportListener transportListener) {
					transportListener.Port = settings.TcpListenPort;
				}
			}

			if (!started)
				return;

			FileTransferManager.Provider.GlobalDownloadSpeedLimit =
				settings.EnableGlobalDownloadSpeedLimit ? settings.GlobalDownloadSpeedLimit * 1024 : 0;
			FileTransferManager.Provider.GlobalUploadSpeedLimit =
				settings.EnableGlobalUploadSpeedLimit ? settings.GlobalUploadSpeedLimit * 1024 : 0;

			foreach (var network in Networks) {
				var oldNick = network.LocalNode.NickName;
				network.LocalNode.NickName = settings.NickName;
				network.LocalNode.RealName = settings.RealName;
				network.LocalNode.Email = settings.Email;

				var foundNetwork = false;
				foreach (var networkInfo in settings.Networks) {
					if (networkInfo.NetworkId == network.NetworkID) {
						network.UpdateTrustedNodes(networkInfo.TrustedNodes);
						foundNetwork = true;
						break;
					}
				}

				if (!foundNetwork) {
					RemoveNetwork(network);
				} else {
					network.SendInfoToTrustedNodes();
					network.RaiseUpdateNodeInfo(oldNick, network.LocalNode);
					network.AutoconnectManager.ConnectionCount = settings.AutoConnectCount;
				}
			}

			foreach (var networkInfo in settings.Networks) {
				if (GetNetwork(networkInfo.NetworkId) == null) {
					AddNetwork(networkInfo);
				}
			}

			RescanSharedDirectories();
		}

		public bool HasExternalIPv6 => DestinationManager.Destinations.Any(destination =>
			destination is IPv6Destination v6 && v6.IsExternal);
	}
}
