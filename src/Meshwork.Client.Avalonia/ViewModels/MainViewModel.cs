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
    public bool IsAnyDialogOpen =>
        IsConnectDialogOpen ||
        IsPostMemoDialogOpen ||
        IsJoinChatDialogOpen ||
        IsPreferencesDialogOpen ||
        IsAboutDialogOpen ||
        IsAnyParityDialogOpen ||
        IsAnyClassicDialogOpen;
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

        avatars = new AvaloniaAvatarManager(settings.DataPath);
        var platform = new CrossPlatformService();
        var core = new Core(settings, platform)
        {
            AvatarManager = avatars
        };
        core.Start();
        avatars.LoadLocalAvatar(core);
        return core;
    }

    partial void OnSelectedSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsOverviewSelected));
        OnPropertyChanged(nameof(IsChatsSelected));
        OnPropertyChanged(nameof(IsMemosSelected));
        OnPropertyChanged(nameof(IsFileBrowserSelected));
        OnPropertyChanged(nameof(IsFileSearchSelected));
        OnPropertyChanged(nameof(IsNewSearchPageVisible));
        OnPropertyChanged(nameof(IsSearchResultsPageVisible));
        OnPropertyChanged(nameof(IsTransfersSelected));
        OnPropertyChanged(nameof(IsConnectionsSelected));
        OnPropertyChanged(nameof(IsPacketInspectorSelected));
        OnPropertyChanged(nameof(IsSettingsSelected));
        MarkConversationReadIfVisible(SelectedConversation);
        RefreshClassicSidebarCounts();
    }

    partial void OnJoinRoomNameChanged(string value) => OnPropertyChanged(nameof(CanJoinChatroom));
    partial void OnJoinRoomPasswordChanged(string value) => OnPropertyChanged(nameof(CanJoinChatroom));

    partial void OnIsConnectDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsPostMemoDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsJoinChatDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsPreferencesDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsAboutDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));

    partial void OnIsShowingChatroomListChanged(bool value)
    {
        UpdateActiveConversationTabFlags();
        OnPropertyChanged(nameof(HasActiveConversation));
        OnPropertyChanged(nameof(CanInviteToActiveChat));
        MarkConversationReadIfVisible(SelectedConversation);
    }

    partial void OnSelectedConversationChanged(ChatConversationItem? value)
    {
        if (value != null)
        {
            IsShowingChatroomList = false;
            MarkConversationReadIfVisible(value);
        }
        UpdateActiveConversationTabFlags();
        OnPropertyChanged(nameof(HasActiveConversation));
        OnPropertyChanged(nameof(CanInviteToActiveChat));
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
            SyncEditFriendFields(null);
            return;
        }

        SelectedTrustedAllowAutoConnect = value.TrustedRef.AllowAutoConnect;
        SelectedTrustedAllowSharedFiles = value.TrustedRef.AllowSharedFiles;
        SelectedTrustedAllowNetworkInfo = value.TrustedRef.AllowNetworkInfo;
        SyncEditFriendFields(value);
    }

    partial void OnSelectedPeerChanged(PeerSummaryItem? value)
    {
        if (value != null)
        {
            if (value.NetworkRef != null && !ReferenceEquals(SelectedNetwork, value.NetworkRef))
            {
                SelectedNetwork = value.NetworkRef;
            }
            if (!ReferenceEquals(SelectedMapNode, value.NodeRef))
            {
                SelectedMapNode = value.NodeRef;
            }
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

        if (value.Network != null && !ReferenceEquals(SelectedNetwork, value.Network))
        {
            SelectedNetwork = value.Network;
        }

        var verified = value.Verified ? "Ed25519 Verified" : "Unverified";
        var routeSuffix = string.Empty;
        var nodeNet = value.Network ?? SelectedNetwork;
        if (nodeNet != null && value != nodeNet.LocalNode)
        {
            var route = nodeNet.GetBestPath(value.NodeID);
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
        GenerateInvite();
        if (value != null)
        {
            SettingsNetworkName = value.NetworkName;
            SelectedNetworkItem = NetworkItems.FirstOrDefault(n => string.Equals(n.NetworkId, value.NetworkID, StringComparison.OrdinalIgnoreCase));
        }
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
        SubscribeParityEvents();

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
        network.ReceivedAvatar += OnNetworkReceivedAvatar;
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
        network.ReceivedAvatar -= OnNetworkReceivedAvatar;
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
        InitParityState();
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
        SettingsEnableDownloadLimit = Settings.EnableGlobalDownloadSpeedLimit;
        SettingsDownloadLimitKb = Math.Max(1, Settings.GlobalDownloadSpeedLimit);
        SettingsEnableUploadLimit = Settings.EnableGlobalUploadSpeedLimit;
        SettingsUploadLimitKb = Math.Max(1, Settings.GlobalUploadSpeedLimit);
        SettingsAutoConnectCount = Math.Max(0, Settings.AutoConnectCount);
        OnPropertyChanged(nameof(CurrentPrivateKeyBase64));

        SharedFolders.Clear();
        foreach (var dir in Settings.SharedDirectories)
        {
            SharedFolders.Add(dir);
        }
        RebuildNetworkItems();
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
        RebuildNetworkItems();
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
        RebuildNetworkItems();
        RebuildNetworkScopedLists();
    });

    private void OnNetworkUserChanged(Network network, Node node) => RunOnUi(() =>
    {
        MaybeRequestPeerAvatar(network, node);
        RebuildMeshPeers();
        RebuildNetworkItems();
        RebuildConnections();
        UpdateStatusSummary();
        MapLayoutVersion++;
    });

    private void OnNetworkUpdateNodeInfo(Network network, string oldNick, Node node) => RunOnUi(() =>
    {
        MaybeRequestPeerAvatar(network, node);
        RebuildMeshPeers();
        RebuildNetworkItems();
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
        var convo = EnsureRoomConversation(args.Room, network);
        UpdateRoomConversationMembers(convo, args.Room);
    });

    private bool OnNetworkReceivedKey(Network network, ReceivedKeyEventArgs args)
    {
        var who = args.Key.Info ?? args.Node?.NickName ?? "unknown peer";
        RunOnUi(() =>
        {
            EnqueueIncomingPublicKey(network, args);
            StatusBanner = $"Received public key from {who} — review to trust.";
        });
        return false;
    }

    private void OnNetworkReceivedChatInvite(Network network, Node inviteFrom, ChatRoom room, ChatInviteInfo invitation)
    {
        RunOnUi(() =>
        {
            EnqueueIncomingChatInvite(network, inviteFrom, room, invitation);
            StatusBanner = $"{inviteFrom?.NickName ?? "A peer"} invited you to chatroom {room?.Name ?? invitation.RoomName}.";
        });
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
        var convo = EnsureRoomConversation(room, from.Network ?? SelectedNetwork);
        var isLocal = string.Equals(from.NodeID, MeshCore.MyNodeID, StringComparison.OrdinalIgnoreCase);
        convo.Messages.Add(new ChatMessageEntry(
            DateTime.Now.ToString("HH:mm:ss"),
            from.NickName ?? from.NodeID[..8],
            from.NodeID,
            text,
            isLocal));
        if (!isLocal && (!IsChatsSelected || IsShowingChatroomList || !ReferenceEquals(SelectedConversation, convo)))
        {
            convo.UnreadCount++;
            RecalculateUnreadMessages();
        }
    });

    private void OnNetworkPrivateMessage(Network network, Node from, string text) => RunOnUi(() =>
    {
        var convo = EnsureDirectConversation(from, network);
        var isLocal = string.Equals(from.NodeID, MeshCore.MyNodeID, StringComparison.OrdinalIgnoreCase);
        convo.Messages.Add(new ChatMessageEntry(
            DateTime.Now.ToString("HH:mm:ss"),
            from.NickName ?? from.NodeID[..8],
            from.NodeID,
            text,
            isLocal));
        if (!isLocal && (!IsChatsSelected || IsShowingChatroomList || !ReferenceEquals(SelectedConversation, convo)))
        {
            convo.UnreadCount++;
            RecalculateUnreadMessages();
        }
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
            AppLogs.Add(entry);
            while (AppLogs.Count > MaxAppLogs)
            {
                AppLogs.RemoveAt(0);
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
        OnPropertyChanged(nameof(CanOpenSelectedTransferFile));
        RebuildConnections();
        RebuildSignalingRelays();
        RefreshIndexingStatus();
        UpdateStatusSummary();
    }

    private void UpdateStatusSummary()
    {
        if (MeshCore.Networks.Length == 0)
        {
            StatusSummary = "You are not connected to anybody.";
            RefreshClassicSidebarCounts();
            return;
        }

        int totalConnections = 0;
        var seenNodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalFiles = 0;
        long totalBytes = 0;

        foreach (var net in MeshCore.Networks)
        {
            totalConnections += net.ReadyLocalConnections.Length;
            foreach (var node in net.Nodes.Values)
            {
                if (seenNodeIds.Add(node.NodeID))
                {
                    totalFiles += node.Files;
                    totalBytes += node.Bytes;
                }
            }
        }

        if (totalConnections == 0)
        {
            StatusSummary = "You are not connected to anybody.";
        }
        else
        {
            var friendWord = totalConnections == 1 ? "1 friend" : $"{totalConnections} friends";
            if (seenNodeIds.Count > 1)
            {
                StatusSummary = $"You are connected to {friendWord}. There are a total of {seenNodeIds.Count} people and {totalFiles:N0} files ({TransferItemViewModel.FormatBytes(totalBytes)}) available.";
            }
            else
            {
                StatusSummary = $"You are connected to {friendWord}.";
            }
        }

        RefreshClassicSidebarCounts();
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
        if (SelectedNetwork != null)
        {
            foreach (var node in SelectedNetwork.Nodes.Values.OrderBy(n => n != SelectedNetwork.LocalNode).ThenBy(n => n.NickName))
            {
                MeshPeers.Add(CreatePeerSummaryItem(SelectedNetwork, node));
            }
        }
        RebuildNetworkUserGroups();
    }

    private void RebuildChatRooms()
    {
        AvailableChatRooms.Clear();
        foreach (var net in MeshCore.Networks)
        {
            foreach (var room in net.ChatRooms.OrderBy(r => r.Name))
            {
                AvailableChatRooms.Add(new ChatRoomListEntry(
                    room.Id,
                    room.Name,
                    net.NetworkName,
                    room.Users.Count,
                    room.HasPassword,
                    room.InRoom,
                    room,
                    net));
            }
        }
    }

    private void RebuildMemos()
    {
        var previousId = SelectedMemo?.Id;
        Memos.Clear();

        var allMemos = MeshCore.Networks
            .SelectMany(n => n.Memos.Select(m => (Network: n, Memo: m)))
            .OrderByDescending(x => x.Memo.CreatedOn);

        foreach (var (net, memo) in allMemos)
        {
            var valid = memo.Verify();
            var isMine = MeshCore.IsLocalNode(memo.Node);
            var isTrusted = isMine || (memo.Node != null && net.TrustedNodes.ContainsKey(memo.Node.NodeID));
            Memos.Add(new MemoItemViewModel(
                memo.ID ?? string.Empty,
                memo.Subject ?? "(No Subject)",
                memo.Node?.NickName ?? ShortenId(memo.Node?.NodeID),
                memo.Node?.NodeID ?? string.Empty,
                memo.CreatedOn.ToLocalTime().ToString("g"),
                memo.Text ?? string.Empty,
                valid ? "Ed25519 Verified" : "Invalid Signature",
                valid,
                isMine,
                net.NetworkName,
                memo,
                IsUnread: memo.Unread,
                HasAttachments: false,
                IsTrustedAuthor: isTrusted));
        }

        if (!string.IsNullOrEmpty(previousId))
        {
            SelectedMemo = Memos.FirstOrDefault(m => string.Equals(m.Id, previousId, StringComparison.Ordinal));
        }
        OnPropertyChanged(nameof(CanEditOrDeleteSelectedMemo));
        RefreshClassicSidebarCounts();
    }

    private void RebuildConnections()
    {
        var previousConn = SelectedConnection?.ConnectionRef;
        var previousActiveIds = ActiveConnections
            .Where(c => !c.IsDisconnected && c.ConnectionRef != null)
            .ToList();

        ActiveConnections.Clear();
        var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var net in MeshCore.Networks)
        {
            foreach (var conn in net.LocalConnections)
            {
                var remoteNick = conn.NodeRemote?.NickName ?? conn.RemoteNodeInfo?.Identifier ?? "Handshaking...";
                var remoteId = conn.NodeRemote?.NodeID ?? conn.RemoteNodeInfo?.NodeId ?? string.Empty;
                var transportFriendly = conn.Transport is WebRtcTransport ? "WebRTC" : "TCP";
                var addrDisplay = $"{conn.RemoteAddress ?? "unknown"} ({transportFriendly})";
                var latencyText = conn.Latency > 0 ? $"{conn.Latency:0} ms" : "-";
                var info = $"{remoteNick} on {net.NetworkName}, {conn.ConnectionState}, {latencyText}";
                var key = $"{net.NetworkName}|{remoteId}|{conn.RemoteAddress}";
                liveKeys.Add(key);

                ActiveConnections.Add(new ConnectionItemViewModel(
                    remoteNick,
                    remoteId,
                    addrDisplay,
                    "Node Connection",
                    conn.Incoming ? "Inbound" : "Outbound",
                    conn.Incoming,
                    conn.ConnectionState == ConnectionState.Ready ? "Connected" : conn.ConnectionState.ToString(),
                    latencyText,
                    info,
                    conn,
                    IsDisconnected: false,
                    NetworkName: net.NetworkName));
            }
        }

        // Preserve recently disconnected entries until deleted or cleared (classic ConnectionsPage behavior)
        foreach (var old in previousActiveIds)
        {
            var oldKey = $"{old.NetworkName}|{old.RemoteNodeId}|{old.Address.Split(' ')[0]}";
            if (!liveKeys.Contains(oldKey) &&
                !disconnectedConnections.Any(d => string.Equals(d.RemoteNodeId, old.RemoteNodeId, StringComparison.OrdinalIgnoreCase) && d.Address == old.Address))
            {
                disconnectedConnections.Add(old with
                {
                    StateText = "Disconnected",
                    IsDisconnected = true,
                    ConnectionRef = null,
                    InformationText = $"{old.RemoteNick} on {old.NetworkName}, Disconnected"
                });
            }
        }

        foreach (var disc in disconnectedConnections)
        {
            ActiveConnections.Add(disc);
        }

        if (previousConn != null)
        {
            SelectedConnection = ActiveConnections.FirstOrDefault(c => ReferenceEquals(c.ConnectionRef, previousConn));
        }
        RefreshClassicSidebarCounts();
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
        SelectedConnectTrustedPeer = TrustedPeers.FirstOrDefault(t =>
            SelectedConnectTrustedPeer != null && string.Equals(t.NodeId, SelectedConnectTrustedPeer.NodeId, StringComparison.OrdinalIgnoreCase))
            ?? TrustedPeers.FirstOrDefault();
        OnPropertyChanged(nameof(HasTrustedPeersInSelectedNetwork));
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

    private ChatConversationItem EnsureRoomConversation(ChatRoom room, Network? network = null)
    {
        var net = network ?? SelectedNetwork;
        var key = $"room:{net?.NetworkID}:{room.Id}";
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
            RoomRef = room,
            NetworkRef = net
        };
        UpdateRoomConversationMembers(item, room);
        ChatConversations.Add(item);
        return item;
    }

    private void UpdateRoomConversationMembers(ChatConversationItem convo, ChatRoom room)
    {
        var displayTitle = room.Name.StartsWith('#') ? room.Name : $"#{room.Name}";
        var orderedNodes = room.Users.Values
            .OrderBy(n => n.NickName ?? n.NodeID, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var netSuffix = convo.NetworkRef != null ? $" ({convo.NetworkRef.NetworkName})" : string.Empty;
        convo.Subtitle = $"{orderedNodes.Count} user{(orderedNodes.Count == 1 ? "" : "s")} in {displayTitle}{netSuffix}";
        convo.RoomMembers.Clear();
        convo.RoomMemberItems.Clear();
        var net = convo.NetworkRef ?? SelectedNetwork;
        foreach (var node in orderedNodes)
        {
            convo.RoomMembers.Add(node.NickName ?? ShortenId(node.NodeID));
            if (net != null)
            {
                convo.RoomMemberItems.Add(CreatePeerSummaryItem(net, node));
            }
        }
    }

    private ChatConversationItem EnsureDirectConversation(Node node, Network? network = null)
    {
        var net = network ?? node.Network ?? SelectedNetwork;
        var key = $"dm:{net?.NetworkID}:{node.NodeID}";
        var existing = ChatConversations.FirstOrDefault(c => c.Key == key);
        if (existing != null)
        {
            return existing;
        }

        var netSuffix = net != null ? $" • {net.NetworkName}" : string.Empty;
        var item = new ChatConversationItem
        {
            Key = key,
            Title = node.NickName ?? ShortenId(node.NodeID),
            Kind = "DM",
            DirectNodeRef = node,
            NetworkRef = net,
            Subtitle = $"Direct encrypted chat ({ShortenId(node.NodeID)}){netSuffix}"
        };
        ChatConversations.Add(item);
        return item;
    }

    [RelayCommand]
    private void SelectSection(int index)
    {
        if (index == 4)
        {
            ShowSearchResultsView = false;
        }
        SelectedSectionIndex = index;
    }

    [RelayCommand]
    private void SelectPage(string? indexText)
    {
        if (int.TryParse(indexText, out var idx))
        {
            SelectSection(idx);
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
        CloseParityDialogs();
        CloseAllClassicDialogs();
    }

    [RelayCommand]
    private void OpenConnectDialog()
    {
        CloseAllDialogs();
        RebuildTrustedPeers();
        GenerateInvite();
        ConnectDialogNetwork = SelectedNetwork ?? MeshCore.Networks.FirstOrDefault();
        ConnectDialogDropdownPeer = null;
        ConnectToInput = string.Empty;
        RebuildConnectDialogPeers();
        IsConnectDialogOpen = true;
    }

    [RelayCommand]
    private void OpenPostMemoDialog()
    {
        CloseAllDialogs();
        editingMemoRef = null;
        MemoDialogTitle = "Post New Memo";
        MemoDialogSubmitLabel = "Post";
        MemoPostNetwork = SelectedNetwork ?? MeshCore.Networks.FirstOrDefault();
        NewMemoSubject = string.Empty;
        NewMemoText = string.Empty;
        IsPostMemoDialogOpen = true;
    }

    [RelayCommand]
    private void OpenJoinChatDialog()
    {
        CloseAllDialogs();
        JoinChatNetwork = SelectedNetwork ?? MeshCore.Networks.FirstOrDefault();
        SelectedJoinDialogExistingRoom = null;
        JoinRoomName = "#";
        JoinRoomPassword = string.Empty;
        JoinRoomIsPasswordProtected = false;
        RebuildJoinDialogExistingRooms();
        OnPropertyChanged(nameof(CanJoinChatroom));
        IsJoinChatDialogOpen = true;
    }

    [RelayCommand]
    private void OpenPreferencesDialog()
    {
        CloseAllDialogs();
        LoadSettingsFields();
        RebuildAutoConnectFriends();
        OnPropertyChanged(nameof(FormattedLocalFingerprint));
        IsPreferencesDialogOpen = true;
        _ = RefreshConnectionStatusAsync();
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
        if (SelectedChatRoomEntry == null)
        {
            return;
        }

        var net = SelectedChatRoomEntry.NetworkRef ?? SelectedNetwork;
        if (net == null)
        {
            return;
        }

        var room = SelectedChatRoomEntry.RoomRef;
        if (!room.InRoom)
        {
            if (room.HasPassword)
            {
                OpenChatRoomPasswordDialog(SelectedChatRoomEntry);
                return;
            }

            try
            {
                net.JoinOrCreateChat(room.Name, null);
            }
            catch (Exception ex)
            {
                StatusBanner = $"Failed to join {room.Name}: {ex.Message}";
                return;
            }
        }
        SelectedConversation = EnsureRoomConversation(room, net);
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
        if (MeshCore.Networks.Length == 0)
        {
            StatusBanner = "No active network configured.";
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

            if (string.Equals(pub.Fingerprint, MeshCore.MyNodeID, StringComparison.OrdinalIgnoreCase))
            {
                StatusBanner = "That is your own key! To test two browsers on one device, use a separate browser or Private/Incognito window so each gets its own identity.";
                return;
            }

            var targetNet = ResolveOrJoinInviteNetwork(pub.NetworkName, out var joinedNew);
            if (!ReferenceEquals(SelectedNetwork, targetNet))
            {
                SelectedNetwork = targetNet;
            }

            var trusted = new TrustedNodeInfo(pub);
            targetNet.AddTrustedNode(trusted);
            Settings.SyncNetworkInfoAndSave(MeshCore);
            RebuildNetworkItems();
            RebuildTrustedPeers();
            RebuildMeshPeers();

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
            ConnectToInput = string.Empty;
            IsConnectDialogOpen = false;
            var joinPrefix = joinedNew ? $"Joined network '{targetNet.NetworkName}' and trusted" : "Trusted";
            StatusBanner = MeshCore.SignalingService.Relays.Length > 0
                ? $"{joinPrefix} {trusted.Identifier} ({ShortenId(trusted.NodeId)}) — searching for peer automatically…"
                : $"{joinPrefix} {trusted.Identifier} ({ShortenId(trusted.NodeId)}) on {targetNet.NetworkName}.";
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
        var targetNode = SelectedMapNode ?? SelectedPeer?.NodeRef;
        var net = targetNode?.Network ?? SelectedNetwork;
        if (net == null)
        {
            StatusBanner = "No active network selected.";
            return;
        }

        if (targetNode == null || targetNode == net.LocalNode)
        {
            StatusBanner = "Select a remote friend first to connect.";
            return;
        }

        try
        {
            var status = await net.ConnectToPeerAsync(targetNode);
            IsConnectDialogOpen = false;
            IsUserInfoDialogOpen = false;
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
        var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
        var net = target?.Network ?? SelectedNetwork;
        if (net == null || target == null || target == net.LocalNode)
        {
            StatusBanner = "Select a remote user first.";
            return;
        }

        IsUserInfoDialogOpen = false;
        SelectedConversation = EnsureDirectConversation(target, net);
        IsShowingChatroomList = false;
        SelectedSectionIndex = 1;
    }

    [RelayCommand]
    private void BrowseSelectedPeer()
    {
        var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
        var net = target?.Network ?? SelectedNetwork;
        if (net == null || target == null)
        {
            return;
        }

        IsUserInfoDialogOpen = false;
        var path = target == net.LocalNode
            ? "/local"
            : PathUtil.Join($"/{net.NetworkID}", target.NodeID);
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
        if (TryFinalizePendingNewFriend())
        {
            return;
        }

        var target = SelectedTrustedPeer;
        if (SelectedNetwork == null || target == null)
        {
            return;
        }

        try
        {
            target.TrustedRef.AllowProfile = SelectedTrustedAllowProfile;
            target.TrustedRef.AllowConnect = SelectedTrustedAllowConnect;
            target.TrustedRef.AllowAutoConnect = SelectedTrustedAllowAutoConnect;
            target.TrustedRef.AllowSharedFiles = SelectedTrustedAllowSharedFiles;
            target.TrustedRef.AllowNetworkInfo = SelectedTrustedAllowNetworkInfo;
            Settings.SyncNetworkInfoAndSave(MeshCore);
            RebuildTrustedPeers();
            RebuildEditNetworkTrustedPeers();
            RebuildAutoConnectFriends();
            IsEditFriendDialogOpen = false;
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
        var targetNet = JoinChatNetwork ?? SelectedNetwork;
        if (targetNet == null || string.IsNullOrWhiteSpace(JoinRoomName))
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
            var existingRoom = targetNet.ChatRooms.FirstOrDefault(r =>
                string.Equals(r.Id, expectedRoomId, StringComparison.OrdinalIgnoreCase));
            if (existingRoom == null || !existingRoom.InRoom)
            {
                targetNet.JoinOrCreateChat(roomName, password);
            }

            RebuildChatRooms();
            var room = targetNet.ChatRooms.FirstOrDefault(r =>
                string.Equals(r.Id, expectedRoomId, StringComparison.OrdinalIgnoreCase))
                ?? targetNet.ChatRooms.FirstOrDefault(r =>
                    string.Equals(r.Name, roomName, StringComparison.OrdinalIgnoreCase));

            if (room != null)
            {
                SelectedConversation = EnsureRoomConversation(room, targetNet);
                IsShowingChatroomList = false;
            }
            JoinRoomPassword = string.Empty;
            JoinRoomIsPasswordProtected = false;
            IsJoinChatDialogOpen = false;
            SelectedSectionIndex = 1;
            RefreshClassicSidebarCounts();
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
        if (SelectedConversation == null)
        {
            return;
        }

        var toClose = SelectedConversation;
        var net = toClose.NetworkRef ?? SelectedNetwork;
        try
        {
            if (net != null && toClose.RoomRef != null && toClose.RoomRef.InRoom)
            {
                net.LeaveChat(toClose.RoomRef);
                StatusBanner = $"Left chatroom {toClose.RoomRef.Name}.";
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"Leave chat failed: {ex.Message}";
        }
        ChatConversations.Remove(toClose);
        RecalculateUnreadMessages();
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
        if (SelectedConversation == null || string.IsNullOrWhiteSpace(ChatMessageText))
        {
            return;
        }

        var net = SelectedConversation.NetworkRef ?? SelectedNetwork;
        if (net == null)
        {
            return;
        }

        var text = ChatMessageText.Trim();
        var isAction = text.StartsWith("/me ", StringComparison.OrdinalIgnoreCase);
        var displayText = isAction ? text[4..].Trim() : text;
        var timeText = DateTime.Now.ToString("h:mm tt");
        try
        {
            if (SelectedConversation.RoomRef != null)
            {
                net.SendChatMessage(SelectedConversation.RoomRef, text);
                SelectedConversation.Messages.Add(new ChatMessageEntry(
                    timeText,
                    Settings.NickName,
                    MeshCore.MyNodeID,
                    displayText,
                    IsLocal: true,
                    IsSystem: false,
                    IsAction: isAction));
            }
            else if (SelectedConversation.DirectNodeRef != null)
            {
                net.SendPrivateMessage(SelectedConversation.DirectNodeRef, text);
                SelectedConversation.Messages.Add(new ChatMessageEntry(
                    timeText,
                    Settings.NickName,
                    MeshCore.MyNodeID,
                    displayText,
                    IsLocal: true,
                    IsSystem: false,
                    IsAction: isAction));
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
        var targetNet = MemoPostNetwork ?? SelectedNetwork;
        if (targetNet == null || string.IsNullOrWhiteSpace(NewMemoSubject) || string.IsNullOrWhiteSpace(NewMemoText))
        {
            StatusBanner = "Enter both memo subject and message.";
            return;
        }

        try
        {
            if (editingMemoRef != null)
            {
                var targetMemo = editingMemoRef;
                targetMemo.Subject = NewMemoSubject.Trim();
                targetMemo.Text = NewMemoText.Trim();
                targetMemo.Sign();
                targetMemo.Network.PostMemo(targetMemo);
                editingMemoRef = null;
                NewMemoSubject = string.Empty;
                NewMemoText = string.Empty;
                IsPostMemoDialogOpen = false;
                RebuildMemos();
                SelectedMemo = Memos.FirstOrDefault(m => string.Equals(m.Id, targetMemo.ID, StringComparison.Ordinal))
                    ?? Memos.FirstOrDefault();
                SelectedSectionIndex = 2;
                StatusBanner = "Your memo has been updated.";
                return;
            }

            var memo = new Memo(targetNet)
            {
                Subject = NewMemoSubject.Trim(),
                Text = NewMemoText.Trim()
            };
            memo.Sign();
            targetNet.PostMemo(memo);
            NewMemoSubject = string.Empty;
            NewMemoText = string.Empty;
            IsPostMemoDialogOpen = false;
            RebuildMemos();
            SelectedMemo = Memos.FirstOrDefault();
            SelectedSectionIndex = 2;
            StatusBanner = "Your memo has been posted.";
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
        if (target == null)
        {
            return;
        }

        var net = target.MemoRef.Network ?? SelectedNetwork;
        if (net == null)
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
            net.DeleteMemo(target.MemoRef);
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
                    var (iconKind, avatarBmp) = ResolveDirectoryIcon(dir);
                    var itemCount = dir.DirectoryCount + dir.FileCount;
                    var sizeText = itemCount > 0 ? $"{itemCount} {(itemCount == 1 ? "item" : "items")}" : string.Empty;
                    BrowseItems.Add(new FileBrowserItemViewModel(
                        label,
                        dir.FullPath,
                        sizeText,
                        "Folder",
                        true,
                        string.Empty,
                        dir,
                        null,
                        iconKind,
                        avatarBmp));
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
                        file,
                        "File",
                        null));
                }
            });
        });
    }

    private (string IconKind, global::Avalonia.Media.Imaging.Bitmap? Avatar) ResolveDirectoryIcon(IDirectory dir)
    {
        if (string.Equals(dir.Name, "local", StringComparison.OrdinalIgnoreCase))
        {
            return ("Node", GetAvatarBitmap(MeshCore.MyNodeID));
        }
        foreach (var net in MeshCore.Networks)
        {
            if (string.Equals(net.NetworkID, dir.Name, StringComparison.OrdinalIgnoreCase))
            {
                return ("Network", null);
            }
            if (net.Nodes.TryGetValue(dir.Name, out var node))
            {
                return ("Node", GetAvatarBitmap(node.NodeID));
            }
        }
        return ("Folder", null);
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
        var parts = cleanPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        BrowseBreadcrumbs.Add(new BreadcrumbSegment("Home", "/", "Home", IsLast: parts.Length == 0));

        var built = string.Empty;
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            built += "/" + part;
            var isLast = i == parts.Length - 1;
            var iconKind = "Folder";
            if (string.Equals(part, "local", StringComparison.OrdinalIgnoreCase))
            {
                iconKind = "Node";
            }
            else if (MeshCore.Networks.Any(n => string.Equals(n.NetworkID, part, StringComparison.OrdinalIgnoreCase)))
            {
                iconKind = "Network";
            }
            else if (MeshCore.Networks.Any(n => n.Nodes.ContainsKey(part)))
            {
                iconKind = "Node";
            }
            BrowseBreadcrumbs.Add(new BreadcrumbSegment(FriendlyDirectoryName(part), built, iconKind, isLast));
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
        ToolbarSearchText = string.Empty;
        if (ToolbarSearchNetworkFilter != null)
        {
            SelectedNetwork = ToolbarSearchNetworkFilter;
            SelectedSearchScope = "Selected Network";
        }
        else
        {
            SelectedSearchScope = "All Networks";
        }
        SelectedSectionIndex = 4;
        ShowSearchResultsView = true;
        RunSearch();
    }

    [RelayCommand]
    private void RunSearch()
    {
        if (MeshCore.Networks.Length == 0 || string.IsNullOrWhiteSpace(SearchQuery))
        {
            return;
        }

        if (activeSearch != null)
        {
            activeSearch.NewResults -= OnSearchNewResults;
        }

        var query = SearchQuery.Trim();
        SearchResults.Clear();
        var scopeNetworkId = string.Equals(SelectedSearchScope, "Selected Network", StringComparison.OrdinalIgnoreCase)
            ? SelectedNetwork?.NetworkID
            : null;
        activeSearch = MeshCore.FileSearchManager.NewFileSearch(query, scopeNetworkId);
        activeSearch.NewResults += OnSearchNewResults;

        var existing = ActiveSearches.FirstOrDefault(s => string.Equals(s.Query, query, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            ActiveSearches.Remove(existing);
        }
        for (int i = 0; i < ActiveSearches.Count; i++)
        {
            if (ActiveSearches[i].IsSelected)
            {
                ActiveSearches[i] = ActiveSearches[i] with { IsSelected = false };
            }
        }
        ActiveSearches.Insert(0, new ActiveSearchSidebarItem(query, query, activeSearch, 0, IsSelected: true));
        ShowSearchResultsView = true;
        SelectedSearchCategoryKey = "All";
        RebuildSearchCategories();
        StatusBanner = scopeNetworkId == null
            ? $"Searching all networks for '{query}'..."
            : $"Searching {SelectedNetwork?.NetworkName} for '{query}'...";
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

        for (int i = 0; i < ActiveSearches.Count; i++)
        {
            var isTarget = ReferenceEquals(ActiveSearches[i].SearchRef, item.SearchRef);
            if (ActiveSearches[i].IsSelected != isTarget)
            {
                ActiveSearches[i] = ActiveSearches[i] with { IsSelected = isTarget };
            }
        }

        SearchQuery = item.Query;
        SelectedSectionIndex = 4;
        ShowSearchResultsView = true;
        RebuildSearchCategories();
        RefreshFilteredSearchResults();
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
                if (MatchesSearchFilters(r))
                {
                    SearchResults.Add(CreateSearchResultViewModel(r));
                }
            }

            var idx = ActiveSearches.ToList().FindIndex(s => ReferenceEquals(s.SearchRef, search));
            if (idx >= 0)
            {
                var old = ActiveSearches[idx];
                ActiveSearches[idx] = old with
                {
                    DisplayLabel = old.Query,
                    ResultCount = search.Results.Count
                };
            }
            RebuildSearchCategories();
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
        var prevEnableDl = Settings.EnableGlobalDownloadSpeedLimit;
        var prevDlLimit = Settings.GlobalDownloadSpeedLimit;
        var prevEnableUl = Settings.EnableGlobalUploadSpeedLimit;
        var prevUlLimit = Settings.GlobalUploadSpeedLimit;
        var prevAutoConnect = Settings.AutoConnectCount;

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
            Settings.EnableGlobalDownloadSpeedLimit = SettingsEnableDownloadLimit;
            Settings.GlobalDownloadSpeedLimit = Math.Max(1, SettingsDownloadLimitKb);
            Settings.EnableGlobalUploadSpeedLimit = SettingsEnableUploadLimit;
            Settings.GlobalUploadSpeedLimit = Math.Max(1, SettingsUploadLimitKb);
            Settings.AutoConnectCount = Math.Max(0, SettingsAutoConnectCount);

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
            RebuildNetworkItems();
            RebuildNetworkUserGroups();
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
            Settings.EnableGlobalDownloadSpeedLimit = prevEnableDl;
            Settings.GlobalDownloadSpeedLimit = prevDlLimit;
            Settings.EnableGlobalUploadSpeedLimit = prevEnableUl;
            Settings.GlobalUploadSpeedLimit = prevUlLimit;
            Settings.AutoConnectCount = prevAutoConnect;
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
        UnsubscribeParityEvents();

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
