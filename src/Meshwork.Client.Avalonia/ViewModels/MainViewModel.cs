using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meshwork.Backend.Core;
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
    private readonly DispatcherTimer statusBannerClearTimer;
    private readonly HashSet<Network> attachedNetworks = new();
    private readonly Dictionary<IFileTransfer, TransferItemViewModel> transferIndex = new();
    private FileSearch? activeSearch;
    private bool disposed;

    public Core MeshCore { get; }
    public AvaloniaSettings Settings { get; }
    public AvaloniaAvatarManager AvatarManager { get; }

    public ObservableCollection<NavigationSectionItem> Sections { get; } =
    [
        new(0, "Network Overview", "Mesh graph and online friends"),
        new(1, "Chats", "Encrypted chatrooms and direct messages"),
        new(2, "Memos", "Signed bulletin board notes"),
        new(3, "Browse Files", "Local and remote virtual filesystem"),
        new(4, "New Search", "Search indexed shares across the mesh"),
        new(5, "Transfers", "Chunked SHA-256 verified downloads/uploads"),
        new(6, "Connections", "TCP, WebRTC DataChannels, Trystero & LAN"),
        new(7, "Status", "Status log and live packet inspector"),
        new(8, "Preferences", "Identity, shared folders & network ports")
    ];

    public ObservableCollection<Network> Networks { get; } = new();
    public ObservableCollection<PeerSummaryItem> MeshPeers { get; } = new();
    public ObservableCollection<ChatRoomListEntry> AvailableChatRooms { get; } = new();
    public ObservableCollection<ChatConversationItem> ChatConversations { get; } = new();
    public ObservableCollection<MemoItemViewModel> Memos { get; } = new();
    public ObservableCollection<BreadcrumbSegment> BrowseBreadcrumbs { get; } = new();
    public ObservableCollection<FileBrowserItemViewModel> BrowseItems { get; } = new();
    public ObservableCollection<ActiveSearchSidebarItem> ActiveSearches { get; } = new();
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
    private bool showToolbar = true;

    [ObservableProperty]
    private bool showUsersSidebar = true;

    [ObservableProperty]
    private bool showStatusBar = true;

    [ObservableProperty]
    private bool isConnectDialogOpen;

    [ObservableProperty]
    private bool isPostMemoDialogOpen;

    [ObservableProperty]
    private bool isJoinChatDialogOpen;

    [ObservableProperty]
    private bool isPreferencesDialogOpen;

    [ObservableProperty]
    private bool isAboutDialogOpen;

    [ObservableProperty]
    private int selectedStatusSubTabIndex;

    [ObservableProperty]
    private int selectedConnectionsSubTabIndex;

    [ObservableProperty]
    private bool isShowingChatroomList = true;

    [ObservableProperty]
    private Network? selectedNetwork;

    [ObservableProperty]
    private Node? selectedMapNode;

    [ObservableProperty]
    private PeerSummaryItem? selectedPeer;

    [ObservableProperty]
    private ChatRoomListEntry? selectedChatRoomEntry;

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
    private SignalingRelayItemViewModel? selectedSignalingRelay;

    [ObservableProperty]
    private bool selectedTrustedAllowAutoConnect;

    [ObservableProperty]
    private bool selectedTrustedAllowSharedFiles;

    [ObservableProperty]
    private bool selectedTrustedAllowNetworkInfo;

    [ObservableProperty]
    private string? selectedSharedFolder;

    [ObservableProperty]
    private string statusBanner = string.Empty;

    [ObservableProperty]
    private string statusSummary = "Ready";

    [ObservableProperty]
    private string localNickName = string.Empty;

    [ObservableProperty]
    private string localNodeId = string.Empty;

    [ObservableProperty]
    private int localTcpPort;

    [ObservableProperty]
    private string myInviteUri = string.Empty;

    [ObservableProperty]
    private string peerSummaryHeader = "Select a user to message or browse";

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
    private string toolbarSearchText = string.Empty;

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
    public bool IsAnyDialogOpen => IsConnectDialogOpen || IsPostMemoDialogOpen || IsJoinChatDialogOpen || IsPreferencesDialogOpen || IsAboutDialogOpen;
    public bool HasActiveConversation => !IsShowingChatroomList && SelectedConversation != null;

    public bool HasSelectedPeer => (SelectedMapNode ?? SelectedPeer?.NodeRef) != null;

    public bool CanMessageSelectedPeer
    {
        get
        {
            var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
            return SelectedNetwork != null && target != null && target != SelectedNetwork.LocalNode;
        }
    }

    public bool CanConnectSelectedPeer
    {
        get
        {
            var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
            return SelectedNetwork != null &&
                   target != null &&
                   target != SelectedNetwork.LocalNode &&
                   !target.IsConnectedLocally;
        }
    }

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

        statusBannerClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        statusBannerClearTimer.Tick += (_, _) =>
        {
            statusBannerClearTimer.Stop();
            StatusBanner = string.Empty;
        };

        SubscribeCoreEvents();
        SyncInitialState();

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        refreshTimer.Tick += (_, _) => RefreshPeriodicState();
        refreshTimer.Start();
    }

    partial void OnStatusBannerChanged(string value)
    {
        if (statusBannerClearTimer == null)
        {
            return;
        }
        statusBannerClearTimer.Stop();
        if (!string.IsNullOrEmpty(value) && !disposed)
        {
            statusBannerClearTimer.Start();
        }
    }

    private static Core CreateDefaultCore(out AvaloniaSettings settings, out AvaloniaAvatarManager avatars)
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MeshworkAvalonia");
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            dataDir = Path.Combine(Path.GetTempPath(), "MeshworkAvalonia");
        }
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

    partial void OnIsConnectDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsPostMemoDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsJoinChatDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsPreferencesDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsAboutDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));

    partial void OnIsShowingChatroomListChanged(bool value)
    {
        UpdateActiveConversationTabFlags();
        OnPropertyChanged(nameof(HasActiveConversation));
    }

    partial void OnSelectedConversationChanged(ChatConversationItem? value)
    {
        if (value != null)
        {
            IsShowingChatroomList = false;
        }
        UpdateActiveConversationTabFlags();
        OnPropertyChanged(nameof(HasActiveConversation));
    }

    private void UpdateActiveConversationTabFlags()
    {
        foreach (var convo in ChatConversations)
        {
            convo.IsActive = !IsShowingChatroomList && ReferenceEquals(convo, SelectedConversation);
        }
    }

    partial void OnSelectedTrustedPeerChanged(TrustedPeerItemViewModel? value)
    {
        if (value == null)
        {
            SelectedTrustedAllowAutoConnect = false;
            SelectedTrustedAllowSharedFiles = false;
            SelectedTrustedAllowNetworkInfo = false;
            return;
        }

        SelectedTrustedAllowAutoConnect = value.TrustedRef.AllowAutoConnect;
        SelectedTrustedAllowSharedFiles = value.TrustedRef.AllowSharedFiles;
        SelectedTrustedAllowNetworkInfo = value.TrustedRef.AllowNetworkInfo;
    }

    partial void OnSelectedPeerChanged(PeerSummaryItem? value)
    {
        if (value != null && !ReferenceEquals(SelectedMapNode, value.NodeRef))
        {
            SelectedMapNode = value.NodeRef;
        }
        NotifyPeerActionStates();
    }

    partial void OnSelectedMapNodeChanged(Node? value)
    {
        if (value == null)
        {
            PeerSummaryHeader = "Select a user to message or browse";
            if (SelectedPeer != null)
            {
                SelectedPeer = null;
            }
            NotifyPeerActionStates();
            return;
        }

        var verified = value.Verified ? "Ed25519 Verified" : "Unverified";
        var routeSuffix = string.Empty;
        if (SelectedNetwork != null && value != SelectedNetwork.LocalNode)
        {
            var route = SelectedNetwork.GetBestPath(value.NodeID);
            if (route != null)
            {
                routeSuffix = $" • {route.HopCount} hop{(route.HopCount == 1 ? "" : "s")}";
            }
        }
        PeerSummaryHeader = $"{value.NickName} • {verified}{routeSuffix}";
        SelectedPeer = MeshPeers.FirstOrDefault(p => string.Equals(p.NodeId, value.NodeID, StringComparison.OrdinalIgnoreCase));
        NotifyPeerActionStates();
    }

    private void NotifyPeerActionStates()
    {
        OnPropertyChanged(nameof(HasSelectedPeer));
        OnPropertyChanged(nameof(CanMessageSelectedPeer));
        OnPropertyChanged(nameof(CanConnectSelectedPeer));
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
        MeshCore.SignalingService.SignalingStatusChanged += OnSignalingStatusChanged;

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
        network.ReceivedKey += OnNetworkReceivedKey;
        network.ReceivedChatInvite += OnNetworkReceivedChatInvite;
        network.ReceivedNonCriticalError += OnNetworkNonCriticalError;
        network.ReceivedCriticalError += OnNetworkCriticalError;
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
        network.ReceivedKey -= OnNetworkReceivedKey;
        network.ReceivedChatInvite -= OnNetworkReceivedChatInvite;
        network.ReceivedNonCriticalError -= OnNetworkNonCriticalError;
        network.ReceivedCriticalError -= OnNetworkCriticalError;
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
        UpdateStatusSummary();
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
        UpdateStatusSummary();
        MapLayoutVersion++;
    });

    private void OnNetworkUpdateNodeInfo(Network network, string oldNick, Node node) => RunOnUi(() =>
    {
        RebuildMeshPeers();
        OnSelectedMapNodeChanged(SelectedMapNode);
        UpdateStatusSummary();
        MapLayoutVersion++;
    });

    private void OnNetworkConnectionChanged(INodeConnection connection) => RunOnUi(() =>
    {
        RebuildConnections();
        RebuildMeshPeers();
        NotifyPeerActionStates();
        UpdateStatusSummary();
        MapLayoutVersion++;
    });

    private void OnNetworkChatMembershipChanged(Network network, ChatEventArgs args) => RunOnUi(() =>
    {
        RebuildChatRooms();
        var convo = EnsureRoomConversation(args.Room);
        UpdateRoomConversationMembers(convo, args.Room);
    });

    private bool OnNetworkReceivedKey(Network network, ReceivedKeyEventArgs args)
    {
        var who = args.Key.Info ?? args.Node?.NickName ?? "unknown peer";
        RunOnUi(() => StatusBanner = $"Received public key from {who} — review in Connections → Trusted Friends.");
        return false;
    }

    private void OnNetworkReceivedChatInvite(Network network, Node inviteFrom, ChatRoom room, ChatInviteInfo invitation)
    {
        RunOnUi(() => StatusBanner = $"{inviteFrom?.NickName ?? "A peer"} invited you to chatroom {room?.Name ?? invitation.RoomName}.");
    }

    private void OnNetworkNonCriticalError(Network network, Node from, MeshworkError error)
    {
        RunOnUi(() => StatusBanner = $"Notice from {from?.NickName ?? "mesh"}: {error?.Message}");
    }

    private void OnNetworkCriticalError(INodeConnection errorFrom, MeshworkError error)
    {
        RunOnUi(() => StatusBanner = $"Connection error: {error?.Message}");
    }

    private void OnNetworkChatMessage(ChatRoom room, Node from, string text) => RunOnUi(() =>
    {
        RebuildChatRooms();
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
            ? Convert.ToHexString(packet, packet.Length - CryptoIdentity.SignatureSize, 12) + "…"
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
            $"{payloadBytes} B",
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
        UpdateStatusSummary();
    }

    private void UpdateStatusSummary()
    {
        var net = SelectedNetwork;
        if (net == null)
        {
            StatusSummary = "No networks configured";
            return;
        }

        var users = net.Nodes.Count;
        var totalFiles = net.CountTotalSharedFiles();
        var totalBytes = net.CountTotalSharedBytes();
        var links = net.ReadyLocalConnections.Length;
        StatusSummary = $"{net.NetworkName}: {users} user{(users == 1 ? "" : "s")} online ({links} direct link{(links == 1 ? "" : "s")}) • {totalFiles:N0} files shared ({TransferItemViewModel.FormatBytes(totalBytes)})";
    }

    private void RebuildNetworkScopedLists()
    {
        RebuildMeshPeers();
        RebuildChatRooms();
        RebuildMemos();
        RebuildConnections();
        RebuildTrustedPeers();
        RebuildLanPeers();
        UpdateStatusSummary();
        MapLayoutVersion++;
    }

    private void RebuildMeshPeers()
    {
        MeshPeers.Clear();
        if (SelectedNetwork == null)
        {
            return;
        }

        foreach (var node in SelectedNetwork.Nodes.Values.OrderBy(n => n != SelectedNetwork.LocalNode).ThenBy(n => n.NickName))
        {
            var isLocal = node == SelectedNetwork.LocalNode;
            var status = isLocal
                ? "Local Node"
                : node.IsConnectedLocally
                    ? "Direct Peer"
                    : "Mesh Hop";
            var stats = node.Files > 0
                ? $"{node.Files:N0} Files ({TransferItemViewModel.FormatBytes(node.Bytes)})"
                : (isLocal || node.FinishedKeyExchange ? "No shared files" : "Handshaking…");
            var ep = node.FirstConnectableDestination?.ToString() ?? (node.Verified ? "Verified" : "Untrusted");
            MeshPeers.Add(new PeerSummaryItem(
                node.NodeID,
                isLocal ? $"{node.NickName} (You)" : (node.NickName ?? ShortenId(node.NodeID)),
                status,
                ep,
                stats,
                node.Verified,
                node.IsConnectedLocally,
                node));
        }
    }

    private void RebuildChatRooms()
    {
        AvailableChatRooms.Clear();
        if (SelectedNetwork == null)
        {
            return;
        }

        foreach (var room in SelectedNetwork.ChatRooms.OrderBy(r => r.Name))
        {
            AvailableChatRooms.Add(new ChatRoomListEntry(
                room.Id,
                room.Name,
                SelectedNetwork.NetworkName,
                room.Users.Count,
                room.HasPassword,
                room.InRoom,
                room));
        }
    }

    private void RebuildMemos()
    {
        var previousId = SelectedMemo?.Id;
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

        if (!string.IsNullOrEmpty(previousId))
        {
            SelectedMemo = Memos.FirstOrDefault(m => string.Equals(m.Id, previousId, StringComparison.Ordinal));
        }
    }

    private void RebuildConnections()
    {
        var previousConn = SelectedConnection?.ConnectionRef;
        ActiveConnections.Clear();
        if (SelectedNetwork == null)
        {
            return;
        }

        foreach (var conn in SelectedNetwork.LocalConnections)
        {
            var remoteNick = conn.NodeRemote?.NickName ?? conn.RemoteNodeInfo?.Identifier ?? "Handshaking…";
            var remoteId = conn.NodeRemote?.NodeID ?? conn.RemoteNodeInfo?.NodeId ?? string.Empty;
            var transportName = conn.Transport is WebRtcTransport ? "WebRTC DataChannel" : "TCP / X25519";
            var latencyText = conn.Latency > 0 ? $"{conn.Latency:0} ms" : "-";
            var info = $"{remoteNick} ({(conn.Incoming ? "Inbound" : "Outbound")}, {latencyText})";
            ActiveConnections.Add(new ConnectionItemViewModel(
                remoteNick,
                remoteId,
                conn.RemoteAddress ?? "unknown",
                transportName,
                conn.Incoming ? "Inbound" : "Outbound",
                conn.Incoming,
                conn.ConnectionState.ToString(),
                latencyText,
                info,
                conn));
        }

        if (previousConn != null)
        {
            SelectedConnection = ActiveConnections.FirstOrDefault(c => ReferenceEquals(c.ConnectionRef, previousConn));
        }
    }

    private void RebuildTrustedPeers()
    {
        var previousId = SelectedTrustedPeer?.NodeId;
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
                $"AutoConnect: {(trusted.AllowAutoConnect ? "Yes" : "No")} • Shared Files: {(trusted.AllowSharedFiles ? "Yes" : "No")} • Network Info: {(trusted.AllowNetworkInfo ? "Yes" : "No")}",
                trusted));
        }

        if (!string.IsNullOrEmpty(previousId))
        {
            SelectedTrustedPeer = TrustedPeers.FirstOrDefault(t => string.Equals(t.NodeId, previousId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void RebuildLanPeers()
    {
        var previousId = SelectedLanPeer?.NodeId;
        LanPeers.Clear();
        foreach (var peer in MeshCore.LanDiscovery.DiscoveredPeers)
        {
            LanPeers.Add(new LanPeerItemViewModel(
                peer.NickName,
                peer.NodeId,
                $"{peer.Address}:{peer.Port}",
                "Signed UDP Beacon",
                peer));
        }

        if (!string.IsNullOrEmpty(previousId))
        {
            SelectedLanPeer = LanPeers.FirstOrDefault(p => string.Equals(p.NodeId, previousId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void RebuildSignalingRelays()
    {
        var previousRelay = SelectedSignalingRelay?.RelayRef;
        SignalingRelays.Clear();
        foreach (var relay in MeshCore.SignalingService.Relays)
        {
            var kind = relay switch
            {
                NostrSignalingRelay => "Nostr Relay",
                WebTorrentTrackerRelay => "WebTorrent Tracker",
                InMemorySignalingRelay => "In-Memory Relay",
                _ => relay.GetType().Name
            };
            SignalingRelays.Add(new SignalingRelayItemViewModel(relay.Name, kind, relay.IsConnected, relay));
        }

        if (previousRelay != null)
        {
            SelectedSignalingRelay = SignalingRelays.FirstOrDefault(r => ReferenceEquals(r.RelayRef, previousRelay));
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
            UpdateRoomConversationMembers(existing, room);
            return existing;
        }

        var displayTitle = room.Name.StartsWith('#') ? room.Name : $"#{room.Name}";
        var item = new ChatConversationItem
        {
            Key = key,
            Title = displayTitle,
            Kind = "Room",
            RoomRef = room
        };
        UpdateRoomConversationMembers(item, room);
        ChatConversations.Add(item);
        return item;
    }

    private static void UpdateRoomConversationMembers(ChatConversationItem convo, ChatRoom room)
    {
        var displayTitle = room.Name.StartsWith('#') ? room.Name : $"#{room.Name}";
        var members = room.Users.Values
            .Select(n => n.NickName ?? ShortenId(n.NodeID))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        convo.Subtitle = $"{members.Count} user{(members.Count == 1 ? "" : "s")} in {displayTitle}";
        convo.RoomMembers.Clear();
        foreach (var member in members)
        {
            convo.RoomMembers.Add(member);
        }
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
            Title = node.NickName ?? ShortenId(node.NodeID),
            Kind = "DM",
            DirectNodeRef = node,
            Subtitle = $"Direct encrypted chat ({ShortenId(node.NodeID)})"
        };
        ChatConversations.Add(item);
        return item;
    }

    [RelayCommand]
    private void SelectSection(int index)
    {
        SelectedSectionIndex = index;
    }

    [RelayCommand]
    private void SelectPage(string? indexText)
    {
        if (int.TryParse(indexText, out var idx))
        {
            SelectedSectionIndex = idx;
        }
    }

    [RelayCommand]
    private void CloseAllDialogs()
    {
        IsConnectDialogOpen = false;
        IsPostMemoDialogOpen = false;
        IsJoinChatDialogOpen = false;
        IsPreferencesDialogOpen = false;
        IsAboutDialogOpen = false;
    }

    [RelayCommand]
    private void OpenConnectDialog()
    {
        CloseAllDialogs();
        GenerateInvite();
        IsConnectDialogOpen = true;
    }

    [RelayCommand]
    private void OpenPostMemoDialog()
    {
        CloseAllDialogs();
        IsPostMemoDialogOpen = true;
    }

    [RelayCommand]
    private void OpenJoinChatDialog()
    {
        CloseAllDialogs();
        IsJoinChatDialogOpen = true;
    }

    [RelayCommand]
    private void OpenPreferencesDialog()
    {
        CloseAllDialogs();
        LoadSettingsFields();
        IsPreferencesDialogOpen = true;
    }

    [RelayCommand]
    private void OpenAboutDialog()
    {
        CloseAllDialogs();
        IsAboutDialogOpen = true;
    }

    [RelayCommand]
    private void ToggleToolbar() => ShowToolbar = !ShowToolbar;

    [RelayCommand]
    private void ToggleUsersSidebar() => ShowUsersSidebar = !ShowUsersSidebar;

    [RelayCommand]
    private void ToggleStatusBar() => ShowStatusBar = !ShowStatusBar;

    [RelayCommand]
    private void ShowChatroomList()
    {
        IsShowingChatroomList = true;
        SelectedConversation = null;
    }

    [RelayCommand]
    private void SelectConversation(ChatConversationItem? item)
    {
        if (item == null)
        {
            return;
        }
        IsShowingChatroomList = false;
        SelectedConversation = item;
    }

    [RelayCommand]
    private void JoinSelectedListedRoom()
    {
        if (SelectedNetwork == null || SelectedChatRoomEntry == null)
        {
            return;
        }

        var room = SelectedChatRoomEntry.RoomRef;
        if (!room.InRoom)
        {
            if (room.HasPassword)
            {
                CloseAllDialogs();
                JoinRoomName = room.Name;
                JoinRoomPassword = string.Empty;
                IsJoinChatDialogOpen = true;
                StatusBanner = $"Enter password to join protected room {room.Name}.";
                return;
            }

            try
            {
                SelectedNetwork.JoinOrCreateChat(room.Name, null);
            }
            catch (Exception ex)
            {
                StatusBanner = $"Failed to join {room.Name}: {ex.Message}";
                return;
            }
        }
        SelectedConversation = EnsureRoomConversation(room);
        IsShowingChatroomList = false;
    }

    public void SyncViewState()
    {
        LocalNickName = Settings.NickName;
        LocalNodeId = MeshCore.MyNodeID ?? string.Empty;
        LocalTcpPort = MeshCore.TcpListener?.LocalPort ?? Settings.TcpListenPort;
        GenerateInvite();
        RebuildNetworkScopedLists();
        RefreshPeriodicState();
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
        string? endpointHint = null;
        if (!System.OperatingSystem.IsBrowser())
        {
            var port = MeshCore.TcpListener?.LocalPort > 0 ? MeshCore.TcpListener.LocalPort : Settings.TcpListenPort;
            if (port > 0)
            {
                var nonLoopback = MeshCore.DestinationManager?.Destinations
                    .OfType<Meshwork.Backend.Core.Destination.IPDestination>()
                    .Select(d => d.IPAddress)
                    .FirstOrDefault(ip => ip != null && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any));

                var host = nonLoopback != null
                    ? (nonLoopback.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{nonLoopback}]" : nonLoopback.ToString())
                    : "127.0.0.1";
                endpointHint = $"{host}:{port}";
            }
        }
        MyInviteUri = pub.ToInviteUri(netName, endpointHint);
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
            StatusBanner = MeshCore.SignalingService.Relays.Length > 0
                ? $"Trusted {trusted.Identifier} ({ShortenId(trusted.NodeId)}) — searching for peer automatically…"
                : $"Trusted peer added: {trusted.Identifier} ({ShortenId(trusted.NodeId)}).";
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
            IsConnectDialogOpen = false;
            StatusBanner = $"Connecting via TCP to {ip}:{ConnectPortInput}…";
        }
        catch (Exception ex)
        {
            StatusBanner = $"TCP connect error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ConnectSelectedPeerAsync()
    {
        if (SelectedNetwork == null)
        {
            StatusBanner = "No active network selected.";
            return;
        }

        var targetNode = SelectedMapNode ?? SelectedPeer?.NodeRef;
        if (targetNode == null || targetNode == SelectedNetwork.LocalNode)
        {
            StatusBanner = "Select a remote friend first to connect.";
            return;
        }

        try
        {
            var status = await SelectedNetwork.ConnectToPeerAsync(targetNode);
            IsConnectDialogOpen = false;
            StatusBanner = status;
            NotifyPeerActionStates();
        }
        catch (Exception ex)
        {
            StatusBanner = $"Connect failed: {ex.Message}";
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
            StatusBanner = "Select a remote user first.";
            return;
        }

        SelectedConversation = EnsureDirectConversation(target);
        IsShowingChatroomList = false;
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
        var target = SelectedTrustedPeer;
        if (SelectedNetwork == null || target == null)
        {
            return;
        }

        try
        {
            if (SelectedNetwork.RemoveTrustedNode(target.NodeId))
            {
                Settings.SyncNetworkInfoAndSave(MeshCore);
                RebuildTrustedPeers();
                RebuildMeshPeers();
                StatusBanner = $"Removed trust for {target.Identifier}.";
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to remove trusted peer: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ApplyTrustedPeerPermissions()
    {
        var target = SelectedTrustedPeer;
        if (SelectedNetwork == null || target == null)
        {
            return;
        }

        try
        {
            target.TrustedRef.AllowAutoConnect = SelectedTrustedAllowAutoConnect;
            target.TrustedRef.AllowSharedFiles = SelectedTrustedAllowSharedFiles;
            target.TrustedRef.AllowNetworkInfo = SelectedTrustedAllowNetworkInfo;
            Settings.SyncNetworkInfoAndSave(MeshCore);
            RebuildTrustedPeers();
            StatusBanner = $"Updated permissions for {target.Identifier}.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to update permissions: {ex.Message}";
        }
    }

    [RelayCommand]
    private void DisconnectSelectedConnection()
    {
        var target = SelectedConnection;
        if (target == null)
        {
            return;
        }

        try
        {
            target.ConnectionRef.Disconnect();
            RebuildConnections();
            StatusBanner = $"Disconnected {target.RemoteNick}.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Disconnect failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void JoinOrCreateChat()
    {
        if (SelectedNetwork == null || string.IsNullOrWhiteSpace(JoinRoomName))
        {
            return;
        }

        var roomName = JoinRoomName.Trim();
        if (!roomName.StartsWith('#'))
        {
            roomName = "#" + roomName;
        }
        var password = string.IsNullOrEmpty(JoinRoomPassword) ? null : JoinRoomPassword;
        var expectedRoomId = string.IsNullOrEmpty(password)
            ? Meshwork.Common.Utils.SHA512Str(roomName)
            : Encryption.ComputeProtectedRoomId(roomName, Encryption.DeriveRoomMasterKey(roomName, password));

        try
        {
            var existingRoom = SelectedNetwork.ChatRooms.FirstOrDefault(r =>
                string.Equals(r.Id, expectedRoomId, StringComparison.OrdinalIgnoreCase));
            if (existingRoom == null || !existingRoom.InRoom)
            {
                SelectedNetwork.JoinOrCreateChat(roomName, password);
            }

            RebuildChatRooms();
            var room = SelectedNetwork.ChatRooms.FirstOrDefault(r =>
                string.Equals(r.Id, expectedRoomId, StringComparison.OrdinalIgnoreCase))
                ?? SelectedNetwork.ChatRooms.FirstOrDefault(r =>
                    string.Equals(r.Name, roomName, StringComparison.OrdinalIgnoreCase));

            if (room != null)
            {
                SelectedConversation = EnsureRoomConversation(room);
                IsShowingChatroomList = false;
            }
            JoinRoomPassword = string.Empty;
            IsJoinChatDialogOpen = false;
            SelectedSectionIndex = 1;
            StatusBanner = $"Joined chatroom {roomName}.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Could not join {roomName}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void LeaveSelectedChat()
    {
        if (SelectedNetwork == null || SelectedConversation == null)
        {
            return;
        }

        var toClose = SelectedConversation;
        try
        {
            if (toClose.RoomRef != null && toClose.RoomRef.InRoom)
            {
                SelectedNetwork.LeaveChat(toClose.RoomRef);
                StatusBanner = $"Left chatroom {toClose.RoomRef.Name}.";
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"Leave chat failed: {ex.Message}";
        }
        ChatConversations.Remove(toClose);
        SelectedConversation = ChatConversations.FirstOrDefault();
        if (SelectedConversation == null)
        {
            IsShowingChatroomList = true;
        }
        RebuildChatRooms();
    }

    [RelayCommand]
    private void SendChatOrDm()
    {
        if (SelectedNetwork == null || SelectedConversation == null || string.IsNullOrWhiteSpace(ChatMessageText))
        {
            return;
        }

        var text = ChatMessageText.Trim();
        try
        {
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
        catch (Exception ex)
        {
            StatusBanner = $"Send failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void PostMemo()
    {
        if (SelectedNetwork == null || string.IsNullOrWhiteSpace(NewMemoSubject) || string.IsNullOrWhiteSpace(NewMemoText))
        {
            StatusBanner = "Enter both memo subject and message.";
            return;
        }

        try
        {
            var memo = new Memo(SelectedNetwork)
            {
                Subject = NewMemoSubject.Trim(),
                Text = NewMemoText.Trim()
            };
            memo.Sign();
            SelectedNetwork.PostMemo(memo);
            NewMemoSubject = string.Empty;
            NewMemoText = string.Empty;
            IsPostMemoDialogOpen = false;
            RebuildMemos();
            SelectedMemo = Memos.FirstOrDefault();
            SelectedSectionIndex = 2;
            StatusBanner = "Signed and posted memo to mesh.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Post memo failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void DeleteSelectedMemo()
    {
        var target = SelectedMemo;
        if (SelectedNetwork == null || target == null)
        {
            return;
        }

        if (!MeshCore.IsLocalNode(target.MemoRef.Node))
        {
            StatusBanner = "You can only delete memos posted by your own node.";
            return;
        }

        try
        {
            SelectedNetwork.DeleteMemo(target.MemoRef);
            RebuildMemos();
            StatusBanner = $"Deleted memo '{target.Subject}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Delete memo failed: {ex.Message}";
        }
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
    private void NavigateBreadcrumb(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            BrowseDirectory(path);
        }
    }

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
        var item = SelectedBrowseItem;
        if (item?.FileRef is RemoteFile remoteFile)
        {
            try
            {
                remoteFile.Network.DownloadFile(remoteFile.Node, remoteFile);
                SelectedSectionIndex = 5;
                StatusBanner = $"Started download for '{remoteFile.Name}'.";
            }
            catch (Exception ex)
            {
                StatusBanner = $"Download failed: {ex.Message}";
            }
        }
        else if (item != null && !item.IsDirectory)
        {
            StatusBanner = "Cannot download your own local shared file.";
        }
    }

    public void BrowseDirectory(string path)
    {
        var cleanPath = string.IsNullOrWhiteSpace(path) ? "/" : PathUtil.CleanPath(path);
        CurrentBrowsePath = cleanPath;
        RebuildBreadcrumbs(cleanPath);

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
                RebuildBreadcrumbs(CurrentBrowsePath);

                foreach (var dir in directory.Directories.OrderBy(d => d.Name))
                {
                    var label = FriendlyDirectoryName(dir.Name);
                    BrowseItems.Add(new FileBrowserItemViewModel(
                        label,
                        dir.FullPath,
                        $"{dir.DirectoryCount} folders, {dir.FileCount} files",
                        "Folder",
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

    private string FriendlyDirectoryName(string raw)
    {
        if (string.Equals(raw, "local", StringComparison.OrdinalIgnoreCase))
        {
            return "My Shared Files";
        }
        foreach (var net in MeshCore.Networks)
        {
            if (string.Equals(net.NetworkID, raw, StringComparison.OrdinalIgnoreCase))
            {
                return net.NetworkName;
            }
            if (net.Nodes.TryGetValue(raw, out var node))
            {
                return node.NickName ?? ShortenId(node.NodeID);
            }
        }
        return raw;
    }

    private void RebuildBreadcrumbs(string cleanPath)
    {
        BrowseBreadcrumbs.Clear();
        BrowseBreadcrumbs.Add(new BreadcrumbSegment("Networks", "/"));

        var parts = cleanPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var built = string.Empty;
        foreach (var part in parts)
        {
            built += "/" + part;
            BrowseBreadcrumbs.Add(new BreadcrumbSegment(FriendlyDirectoryName(part), built));
        }
    }

    [RelayCommand]
    private void RunToolbarSearch()
    {
        if (string.IsNullOrWhiteSpace(ToolbarSearchText))
        {
            return;
        }
        SearchQuery = ToolbarSearchText.Trim();
        SelectedSectionIndex = 4;
        RunSearch();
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

        var query = SearchQuery.Trim();
        SearchResults.Clear();
        activeSearch = MeshCore.FileSearchManager.NewFileSearch(query, SelectedNetwork.NetworkID);
        activeSearch.NewResults += OnSearchNewResults;

        var existing = ActiveSearches.FirstOrDefault(s => string.Equals(s.Query, query, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            ActiveSearches.Remove(existing);
        }
        ActiveSearches.Insert(0, new ActiveSearchSidebarItem(query, query, activeSearch));
        StatusBanner = $"Searching mesh for '{query}'…";
    }

    [RelayCommand]
    private void OpenActiveSearch(ActiveSearchSidebarItem? item)
    {
        if (item == null)
        {
            return;
        }
        if (activeSearch != null && !ReferenceEquals(activeSearch, item.SearchRef))
        {
            activeSearch.NewResults -= OnSearchNewResults;
        }
        if (!ReferenceEquals(activeSearch, item.SearchRef))
        {
            activeSearch = item.SearchRef;
            activeSearch.NewResults += OnSearchNewResults;
        }

        SearchQuery = item.Query;
        SelectedSectionIndex = 4;
        SearchResults.Clear();
        foreach (var r in item.SearchRef.Results)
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
    }

    [RelayCommand]
    private void RemoveActiveSearch(ActiveSearchSidebarItem? item)
    {
        if (item == null)
        {
            return;
        }
        item.SearchRef.NewResults -= OnSearchNewResults;
        MeshCore.FileSearchManager.RemoveFileSearch(item.SearchRef);
        ActiveSearches.Remove(item);
        if (ReferenceEquals(activeSearch, item.SearchRef))
        {
            activeSearch = null;
            SearchResults.Clear();
            SearchQuery = string.Empty;
        }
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

            var idx = ActiveSearches.ToList().FindIndex(s => ReferenceEquals(s.SearchRef, search));
            if (idx >= 0)
            {
                var old = ActiveSearches[idx];
                ActiveSearches[idx] = old with { DisplayLabel = $"{old.Query} ({search.Results.Count})" };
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
        var selected = SelectedSearchResult;
        if (selected == null || selected.ResultRef.Type != SearchResultType.File)
        {
            StatusBanner = "Select a file search result to download.";
            return;
        }

        try
        {
            selected.ResultRef.Download();
            SelectedSectionIndex = 5;
            StatusBanner = $"Downloading '{selected.Name}'…";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Download failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void PauseSelectedTransfer()
    {
        try { SelectedTransfer?.TransferRef.Pause(); }
        catch (Exception ex) { StatusBanner = $"Pause failed: {ex.Message}"; }
    }

    [RelayCommand]
    private void ResumeSelectedTransfer()
    {
        try { SelectedTransfer?.TransferRef.Resume(); }
        catch (Exception ex) { StatusBanner = $"Resume failed: {ex.Message}"; }
    }

    [RelayCommand]
    private void CancelSelectedTransfer()
    {
        try { SelectedTransfer?.TransferRef.Cancel(); }
        catch (Exception ex) { StatusBanner = $"Cancel failed: {ex.Message}"; }
    }

    [RelayCommand]
    private void RemoveCompletedTransfers()
    {
        try
        {
            var completed = Transfers
                .Where(t => t.TransferRef.Status is FileTransferStatus.Completed or FileTransferStatus.Canceled or FileTransferStatus.Error)
                .ToList();
            foreach (var item in completed)
            {
                MeshCore.FileTransferManager.RemoveTransfer(item.TransferRef);
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"Clear transfers failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task StartLanDiscoveryAsync()
    {
        try
        {
            if (!MeshCore.LanDiscovery.IsRunning)
            {
                MeshCore.LanDiscovery.Start();
            }
            LanDiscoveryRunning = MeshCore.LanDiscovery.IsRunning;
            await MeshCore.LanDiscovery.AnnounceNowAsync();
            RebuildLanPeers();
            StatusBanner = "Broadcast signed LAN multicast beacon.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"LAN discovery failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ConnectLanPeer()
    {
        var target = SelectedLanPeer;
        if (SelectedNetwork == null || target == null)
        {
            return;
        }

        try
        {
            var transport = new TcpTransport(target.NearbyRef.Address, target.NearbyRef.Port, ConnectionType.NodeConnection);
            SelectedNetwork.ConnectTo(transport);
            IsConnectDialogOpen = false;
            StatusBanner = $"Connecting to LAN peer {target.NickName} ({target.EndpointText})…";
        }
        catch (Exception ex)
        {
            StatusBanner = $"LAN connect failed: {ex.Message}";
        }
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
            if (!Settings.SignalingRelays.Any(r => string.Equals(r, url, StringComparison.OrdinalIgnoreCase)))
            {
                Settings.SignalingRelays.Add(url);
                Settings.SaveSettings();
            }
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

    private void OnSignalingStatusChanged(string _)
    {
        RunOnUi(RebuildSignalingRelays);
    }

    [RelayCommand]
    private void RemoveSelectedSignalingRelay()
    {
        var target = SelectedSignalingRelay;
        if (target == null)
        {
            return;
        }

        try
        {
            MeshCore.SignalingService.RemoveRelay(target.RelayRef);
            if (Settings.SignalingRelays.RemoveAll(r =>
                string.Equals(r.TrimEnd('/'), target.RelayRef.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) > 0)
            {
                Settings.SaveSettings();
            }
            RebuildSignalingRelays();
            StatusBanner = $"Removed signaling relay: {target.Name}";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Remove relay failed: {ex.Message}";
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
    }

    [RelayCommand]
    private void ClearAppLogs()
    {
        AppLogs.Clear();
    }

    [RelayCommand]
    private void AddSharedFolder()
    {
        var path = NewSharedFolderPath?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        if (!System.OperatingSystem.IsBrowser() && !Directory.Exists(path))
        {
            StatusBanner = $"Folder does not exist: {path}";
            return;
        }
        if (SharedFolders.Contains(path))
        {
            StatusBanner = $"Folder already shared: {path}";
            return;
        }

        SharedFolders.Add(path);
        NewSharedFolderPath = string.Empty;
        StatusBanner = $"Added shared folder: {path}";
    }

    [RelayCommand]
    private void RemoveSelectedSharedFolder()
    {
        var folder = SelectedSharedFolder;
        if (!string.IsNullOrEmpty(folder))
        {
            SharedFolders.Remove(folder);
        }
    }

    [RelayCommand]
    private void RescanShares()
    {
        try
        {
            Settings.SharedDirectories = SharedFolders.ToArray();
            Settings.LastShareScan = DateTime.MinValue;
            Settings.SaveSettings();
            MeshCore.RescanSharedDirectories();
            StatusBanner = "Rescanning shared folders…";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Rescan failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveSettings()
    {
        // Snapshot prior settings so we can roll back if ReloadSettings (e.g. TCP port bind) fails.
        var prevNick = Settings.NickName;
        var prevReal = Settings.RealName;
        var prevEmail = Settings.Email;
        var prevPort = Settings.TcpListenPort;
        var prevDown = Settings.CompletedDownloadDir;
        var prevInc = Settings.IncompleteDownloadDir;
        var prevStun = Settings.StunServer;
        var prevDirs = Settings.SharedDirectories?.ToArray() ?? Array.Empty<string>();

        try
        {
            // First sync live network state (trusted nodes, memos, etc.) BEFORE mutating any network name.
            Settings.SyncNetworkInfoAndSave(MeshCore);

            var newNick = SettingsNickName.Trim();
            if (!string.IsNullOrWhiteSpace(newNick))
            {
                Settings.NickName = newNick;
            }
            Settings.RealName = SettingsRealName.Trim();
            Settings.Email = SettingsEmail.Trim();
            Settings.TcpListenPort = SettingsTcpPort;
            Settings.CompletedDownloadDir = SettingsDownloadDir.Trim();
            Settings.IncompleteDownloadDir = SettingsIncompleteDir.Trim();
            Settings.StunServer = string.IsNullOrWhiteSpace(SettingsStunServer)
                ? SettingsBase.DefaultStunServer
                : SettingsStunServer.Trim();
            Settings.SharedDirectories = SharedFolders.ToArray();

            var newNetName = SettingsNetworkName?.Trim();
            if (!string.IsNullOrWhiteSpace(newNetName))
            {
                var targetNetInfo = SelectedNetwork != null
                    ? Settings.Networks.FirstOrDefault(n => string.Equals(n.NetworkId, SelectedNetwork.NetworkID, StringComparison.OrdinalIgnoreCase))
                    : Settings.Networks.FirstOrDefault();
                if (targetNetInfo != null && !string.Equals(targetNetInfo.NetworkName, newNetName, StringComparison.Ordinal))
                {
                    targetNetInfo.NetworkName = newNetName;
                }
            }

            Settings.SaveSettings();
            MeshCore.ReloadSettings();
            LocalNickName = Settings.NickName;
            LocalTcpPort = MeshCore.TcpListener?.LocalPort ?? Settings.TcpListenPort;
            GenerateInvite();
            IsPreferencesDialogOpen = false;
            StatusBanner = "Preferences saved.";
        }
        catch (Exception ex)
        {
            Settings.NickName = prevNick;
            Settings.RealName = prevReal;
            Settings.Email = prevEmail;
            Settings.TcpListenPort = prevPort;
            Settings.CompletedDownloadDir = prevDown;
            Settings.IncompleteDownloadDir = prevInc;
            Settings.StunServer = prevStun;
            Settings.SharedDirectories = prevDirs;
            try { Settings.SaveSettings(); } catch { }
            LoadSettingsFields();
            StatusBanner = $"Failed to save preferences: {ex.Message}";
        }
    }

    private static string ShortenId(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return "-";
        }
        return id.Length <= 8 ? id : id[..8] + "…";
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        refreshTimer.Stop();
        statusBannerClearTimer.Stop();

        MeshCore.NetworkAdded -= OnCoreNetworkAdded;
        MeshCore.NetworkRemoved -= OnCoreNetworkRemoved;
        MeshCore.MessageSent -= OnCoreMessageSent;
        MeshCore.MessageReceived -= OnCoreMessageReceived;
        MeshCore.FileTransferManager.NewFileTransfer -= OnNewFileTransfer;
        MeshCore.FileTransferManager.FileTransferRemoved -= OnFileTransferRemoved;
        MeshCore.LanDiscovery.NearbyNodeDiscovered -= OnNearbyNodeDiscovered;
        MeshCore.SignalingService.SignalingStatusChanged -= OnSignalingStatusChanged;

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
