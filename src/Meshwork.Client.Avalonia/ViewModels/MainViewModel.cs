using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Destination;
using Meshwork.Backend.Core.Logging;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Core.Transport;
using Meshwork.Backend.Core.Transport.WebRtc;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;
using Meshwork.Client.Avalonia.Services;
using Meshwork.Platform;

namespace Meshwork.Client.Avalonia.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxPacketLogs = 300;
    private const int MaxAppLogs = 300;

    private readonly bool ownsCore;
    private readonly string loggerName;
    private readonly UiLogSink logSink;
    private readonly DispatcherTimer refreshTimer;
    private readonly HashSet<Network> attachedNetworks = new();
    private readonly Dictionary<IFileTransfer, TransferItemViewModel> transferIndex = new();
    private FileSearch? activeSearch;
    private bool disposed;

    public Core MeshCore { get; }
    public AvaloniaSettings Settings { get; }
    public AvaloniaAvatarManager AvatarManager { get; }

    public ObservableCollection<NavigationSectionItem> Sections { get; } =
    [
        new(0, "Overview & Map", "Mesh graph, node identity & invites"),
        new(1, "Chats & DMs", "Encrypted rooms and direct messages"),
        new(2, "Memos", "Signed bulletin board notes"),
        new(3, "File Browser", "Local and remote virtual filesystem"),
        new(4, "File Search", "Search indexed shares across the mesh"),
        new(5, "Transfers", "Chunked SHA-256 verified downloads/uploads"),
        new(6, "Connections & WebRTC", "TCP, Trystero relays & LAN discovery"),
        new(7, "Packet Inspector", "Live wire frames & backend logs"),
        new(8, "Settings", "Profile, shared directories & storage")
    ];

    public ObservableCollection<Network> Networks { get; } = new();
    public ObservableCollection<PeerSummaryItem> MeshPeers { get; } = new();
    public ObservableCollection<ChatConversationItem> ChatConversations { get; } = new();
    public ObservableCollection<MemoItemViewModel> Memos { get; } = new();
    public ObservableCollection<FileBrowserItemViewModel> BrowseItems { get; } = new();
    public ObservableCollection<SearchResultItemViewModel> SearchResults { get; } = new();
    public ObservableCollection<TransferItemViewModel> Transfers { get; } = new();
    public ObservableCollection<ConnectionItemViewModel> ActiveConnections { get; } = new();
    public ObservableCollection<TrustedPeerItemViewModel> TrustedPeers { get; } = new();
    public ObservableCollection<LanPeerItemViewModel> LanPeers { get; } = new();
    public ObservableCollection<SignalingRelayItemViewModel> SignalingRelays { get; } = new();
    public ObservableCollection<PacketLogEntry> PacketLogs { get; } = new();
    public ObservableCollection<AppLogEntry> AppLogs { get; } = new();
    public ObservableCollection<string> SharedFolders { get; } = new();

    public IReadOnlyList<string> RelayKinds { get; } = ["Nostr (wss://)", "WebTorrent (wss://)"];

    [ObservableProperty]
    private int selectedSectionIndex;

    [ObservableProperty]
    private Network? selectedNetwork;

    [ObservableProperty]
    private Node? selectedMapNode;

    [ObservableProperty]
    private PeerSummaryItem? selectedPeer;

    [ObservableProperty]
    private ChatConversationItem? selectedConversation;

    [ObservableProperty]
    private MemoItemViewModel? selectedMemo;

    [ObservableProperty]
    private FileBrowserItemViewModel? selectedBrowseItem;

    [ObservableProperty]
    private SearchResultItemViewModel? selectedSearchResult;

    [ObservableProperty]
    private TransferItemViewModel? selectedTransfer;

    [ObservableProperty]
    private ConnectionItemViewModel? selectedConnection;

    [ObservableProperty]
    private TrustedPeerItemViewModel? selectedTrustedPeer;

    [ObservableProperty]
    private LanPeerItemViewModel? selectedLanPeer;

    [ObservableProperty]
    private string? selectedSharedFolder;

    [ObservableProperty]
    private string statusBanner = "Ready";

    [ObservableProperty]
    private string localNickName = string.Empty;

    [ObservableProperty]
    private string localNodeId = string.Empty;

    [ObservableProperty]
    private int localTcpPort;

    [ObservableProperty]
    private string myInviteUri = string.Empty;

    [ObservableProperty]
    private string peerSummaryHeader = "Select a peer on the map to inspect";

    [ObservableProperty]
    private string inviteOrKeyInput = string.Empty;

    [ObservableProperty]
    private string peerNickNameInput = string.Empty;

    [ObservableProperty]
    private string connectAddressInput = "127.0.0.1";

    [ObservableProperty]
    private int connectPortInput = TcpTransport.DefaultPort;

    [ObservableProperty]
    private string joinRoomName = "#lobby";

    [ObservableProperty]
    private string joinRoomPassword = string.Empty;

    [ObservableProperty]
    private string chatMessageText = string.Empty;

    [ObservableProperty]
    private string newMemoSubject = string.Empty;

    [ObservableProperty]
    private string newMemoText = string.Empty;

    [ObservableProperty]
    private string currentBrowsePath = "/";

    [ObservableProperty]
    private string searchQuery = string.Empty;

    [ObservableProperty]
    private string newRelayUrl = "wss://relay.damus.io";

    [ObservableProperty]
    private string selectedRelayKind = "Nostr (wss://)";

    [ObservableProperty]
    private bool pausePacketCapture;

    [ObservableProperty]
    private bool lanDiscoveryRunning;

    [ObservableProperty]
    private string settingsNickName = string.Empty;

    [ObservableProperty]
    private string settingsRealName = string.Empty;

    [ObservableProperty]
    private string settingsEmail = string.Empty;

    [ObservableProperty]
    private string settingsNetworkName = "Meshwork";

    [ObservableProperty]
    private int settingsTcpPort = TcpTransport.DefaultPort;

    [ObservableProperty]
    private string settingsDownloadDir = string.Empty;

    [ObservableProperty]
    private string settingsIncompleteDir = string.Empty;

    [ObservableProperty]
    private string settingsStunServer = SettingsBase.DefaultStunServer;

    [ObservableProperty]
    private string newSharedFolderPath = string.Empty;

    [ObservableProperty]
    private int mapLayoutVersion;

    public bool IsOverviewSelected => SelectedSectionIndex == 0;
    public bool IsChatsSelected => SelectedSectionIndex == 1;
    public bool IsMemosSelected => SelectedSectionIndex == 2;
    public bool IsFileBrowserSelected => SelectedSectionIndex == 3;
    public bool IsFileSearchSelected => SelectedSectionIndex == 4;
    public bool IsTransfersSelected => SelectedSectionIndex == 5;
    public bool IsConnectionsSelected => SelectedSectionIndex == 6;
    public bool IsPacketInspectorSelected => SelectedSectionIndex == 7;
    public bool IsSettingsSelected => SelectedSectionIndex == 8;

    public MainViewModel()
        : this(CreateDefaultCore(out var settings, out var avatars), settings, avatars, ownsCore: true)
    {
    }

    public MainViewModel(Core core, AvaloniaSettings? settings = null, AvaloniaAvatarManager? avatars = null, bool ownsCore = false)
    {
        MeshCore = core ?? throw new ArgumentNullException(nameof(core));
        Settings = settings ?? (core.Settings as AvaloniaSettings ?? new AvaloniaSettings());
        AvatarManager = avatars ?? (core.AvatarManager as AvaloniaAvatarManager ?? new AvaloniaAvatarManager());
        this.ownsCore = ownsCore;

        loggerName = $"AvaloniaUI-{Guid.NewGuid():N}";
        logSink = new UiLogSink(loggerName, AppendAppLog);
        LoggingService.AddLogger(logSink);

        SubscribeCoreEvents();
        SyncInitialState();

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        refreshTimer.Tick += (_, _) => RefreshPeriodicState();
        refreshTimer.Start();
    }

    private static Core CreateDefaultCore(out AvaloniaSettings settings, out AvaloniaAvatarManager avatars)
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MeshworkAvalonia");
        settings = AvaloniaSettings.LoadOrDefault(dataDir);
        if (string.IsNullOrWhiteSpace(settings.PrivateKey))
        {
            settings.PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64();
        }
        if (string.IsNullOrWhiteSpace(settings.NickName))
        {
            settings.NickName = Environment.UserName;
        }
        if (settings.Networks.Count == 0)
        {
            settings.Networks.Add(new NetworkInfo { NetworkName = "Meshwork" });
        }

        avatars = new AvaloniaAvatarManager();
        var platform = new CrossPlatformService();
        var core = new Core(settings, platform)
        {
            AvatarManager = avatars
        };
        core.Start();
        return core;
    }

    partial void OnSelectedSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsOverviewSelected));
        OnPropertyChanged(nameof(IsChatsSelected));
        OnPropertyChanged(nameof(IsMemosSelected));
        OnPropertyChanged(nameof(IsFileBrowserSelected));
        OnPropertyChanged(nameof(IsFileSearchSelected));
        OnPropertyChanged(nameof(IsTransfersSelected));
        OnPropertyChanged(nameof(IsConnectionsSelected));
        OnPropertyChanged(nameof(IsPacketInspectorSelected));
        OnPropertyChanged(nameof(IsSettingsSelected));
    }

    partial void OnSelectedMapNodeChanged(Node? value)
    {
        if (value == null)
        {
            PeerSummaryHeader = "Select a peer on the map to inspect";
            return;
        }

        var shortId = value.NodeID.Length > 16 ? $"{value.NodeID[..16]}..." : value.NodeID;
        var verified = value.Verified ? "Verified Ed25519" : "Unverified";
        var keyEx = value.FinishedKeyExchange ? "E2E X25519 Ready" : "No E2E Key";
        PeerSummaryHeader = $"{value.NickName} ({shortId}) • {verified} • {keyEx} • {value.Files} file(s)";
        SelectedPeer = MeshPeers.FirstOrDefault(p => string.Equals(p.NodeId, value.NodeID, StringComparison.OrdinalIgnoreCase));
    }

    partial void OnSelectedNetworkChanged(Network? value)
    {
        RebuildNetworkScopedLists();
    }

    private void SubscribeCoreEvents()
    {
        MeshCore.NetworkAdded += OnCoreNetworkAdded;
        MeshCore.NetworkRemoved += OnCoreNetworkRemoved;
        MeshCore.MessageSent += OnCoreMessageSent;
        MeshCore.MessageReceived += OnCoreMessageReceived;
        MeshCore.FileTransferManager.NewFileTransfer += OnNewFileTransfer;
        MeshCore.FileTransferManager.FileTransferRemoved += OnFileTransferRemoved;
        MeshCore.LanDiscovery.NearbyNodeDiscovered += OnNearbyNodeDiscovered;

        foreach (var net in MeshCore.Networks)
        {
            AttachNetwork(net);
        }
    }

    private void AttachNetwork(Network network)
    {
        if (!attachedNetworks.Add(network))
        {
            return;
        }

        network.UserOnline += OnNetworkUserChanged;
        network.UserOffline += OnNetworkUserChanged;
        network.UpdateNodeInfo += OnNetworkUpdateNodeInfo;
        network.JoinedChat += OnNetworkChatMembershipChanged;
        network.LeftChat += OnNetworkChatMembershipChanged;
        network.ChatMessage += OnNetworkChatMessage;
        network.PrivateMessage += OnNetworkPrivateMessage;
        network.MemoAdded += OnNetworkMemoChanged;
        network.MemoUpdated += OnNetworkMemoChanged;
        network.MemoDeleted += OnNetworkMemoChanged;
        network.ConnectionUp += OnNetworkConnectionChanged;
        network.ConnectionDown += OnNetworkConnectionChanged;
    }

    private void DetachNetwork(Network network)
    {
        if (!attachedNetworks.Remove(network))
        {
            return;
        }

        network.UserOnline -= OnNetworkUserChanged;
        network.UserOffline -= OnNetworkUserChanged;
        network.UpdateNodeInfo -= OnNetworkUpdateNodeInfo;
        network.JoinedChat -= OnNetworkChatMembershipChanged;
        network.LeftChat -= OnNetworkChatMembershipChanged;
        network.ChatMessage -= OnNetworkChatMessage;
        network.PrivateMessage -= OnNetworkPrivateMessage;
        network.MemoAdded -= OnNetworkMemoChanged;
        network.MemoUpdated -= OnNetworkMemoChanged;
        network.MemoDeleted -= OnNetworkMemoChanged;
        network.ConnectionUp -= OnNetworkConnectionChanged;
        network.ConnectionDown -= OnNetworkConnectionChanged;
    }

    private void SyncInitialState()
    {
        LocalNickName = Settings.NickName;
        LocalNodeId = MeshCore.MyNodeID ?? string.Empty;
        LocalTcpPort = MeshCore.TcpListener?.LocalPort ?? Settings.TcpListenPort;
        LanDiscoveryRunning = MeshCore.LanDiscovery.IsRunning;

        Networks.Clear();
        foreach (var net in MeshCore.Networks)
        {
            Networks.Add(net);
        }

        SelectedNetwork ??= Networks.FirstOrDefault();
        LoadSettingsFields();
        RebuildSignalingRelays();
        RebuildTransfers();
        GenerateInvite();
        BrowseDirectory("/");
    }

    private void LoadSettingsFields()
    {
        SettingsNickName = Settings.NickName ?? string.Empty;
        SettingsRealName = Settings.RealName ?? string.Empty;
        SettingsEmail = Settings.Email ?? string.Empty;
        SettingsNetworkName = SelectedNetwork?.NetworkName ?? Settings.Networks.FirstOrDefault()?.NetworkName ?? "Meshwork";
        SettingsTcpPort = Settings.TcpListenPort;
        SettingsDownloadDir = Settings.CompletedDownloadDir ?? string.Empty;
        SettingsIncompleteDir = Settings.IncompleteDownloadDir ?? string.Empty;
        SettingsStunServer = Settings.StunServer ?? SettingsBase.DefaultStunServer;

        SharedFolders.Clear();
        foreach (var dir in Settings.SharedDirectories)
        {
            SharedFolders.Add(dir);
        }
    }

    private void RunOnUi(Action action)
    {
        if (disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private void OnCoreNetworkAdded(Network network) => RunOnUi(() =>
    {
        AttachNetwork(network);
        if (!Networks.Contains(network))
        {
            Networks.Add(network);
        }
        SelectedNetwork ??= network;
        RebuildNetworkScopedLists();
    });

    private void OnCoreNetworkRemoved(Network network) => RunOnUi(() =>
    {
        DetachNetwork(network);
        Networks.Remove(network);
        if (ReferenceEquals(SelectedNetwork, network))
        {
            SelectedNetwork = Networks.FirstOrDefault();
        }
        RebuildNetworkScopedLists();
    });

    private void OnNetworkUserChanged(Network network, Node node) => RunOnUi(() =>
    {
        RebuildMeshPeers();
        RebuildConnections();
        MapLayoutVersion++;
    });

    private void OnNetworkUpdateNodeInfo(Network network, string oldNick, Node node) => RunOnUi(() =>
    {
        RebuildMeshPeers();
        OnSelectedMapNodeChanged(SelectedMapNode);
        MapLayoutVersion++;
    });

    private void OnNetworkConnectionChanged(INodeConnection connection) => RunOnUi(() =>
    {
        RebuildConnections();
        RebuildMeshPeers();
        MapLayoutVersion++;
    });

    private void OnNetworkChatMembershipChanged(Network network, ChatEventArgs args) => RunOnUi(() =>
    {
        var convo = EnsureRoomConversation(args.Room);
        convo.Subtitle = $"{args.Room.Users.Count} member(s)";
    });

    private void OnNetworkChatMessage(ChatRoom room, Node from, string text) => RunOnUi(() =>
    {
        var convo = EnsureRoomConversation(room);
        convo.Messages.Add(new ChatMessageEntry(
            DateTime.Now.ToString("HH:mm:ss"),
            from.NickName ?? from.NodeID[..8],
            from.NodeID,
            text,
            string.Equals(from.NodeID, MeshCore.MyNodeID, StringComparison.OrdinalIgnoreCase)));
    });

    private void OnNetworkPrivateMessage(Network network, Node from, string text) => RunOnUi(() =>
    {
        var convo = EnsureDirectConversation(from);
        convo.Messages.Add(new ChatMessageEntry(
            DateTime.Now.ToString("HH:mm:ss"),
            from.NickName ?? from.NodeID[..8],
            from.NodeID,
            text,
            string.Equals(from.NodeID, MeshCore.MyNodeID, StringComparison.OrdinalIgnoreCase)));
    });

    private void OnNetworkMemoChanged(Network network, Memo memo) => RunOnUi(RebuildMemos);

    private void OnNewFileTransfer(IFileTransfer transfer) => RunOnUi(() =>
    {
        if (!transferIndex.ContainsKey(transfer))
        {
            var vm = new TransferItemViewModel(transfer);
            vm.RefreshFromModel();
            transferIndex[transfer] = vm;
            Transfers.Add(vm);
        }
    });

    private void OnFileTransferRemoved(IFileTransfer transfer) => RunOnUi(() =>
    {
        if (transferIndex.Remove(transfer, out var vm))
        {
            Transfers.Remove(vm);
        }
    });

    private void OnNearbyNodeDiscovered(NearbyNode nearby) => RunOnUi(RebuildLanPeers);

    private void OnCoreMessageSent(MessageInfo info) => AppendPacketLog("SENT", info.Message);
    private void OnCoreMessageReceived(MessageInfo info) => AppendPacketLog("RECV", info.Message);

    private void AppendPacketLog(string direction, Message? message)
    {
        if (message == null || PausePacketCapture)
        {
            return;
        }

        var packet = message.GetAssembledData();
        var flags = packet.Length > 4 ? packet[4] : (byte)0;
        var encrypted = (flags & 0x02) != 0 || Message.TypeIsEncrypted(message.Type);
        var compressed = (flags & 0x01) != 0;
        var sigHex = packet.Length >= Message.MinPacketSize
            ? Convert.ToHexString(packet, packet.Length - CryptoIdentity.SignatureSize, 12) + "..."
            : "-";
        var payloadBytes = Math.Max(0, packet.Length - Message.MinPacketSize);
        var securityBadge = $"{(encrypted ? "AEAD" : "Plain")}{(compressed ? "+LZ4" : "")}";

        var entry = new PacketLogEntry(
            DateTime.Now.ToString("HH:mm:ss.fff"),
            direction,
            message.Type.ToString(),
            ShortenId(message.From),
            message.To == Network.BroadcastNodeID ? "BROADCAST" : ShortenId(message.To),
            message.TTL,
            $"{payloadBytes} B payload",
            securityBadge,
            sigHex);

        RunOnUi(() =>
        {
            PacketLogs.Insert(0, entry);
            while (PacketLogs.Count > MaxPacketLogs)
            {
                PacketLogs.RemoveAt(PacketLogs.Count - 1);
            }
        });
    }

    private void AppendAppLog(LogLevel level, string message)
    {
        var entry = new AppLogEntry(DateTime.Now.ToString("HH:mm:ss"), level.ToString(), message);
        RunOnUi(() =>
        {
            AppLogs.Insert(0, entry);
            while (AppLogs.Count > MaxAppLogs)
            {
                AppLogs.RemoveAt(AppLogs.Count - 1);
            }
        });
    }

    private void RefreshPeriodicState()
    {
        LocalTcpPort = MeshCore.TcpListener?.LocalPort ?? Settings.TcpListenPort;
        LanDiscoveryRunning = MeshCore.LanDiscovery.IsRunning;
        foreach (var vm in Transfers)
        {
            vm.RefreshFromModel();
        }
        RebuildConnections();
        RebuildSignalingRelays();
    }

    private void RebuildNetworkScopedLists()
    {
        RebuildMeshPeers();
        RebuildMemos();
        RebuildConnections();
        RebuildTrustedPeers();
        RebuildLanPeers();
        MapLayoutVersion++;
    }

    private void RebuildMeshPeers()
    {
        MeshPeers.Clear();
        if (SelectedNetwork == null)
        {
            return;
        }

        foreach (var node in SelectedNetwork.Nodes.Values.OrderBy(n => n.NickName))
        {
            var isLocal = node == SelectedNetwork.LocalNode;
            var status = isLocal ? "Local Node" : node.IsConnectedLocally ? "Direct Peer" : "Mesh Hop";
            var keyStatus = node.FinishedKeyExchange ? "E2E Ready" : "Handshake";
            var ep = node.FirstConnectableDestination?.ToString() ?? (node.Verified ? "Trusted" : "Unverified");
            MeshPeers.Add(new PeerSummaryItem(
                node.NodeID,
                node.NickName ?? ShortenId(node.NodeID),
                $"{status} • {keyStatus}",
                ep,
                $"{node.Files} files ({TransferItemViewModel.FormatBytes(node.Bytes)})",
                node.Verified,
                node.IsConnectedLocally,
                node));
        }
    }

    private void RebuildMemos()
    {
        Memos.Clear();
        if (SelectedNetwork == null)
        {
            return;
        }

        foreach (var memo in SelectedNetwork.Memos.OrderByDescending(m => m.CreatedOn))
        {
            var valid = memo.Verify();
            Memos.Add(new MemoItemViewModel(
                memo.ID ?? string.Empty,
                memo.Subject ?? "(No Subject)",
                memo.Node?.NickName ?? ShortenId(memo.Node?.NodeID),
                memo.Node?.NodeID ?? string.Empty,
                memo.CreatedOn.ToLocalTime().ToString("g"),
                memo.Text ?? string.Empty,
                valid ? "Ed25519 Verified" : "Invalid Signature",
                valid,
                memo));
        }
    }

    private void RebuildConnections()
    {
        ActiveConnections.Clear();
        if (SelectedNetwork == null)
        {
            return;
        }

        foreach (var conn in SelectedNetwork.LocalConnections)
        {
            var remoteNick = conn.NodeRemote?.NickName ?? conn.RemoteNodeInfo?.Identifier ?? "Handshaking...";
            var remoteId = conn.NodeRemote?.NodeID ?? conn.RemoteNodeInfo?.NodeId ?? string.Empty;
            var transportName = conn.Transport is WebRtcTransport ? "WebRTC DataChannel" : "TCP / X25519";
            ActiveConnections.Add(new ConnectionItemViewModel(
                remoteNick,
                remoteId,
                conn.RemoteAddress ?? "unknown",
                transportName,
                conn.Incoming ? "Inbound" : "Outbound",
                conn.ConnectionState.ToString(),
                conn.Latency > 0 ? $"{conn.Latency:0} ms" : "-",
                conn));
        }
    }

    private void RebuildTrustedPeers()
    {
        TrustedPeers.Clear();
        if (SelectedNetwork == null)
        {
            return;
        }

        foreach (var trusted in SelectedNetwork.TrustedNodes.Values.OrderBy(t => t.Identifier))
        {
            TrustedPeers.Add(new TrustedPeerItemViewModel(
                trusted.Identifier ?? ShortenId(trusted.NodeId),
                trusted.NodeId,
                $"Auto:{(trusted.AllowAutoConnect ? "Yes" : "No")} Files:{(trusted.AllowSharedFiles ? "Yes" : "No")}",
                trusted));
        }
    }

    private void RebuildLanPeers()
    {
        LanPeers.Clear();
        foreach (var peer in MeshCore.LanDiscovery.DiscoveredPeers)
        {
            LanPeers.Add(new LanPeerItemViewModel(
                peer.NickName,
                peer.NodeId,
                $"{peer.Address}:{peer.Port}",
                "Signed Beacon",
                peer));
        }
    }

    private void RebuildSignalingRelays()
    {
        SignalingRelays.Clear();
        foreach (var relay in MeshCore.SignalingService.Relays)
        {
            var kind = relay switch
            {
                NostrSignalingRelay => "Nostr Relay",
                WebTorrentTrackerRelay => "WebTorrent Tracker",
                InMemorySignalingRelay => "In-Memory Hub",
                _ => relay.GetType().Name
            };
            SignalingRelays.Add(new SignalingRelayItemViewModel(relay.Name, kind, relay.IsConnected));
        }
    }

    private void RebuildTransfers()
    {
        Transfers.Clear();
        transferIndex.Clear();
        foreach (var transfer in MeshCore.FileTransferManager.Transfers)
        {
            var vm = new TransferItemViewModel(transfer);
            vm.RefreshFromModel();
            transferIndex[transfer] = vm;
            Transfers.Add(vm);
        }
    }

    private ChatConversationItem EnsureRoomConversation(ChatRoom room)
    {
        var key = $"room:{room.Id}";
        var existing = ChatConversations.FirstOrDefault(c => c.Key == key);
        if (existing != null)
        {
            return existing;
        }

        var item = new ChatConversationItem
        {
            Key = key,
            Title = $"# {room.Name}",
            Kind = "Room",
            RoomRef = room,
            Subtitle = $"{room.Users.Count} member(s)"
        };
        ChatConversations.Add(item);
        SelectedConversation ??= item;
        return item;
    }

    private ChatConversationItem EnsureDirectConversation(Node node)
    {
        var key = $"dm:{node.NodeID}";
        var existing = ChatConversations.FirstOrDefault(c => c.Key == key);
        if (existing != null)
        {
            return existing;
        }

        var item = new ChatConversationItem
        {
            Key = key,
            Title = $"@ {node.NickName ?? ShortenId(node.NodeID)}",
            Kind = "DM",
            DirectNodeRef = node,
            Subtitle = ShortenId(node.NodeID)
        };
        ChatConversations.Add(item);
        SelectedConversation ??= item;
        return item;
    }

    [RelayCommand]
    private void SelectSection(int index)
    {
        SelectedSectionIndex = index;
    }

    [RelayCommand]
    private void RefreshAll()
    {
        LocalNickName = Settings.NickName;
        LocalNodeId = MeshCore.MyNodeID ?? string.Empty;
        LocalTcpPort = MeshCore.TcpListener?.LocalPort ?? Settings.TcpListenPort;
        GenerateInvite();
        RebuildNetworkScopedLists();
        RefreshPeriodicState();
        StatusBanner = "Mesh state refreshed.";
    }

    [RelayCommand]
    private void GenerateInvite()
    {
        if (MeshCore.Identity == null)
        {
            return;
        }

        var pub = new PublicKey(Settings.NickName, MeshCore.Identity.NodeId);
        var netName = SelectedNetwork?.NetworkName ?? "Meshwork";
        var port = MeshCore.TcpListener?.LocalPort > 0 ? MeshCore.TcpListener.LocalPort : Settings.TcpListenPort;
        MyInviteUri = pub.ToInviteUri(netName, $"127.0.0.1:{port}");
    }

    [RelayCommand]
    private void ImportInvite()
    {
        if (SelectedNetwork == null)
        {
            StatusBanner = "No active network selected.";
            return;
        }

        var raw = InviteOrKeyInput?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            StatusBanner = "Enter a meshwork://invite/... URI, armored public key, or 64-char Ed25519 NodeID.";
            return;
        }

        try
        {
            PublicKey pub;
            if (CryptoIdentity.IsValidNodeId(raw))
            {
                var nick = string.IsNullOrWhiteSpace(PeerNickNameInput) ? $"Peer-{raw[..8]}" : PeerNickNameInput.Trim();
                pub = new PublicKey(nick, raw.ToUpperInvariant());
            }
            else
            {
                pub = PublicKey.ParseInviteOrArmored(raw);
            }

            if (!string.IsNullOrWhiteSpace(PeerNickNameInput))
            {
                pub.Nickname = PeerNickNameInput.Trim();
            }

            var trusted = new TrustedNodeInfo(pub);
            SelectedNetwork.AddTrustedNode(trusted);
            Settings.SyncNetworkInfoAndSave(MeshCore);
            RebuildTrustedPeers();

            if (!string.IsNullOrWhiteSpace(pub.EndpointHint))
            {
                var parts = pub.EndpointHint.Split(':', StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && int.TryParse(parts[1], out var hintPort))
                {
                    ConnectAddressInput = parts[0];
                    ConnectPortInput = hintPort;
                }
            }

            InviteOrKeyInput = string.Empty;
            PeerNickNameInput = string.Empty;
            StatusBanner = $"Trusted peer added: {trusted.Identifier} ({ShortenId(trusted.NodeId)}).";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Import failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ConnectTcp()
    {
        if (SelectedNetwork == null)
        {
            StatusBanner = "No active network selected.";
            return;
        }

        if (!IPAddress.TryParse(ConnectAddressInput?.Trim(), out var ip))
        {
            StatusBanner = "Enter a valid IPv4/IPv6 address to connect.";
            return;
        }

        try
        {
            var transport = new TcpTransport(ip, ConnectPortInput, ConnectionType.NodeConnection);
            SelectedNetwork.ConnectTo(transport);
            StatusBanner = $"Connecting via TCP to {ip}:{ConnectPortInput}...";
        }
        catch (Exception ex)
        {
            StatusBanner = $"TCP connect error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ConnectWebRtcAsync()
    {
        if (SelectedNetwork == null)
        {
            StatusBanner = "No active network selected.";
            return;
        }

        var targetNode = SelectedMapNode ?? SelectedPeer?.NodeRef;
        if (targetNode == null || targetNode == SelectedNetwork.LocalNode)
        {
            StatusBanner = "Select a remote peer first to initiate a WebRTC DataChannel.";
            return;
        }

        try
        {
            await MeshCore.SignalingService.StartAsync();
            await MeshCore.SignalingService.RegisterNetworkAsync(SelectedNetwork);
            await MeshCore.SignalingService.InitiatePeerConnectionAsync(SelectedNetwork, targetNode.NodeID);
            StatusBanner = $"Sent encrypted WebRTC offer to {targetNode.NickName}.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"WebRTC connect failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenDirectMessage()
    {
        if (SelectedNetwork == null)
        {
            return;
        }

        var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
        if (target == null || target == SelectedNetwork.LocalNode)
        {
            StatusBanner = "Select a remote peer first.";
            return;
        }

        SelectedConversation = EnsureDirectConversation(target);
        SelectedSectionIndex = 1;
    }

    [RelayCommand]
    private void BrowseSelectedPeer()
    {
        if (SelectedNetwork == null)
        {
            return;
        }

        var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
        if (target == null)
        {
            return;
        }

        var path = target == SelectedNetwork.LocalNode
            ? "/local"
            : PathUtil.Join($"/{SelectedNetwork.NetworkID}", target.NodeID);
        SelectedSectionIndex = 3;
        BrowseDirectory(path);
    }

    [RelayCommand]
    private void RemoveSelectedTrustedPeer()
    {
        if (SelectedNetwork == null || SelectedTrustedPeer == null)
        {
            return;
        }

        if (SelectedNetwork.RemoveTrustedNode(SelectedTrustedPeer.NodeId))
        {
            Settings.SyncNetworkInfoAndSave(MeshCore);
            RebuildTrustedPeers();
            RebuildMeshPeers();
            StatusBanner = $"Removed trust for {SelectedTrustedPeer.Identifier}.";
        }
    }

    [RelayCommand]
    private void DisconnectSelectedConnection()
    {
        if (SelectedConnection == null)
        {
            return;
        }

        SelectedConnection.ConnectionRef.Disconnect();
        RebuildConnections();
        StatusBanner = $"Disconnected {SelectedConnection.RemoteNick}.";
    }

    [RelayCommand]
    private void JoinOrCreateChat()
    {
        if (SelectedNetwork == null || string.IsNullOrWhiteSpace(JoinRoomName))
        {
            return;
        }

        var roomName = JoinRoomName.Trim();
        var password = string.IsNullOrEmpty(JoinRoomPassword) ? null : JoinRoomPassword;
        SelectedNetwork.JoinOrCreateChat(roomName, password);

        var room = SelectedNetwork.ChatRooms.FirstOrDefault(r => string.Equals(r.Name, roomName, StringComparison.OrdinalIgnoreCase));
        if (room != null)
        {
            SelectedConversation = EnsureRoomConversation(room);
        }
        StatusBanner = $"Joined chat room '{roomName}'.";
    }

    [RelayCommand]
    private void LeaveSelectedChat()
    {
        if (SelectedNetwork == null || SelectedConversation?.RoomRef == null)
        {
            return;
        }

        var room = SelectedConversation.RoomRef;
        SelectedNetwork.LeaveChat(room);
        ChatConversations.Remove(SelectedConversation);
        SelectedConversation = ChatConversations.FirstOrDefault();
        StatusBanner = $"Left chat room '{room.Name}'.";
    }

    [RelayCommand]
    private void SendChatOrDm()
    {
        if (SelectedNetwork == null || SelectedConversation == null || string.IsNullOrWhiteSpace(ChatMessageText))
        {
            return;
        }

        var text = ChatMessageText.Trim();
        if (SelectedConversation.RoomRef != null)
        {
            SelectedNetwork.SendChatMessage(SelectedConversation.RoomRef, text);
            SelectedConversation.Messages.Add(new ChatMessageEntry(
                DateTime.Now.ToString("HH:mm:ss"),
                Settings.NickName,
                MeshCore.MyNodeID,
                text,
                IsLocal: true));
        }
        else if (SelectedConversation.DirectNodeRef != null)
        {
            SelectedNetwork.SendPrivateMessage(SelectedConversation.DirectNodeRef, text);
            SelectedConversation.Messages.Add(new ChatMessageEntry(
                DateTime.Now.ToString("HH:mm:ss"),
                Settings.NickName,
                MeshCore.MyNodeID,
                text,
                IsLocal: true));
        }

        ChatMessageText = string.Empty;
    }

    [RelayCommand]
    private void PostMemo()
    {
        if (SelectedNetwork == null || string.IsNullOrWhiteSpace(NewMemoSubject) || string.IsNullOrWhiteSpace(NewMemoText))
        {
            StatusBanner = "Enter both memo subject and body.";
            return;
        }

        var memo = new Memo(SelectedNetwork)
        {
            Subject = NewMemoSubject.Trim(),
            Text = NewMemoText.Trim()
        };
        memo.Sign();
        SelectedNetwork.PostMemo(memo);
        NewMemoSubject = string.Empty;
        NewMemoText = string.Empty;
        RebuildMemos();
        StatusBanner = "Signed and broadcast memo.";
    }

    [RelayCommand]
    private void DeleteSelectedMemo()
    {
        if (SelectedNetwork == null || SelectedMemo == null)
        {
            return;
        }

        SelectedNetwork.DeleteMemo(SelectedMemo.MemoRef);
        RebuildMemos();
        StatusBanner = $"Deleted memo '{SelectedMemo.Subject}'.";
    }

    [RelayCommand]
    private void BrowseRoot() => BrowseDirectory("/");

    [RelayCommand]
    private void BrowseLocal() => BrowseDirectory("/local");

    [RelayCommand]
    private void BrowseUp()
    {
        if (string.IsNullOrWhiteSpace(CurrentBrowsePath) || CurrentBrowsePath == "/")
        {
            return;
        }

        var parts = CurrentBrowsePath.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parent = parts.Length <= 1 ? "/" : "/" + string.Join("/", parts.Take(parts.Length - 1));
        BrowseDirectory(parent);
    }

    [RelayCommand]
    private void NavigateToPath() => BrowseDirectory(CurrentBrowsePath);

    [RelayCommand]
    private void OpenSelectedDirectory()
    {
        if (SelectedBrowseItem?.IsDirectory == true)
        {
            BrowseDirectory(SelectedBrowseItem.FullPath);
        }
    }

    [RelayCommand]
    private void DownloadSelectedFile()
    {
        if (SelectedBrowseItem?.FileRef is RemoteFile remoteFile)
        {
            remoteFile.Network.DownloadFile(remoteFile.Node, remoteFile);
            SelectedSectionIndex = 5;
            StatusBanner = $"Started chunked download for '{remoteFile.Name}'.";
        }
        else if (SelectedBrowseItem != null && !SelectedBrowseItem.IsDirectory)
        {
            StatusBanner = "Cannot download your own local shared file.";
        }
    }

    public void BrowseDirectory(string path)
    {
        var cleanPath = string.IsNullOrWhiteSpace(path) ? "/" : PathUtil.CleanPath(path);
        CurrentBrowsePath = cleanPath;

        MeshCore.FileSystem.BeginGetDirectory(cleanPath, directory =>
        {
            RunOnUi(() =>
            {
                BrowseItems.Clear();
                if (directory == null)
                {
                    StatusBanner = $"Directory not found: {cleanPath}";
                    return;
                }

                CurrentBrowsePath = directory.FullPath ?? cleanPath;
                foreach (var dir in directory.Directories.OrderBy(d => d.Name))
                {
                    BrowseItems.Add(new FileBrowserItemViewModel(
                        dir.Name,
                        dir.FullPath,
                        $"{dir.DirectoryCount} dir / {dir.FileCount} file",
                        "Directory",
                        true,
                        string.Empty,
                        dir,
                        null));
                }

                foreach (var file in directory.Files.OrderBy(f => f.Name))
                {
                    BrowseItems.Add(new FileBrowserItemViewModel(
                        file.Name,
                        file.FullPath,
                        TransferItemViewModel.FormatBytes(file.Size),
                        file.Type ?? "File",
                        false,
                        file.InfoHash ?? string.Empty,
                        null,
                        file));
                }
            });
        });
    }

    [RelayCommand]
    private void RunSearch()
    {
        if (SelectedNetwork == null || string.IsNullOrWhiteSpace(SearchQuery))
        {
            return;
        }

        if (activeSearch != null)
        {
            activeSearch.NewResults -= OnSearchNewResults;
        }

        SearchResults.Clear();
        activeSearch = MeshCore.FileSearchManager.NewFileSearch(SearchQuery.Trim(), SelectedNetwork.NetworkID);
        activeSearch.NewResults += OnSearchNewResults;
        StatusBanner = $"Searching mesh for '{SearchQuery.Trim()}'...";
    }

    private void OnSearchNewResults(FileSearch search, SearchResult[] results)
    {
        RunOnUi(() =>
        {
            foreach (var r in results)
            {
                SearchResults.Add(new SearchResultItemViewModel(
                    r.Name,
                    r.Node.NickName ?? ShortenId(r.Node.NodeID),
                    r.Size >= 0 ? TransferItemViewModel.FormatBytes(r.Size) : "-",
                    r.Type.ToString(),
                    r.FullPath,
                    r.InfoHash ?? string.Empty,
                    r));
            }
        });
    }

    [RelayCommand]
    private void ClearSearch()
    {
        if (activeSearch != null)
        {
            activeSearch.NewResults -= OnSearchNewResults;
            activeSearch = null;
        }
        SearchResults.Clear();
        SearchQuery = string.Empty;
    }

    [RelayCommand]
    private void DownloadSelectedSearchResult()
    {
        if (SelectedSearchResult == null || SelectedSearchResult.ResultRef.Type != SearchResultType.File)
        {
            StatusBanner = "Select a file search result to download.";
            return;
        }

        SelectedSearchResult.ResultRef.Download();
        SelectedSectionIndex = 5;
        StatusBanner = $"Requested chunked transfer for '{SelectedSearchResult.Name}'.";
    }

    [RelayCommand]
    private void PauseSelectedTransfer() => SelectedTransfer?.TransferRef.Pause();

    [RelayCommand]
    private void ResumeSelectedTransfer() => SelectedTransfer?.TransferRef.Resume();

    [RelayCommand]
    private void CancelSelectedTransfer() => SelectedTransfer?.TransferRef.Cancel();

    [RelayCommand]
    private void RemoveCompletedTransfers()
    {
        var completed = Transfers
            .Where(t => t.TransferRef.Status is FileTransferStatus.Completed or FileTransferStatus.Canceled or FileTransferStatus.Error)
            .ToList();
        foreach (var item in completed)
        {
            MeshCore.FileTransferManager.RemoveTransfer(item.TransferRef);
        }
    }

    [RelayCommand]
    private async Task StartLanDiscoveryAsync()
    {
        if (!MeshCore.LanDiscovery.IsRunning)
        {
            MeshCore.LanDiscovery.Start();
        }
        LanDiscoveryRunning = MeshCore.LanDiscovery.IsRunning;
        await MeshCore.LanDiscovery.AnnounceNowAsync();
        RebuildLanPeers();
        StatusBanner = "Signed LAN multicast beacon broadcast.";
    }

    [RelayCommand]
    private void ConnectLanPeer()
    {
        if (SelectedNetwork == null || SelectedLanPeer == null)
        {
            return;
        }

        var transport = new TcpTransport(SelectedLanPeer.NearbyRef.Address, SelectedLanPeer.NearbyRef.Port, ConnectionType.NodeConnection);
        SelectedNetwork.ConnectTo(transport);
        StatusBanner = $"Connecting to LAN peer {SelectedLanPeer.NickName} ({SelectedLanPeer.EndpointText})...";
    }

    [RelayCommand]
    private async Task AddSignalingRelayAsync()
    {
        var url = NewRelayUrl?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        try
        {
            ISignalingRelay relay = SelectedRelayKind.StartsWith("WebTorrent", StringComparison.OrdinalIgnoreCase)
                ? new WebTorrentTrackerRelay(url)
                : new NostrSignalingRelay(url);
            MeshCore.SignalingService.AddRelay(relay);
            await MeshCore.SignalingService.StartAsync();
            if (SelectedNetwork != null)
            {
                await MeshCore.SignalingService.RegisterNetworkAsync(SelectedNetwork);
            }
            RebuildSignalingRelays();
            StatusBanner = $"Added signaling relay: {url}";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Relay error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task AnnouncePresenceAsync()
    {
        if (SelectedNetwork == null)
        {
            return;
        }

        try
        {
            await MeshCore.SignalingService.StartAsync();
            await MeshCore.SignalingService.RegisterNetworkAsync(SelectedNetwork);
            await MeshCore.SignalingService.AnnouncePresenceAsync(SelectedNetwork);
            StatusBanner = $"Announced blind presence topic for '{SelectedNetwork.NetworkName}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Presence announce failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearPacketLogs()
    {
        PacketLogs.Clear();
        AppLogs.Clear();
    }

    [RelayCommand]
    private void AddSharedFolder()
    {
        var path = NewSharedFolderPath?.Trim();
        if (string.IsNullOrEmpty(path) || SharedFolders.Contains(path))
        {
            return;
        }

        SharedFolders.Add(path);
        NewSharedFolderPath = string.Empty;
    }

    [RelayCommand]
    private void RemoveSelectedSharedFolder()
    {
        if (!string.IsNullOrEmpty(SelectedSharedFolder))
        {
            SharedFolders.Remove(SelectedSharedFolder);
        }
    }

    [RelayCommand]
    private void RescanShares()
    {
        Settings.SharedDirectories = SharedFolders.ToArray();
        Settings.LastShareScan = DateTime.MinValue;
        Settings.SaveSettings();
        MeshCore.RescanSharedDirectories();
        StatusBanner = "Rescanning shared folders...";
    }

    [RelayCommand]
    private void SaveSettings()
    {
        Settings.NickName = SettingsNickName.Trim();
        Settings.RealName = SettingsRealName.Trim();
        Settings.Email = SettingsEmail.Trim();
        Settings.TcpListenPort = SettingsTcpPort;
        Settings.CompletedDownloadDir = SettingsDownloadDir.Trim();
        Settings.IncompleteDownloadDir = SettingsIncompleteDir.Trim();
        Settings.StunServer = string.IsNullOrWhiteSpace(SettingsStunServer)
            ? SettingsBase.DefaultStunServer
            : SettingsStunServer.Trim();
        Settings.SharedDirectories = SharedFolders.ToArray();

        if (!string.IsNullOrWhiteSpace(SettingsNetworkName) && Settings.Networks.Count > 0)
        {
            Settings.Networks[0].NetworkName = SettingsNetworkName.Trim();
        }

        Settings.SyncNetworkInfoAndSave(MeshCore);
        MeshCore.ReloadSettings();
        LocalNickName = Settings.NickName;
        GenerateInvite();
        StatusBanner = "Settings saved and reloaded.";
    }

    [RelayCommand]
    private void RequestMapAutoArrange()
    {
        MapLayoutVersion++;
    }

    private static string ShortenId(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return "-";
        }
        return id.Length <= 12 ? id : id[..12];
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        refreshTimer.Stop();

        MeshCore.NetworkAdded -= OnCoreNetworkAdded;
        MeshCore.NetworkRemoved -= OnCoreNetworkRemoved;
        MeshCore.MessageSent -= OnCoreMessageSent;
        MeshCore.MessageReceived -= OnCoreMessageReceived;
        MeshCore.FileTransferManager.NewFileTransfer -= OnNewFileTransfer;
        MeshCore.FileTransferManager.FileTransferRemoved -= OnFileTransferRemoved;
        MeshCore.LanDiscovery.NearbyNodeDiscovered -= OnNearbyNodeDiscovered;

        foreach (var net in attachedNetworks.ToList())
        {
            DetachNetwork(net);
        }

        if (activeSearch != null)
        {
            activeSearch.NewResults -= OnSearchNewResults;
            activeSearch = null;
        }

        try
        {
            LoggingService.RemoveLogger(loggerName);
        }
        catch
        {
        }

        if (ownsCore)
        {
            MeshCore.Stop();
        }
    }

    private sealed class UiLogSink(string name, Action<LogLevel, string> onLog) : ILogger
    {
        public EnabledLoggingLevel EnabledLevel => EnabledLoggingLevel.All;
        public string Name { get; } = name;
        public void Log(LogLevel level, string message) => onLog(level, message);
    }
}
