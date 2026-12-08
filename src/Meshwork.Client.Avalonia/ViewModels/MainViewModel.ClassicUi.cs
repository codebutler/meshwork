using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Destination;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Core.Transport;
using Meshwork.Backend.Feature.FileBrowsing;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;
using Meshwork.Library.Stun;

namespace Meshwork.Client.Avalonia.ViewModels;

public partial class MainViewModel
{
    private DispatcherTimer? acceptKeyCountdownTimer;
    private bool pendingNewFriendFromAddDialog;
    private TrustedNodeInfo? pendingAddFriendInfo;
    private Network? pendingAddFriendNetwork;
    private readonly List<ConnectionItemViewModel> disconnectedConnections = new();

    // --- Classic Additional Dialog Open States ---
    [ObservableProperty] private bool isAddNetworkDialogOpen;
    [ObservableProperty] private bool isEditNetworkDialogOpen;
    [ObservableProperty] private bool isAddTrustedNodeDialogOpen;
    [ObservableProperty] private bool isDownloadPublicKeyDialogOpen;
    [ObservableProperty] private bool isMemoWindowOpen;
    [ObservableProperty] private bool isChatRoomPasswordDialogOpen;

    public bool IsAnyClassicDialogOpen =>
        IsAddNetworkDialogOpen ||
        IsEditNetworkDialogOpen ||
        IsAddTrustedNodeDialogOpen ||
        IsDownloadPublicKeyDialogOpen ||
        IsMemoWindowOpen ||
        IsChatRoomPasswordDialogOpen;

    partial void OnIsAddNetworkDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsEditNetworkDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsAddTrustedNodeDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsDownloadPublicKeyDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsMemoWindowOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsChatRoomPasswordDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));

    // --- Sidebar Counts & Urgency ---
    [ObservableProperty] private string chatsCountText = string.Empty;
    [ObservableProperty] private string memosCountText = string.Empty;
    [ObservableProperty] private string transfersCountText = string.Empty;
    [ObservableProperty] private string connectionsCountText = string.Empty;
    [ObservableProperty] private bool hasUnreadChats;

    // --- NewSearchPage vs SearchResultsPage ---
    [ObservableProperty] private bool showSearchResultsView;
    [ObservableProperty] private bool showSearchFilterBar;
    [ObservableProperty] private string selectedSearchCategoryKey = "All";
    [ObservableProperty] private Network? toolbarSearchNetworkFilter;
    [ObservableProperty] private string toolbarSearchPlaceholder = "Search for files";
    [ObservableProperty] private string newSearchEntryText = string.Empty;

    public bool IsNewSearchPageVisible => IsFileSearchSelected && !ShowSearchResultsView;
    public bool IsSearchResultsPageVisible => IsFileSearchSelected && ShowSearchResultsView;

    partial void OnShowSearchResultsViewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNewSearchPageVisible));
        OnPropertyChanged(nameof(IsSearchResultsPageVisible));
    }

    public ObservableCollection<SearchCategoryItemViewModel> SearchCategories { get; } = new();

    // --- Classic ConnectDialog ---
    [ObservableProperty] private Network? connectDialogNetwork;
    [ObservableProperty] private string connectToInput = string.Empty;
    [ObservableProperty] private TrustedPeerItemViewModel? connectDialogDropdownPeer;

    public ObservableCollection<TrustedPeerItemViewModel> ConnectDialogPeers { get; } = new();

    partial void OnConnectDialogNetworkChanged(Network? value)
    {
        RebuildConnectDialogPeers();
        if (value != null)
        {
            MyInviteUri = new PublicKey(Settings.NickName, MeshCore.MyNodeID).ToInviteUri(value.NetworkName);
        }
    }

    partial void OnConnectDialogDropdownPeerChanged(TrustedPeerItemViewModel? value)
    {
        if (value != null)
        {
            var dest = value.TrustedRef.GetFirstConnectableDestination(MeshCore);
            ConnectToInput = dest?.ToString() ?? value.Identifier;
        }
    }

    partial void OnConnectToInputChanged(string value)
    {
        if (ConnectDialogDropdownPeer != null)
        {
            var dest = ConnectDialogDropdownPeer.TrustedRef.GetFirstConnectableDestination(MeshCore)?.ToString();
            var trimmed = value?.Trim() ?? string.Empty;
            if (!string.Equals(trimmed, ConnectDialogDropdownPeer.Identifier, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(trimmed, dest, StringComparison.OrdinalIgnoreCase))
            {
                ConnectDialogDropdownPeer = null;
            }
        }
    }

    // --- Classic AddNetworkDialog ---
    [ObservableProperty] private string addNetworkDialogName = string.Empty;

    // --- Classic EditNetworkDialog ---
    [ObservableProperty] private Network? editingNetworkRef;
    [ObservableProperty] private string editNetworkDialogTitle = "Edit Network";
    [ObservableProperty] private TrustedPeerItemViewModel? selectedEditNetworkPeer;

    public ObservableCollection<TrustedPeerItemViewModel> EditNetworkTrustedPeers { get; } = new();

    // --- Classic AddTrustedNodeDialog & DownloadPublicKeyDialog ---
    [ObservableProperty] private string addTrustedPublicKeyInput = string.Empty;
    [ObservableProperty] private string downloadKeyUrlInput = "http://";
    [ObservableProperty] private bool isDownloadingPublicKey;

    // --- Classic EditFriendDialog extra classic fields ---
    [ObservableProperty] private string editFriendFormattedFingerprint = string.Empty;
    public ObservableCollection<AddressRowViewModel> EditFriendAddressRows { get; } = new();

    // --- Classic AcceptKeyDialog countdown ---
    [ObservableProperty] private int acceptKeyCountdownSeconds = 20;
    public string DenyKeyButtonLabel => $"Deny Key ({AcceptKeyCountdownSeconds})";
    partial void OnAcceptKeyCountdownSecondsChanged(int value) => OnPropertyChanged(nameof(DenyKeyButtonLabel));

    // --- Classic MemoWindow & EditMemoDialog ---
    [ObservableProperty] private MemoItemViewModel? viewingMemo;
    [ObservableProperty] private Network? memoPostNetwork;

    // --- Classic JoinChatroomDialog ---
    [ObservableProperty] private Network? joinChatNetwork;
    [ObservableProperty] private bool joinRoomIsPasswordProtected;
    [ObservableProperty] private ChatRoomListEntry? selectedJoinDialogExistingRoom;
    public ObservableCollection<ChatRoomListEntry> JoinDialogExistingRooms { get; } = new();

    partial void OnSelectedJoinDialogExistingRoomChanged(ChatRoomListEntry? value)
    {
        if (value != null)
        {
            SelectJoinDialogExistingRoom(value);
        }
    }

    partial void OnJoinChatNetworkChanged(Network? value)
    {
        RebuildJoinDialogExistingRooms();
        OnPropertyChanged(nameof(CanJoinChatroom));
    }

    partial void OnJoinRoomIsPasswordProtectedChanged(bool value)
    {
        if (!value) JoinRoomPassword = string.Empty;
        OnPropertyChanged(nameof(CanJoinChatroom));
    }

    public bool CanJoinChatroom =>
        (JoinChatNetwork ?? SelectedNetwork) != null &&
        !string.IsNullOrWhiteSpace(JoinRoomName) &&
        JoinRoomName.Trim().StartsWith('#') &&
        JoinRoomName.Trim().Length > 1 &&
        (!JoinRoomIsPasswordProtected || !string.IsNullOrEmpty(JoinRoomPassword));

    // --- Classic InviteToChatDialog (fixes password leak!) ---
    [ObservableProperty] private ChatRoom? inviteChatTargetRoom;
    [ObservableProperty] private bool inviteChatIncludePassword;
    public ObservableCollection<ChatRoom> InvitableChatRooms { get; } = new();
    public bool InviteRoomHasPassword => InviteChatTargetRoom?.HasPassword == true;
    public bool CanSendChatInvitation => InviteChatTargetPeer != null && InviteChatTargetRoom != null;

    partial void OnInviteChatTargetRoomChanged(ChatRoom? value)
    {
        OnPropertyChanged(nameof(InviteRoomHasPassword));
        OnPropertyChanged(nameof(CanSendChatInvitation));
        if (value == null || !value.HasPassword)
        {
            InviteChatIncludePassword = false;
        }
    }

    // --- Classic ChatRoomInvitationDialog ---
    [ObservableProperty] private bool showChatInvitePassword;

    public bool CanAcceptPendingChatInvite =>
        ActiveChatInvite != null &&
        (!ActiveChatInvite.HasPassword ||
         ActiveChatInvite.RoomRef.TestPassword(AcceptChatInvitePassword ?? string.Empty));

    // --- Classic ChatRoomPasswordDialog ---
    [ObservableProperty] private ChatRoomListEntry? passwordPromptRoomEntry;
    [ObservableProperty] private string passwordPromptTitleText = string.Empty;
    [ObservableProperty] private string passwordPromptInput = string.Empty;
    [ObservableProperty] private bool passwordPromptErrorVisible;

    partial void OnPasswordPromptInputChanged(string value)
    {
        if (PasswordPromptErrorVisible) PasswordPromptErrorVisible = false;
    }

    // --- Classic Preferences: Your Key + Connection Status + Plugins + Advanced 5 Subpages ---
    public string FormattedLocalFingerprint => PendingIncomingKeyViewModel.FormatFingerprint(LocalNodeId, 7);

    [ObservableProperty] private int selectedAdvancedSubpageIndex;
    public bool IsAdvAppearanceSelected => SelectedAdvancedSubpageIndex == 0;
    public bool IsAdvAutoConnectSelected => SelectedAdvancedSubpageIndex == 1;
    public bool IsAdvBlacklistSelected => SelectedAdvancedSubpageIndex == 2;
    public bool IsAdvConnectionSelected => SelectedAdvancedSubpageIndex == 3;
    public bool IsAdvFileTransferSelected => SelectedAdvancedSubpageIndex == 4;

    partial void OnSelectedAdvancedSubpageIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAdvAppearanceSelected));
        OnPropertyChanged(nameof(IsAdvAutoConnectSelected));
        OnPropertyChanged(nameof(IsAdvBlacklistSelected));
        OnPropertyChanged(nameof(IsAdvConnectionSelected));
        OnPropertyChanged(nameof(IsAdvFileTransferSelected));
    }

    public ObservableCollection<string> AdvancedSubpageNames { get; } = new()
    {
        "Appearance",
        "Auto-connect",
        "Blacklist",
        "Connection",
        "File Transfer"
    };

    public ObservableCollection<AutoConnectFriendItemViewModel> AutoConnectFriends { get; } = new();
    public ObservableCollection<string> LoadedPlugins { get; } = new();

    [ObservableProperty] private bool settingsMinimizeToTray;
    [ObservableProperty] private bool settingsAutoDetectExternalIp = true;
    [ObservableProperty] private string settingsExternalIp = string.Empty;
    [ObservableProperty] private string connectionTcpPortStatus = "Not listening (Browser WebRTC)";
    [ObservableProperty] private string connectionFirewallStatus = "WebRTC / NAT traversal active.";
    [ObservableProperty] private string connectionNatStatus = "Detecting...";
    [ObservableProperty] private string connectionExternalIpStatus = "Unknown";
    [ObservableProperty] private string connectionIpv6Status = "Unknown";

    // --- Classic IndexingStatusWindow separate Indexing & Hashing lines ---
    [ObservableProperty] private string indexingOnlyStatus = "(Idle)";
    [ObservableProperty] private string hashingOnlyStatus = "(Idle)";

    private void CloseAllClassicDialogs()
    {
        StopAcceptKeyCountdown();
        IsAddNetworkDialogOpen = false;
        IsEditNetworkDialogOpen = false;
        IsAddTrustedNodeDialogOpen = false;
        IsDownloadPublicKeyDialogOpen = false;
        IsMemoWindowOpen = false;
        IsChatRoomPasswordDialogOpen = false;
    }

    private void RefreshClassicSidebarCounts()
    {
        var openChats = ChatConversations.Count;
        ChatsCountText = openChats > 0 ? openChats.ToString("N0") : string.Empty;
        HasUnreadChats = TotalUnreadMessages > 0;

        var totalMemos = MeshCore.Networks.Sum(n => n.Memos.Count);
        MemosCountText = totalMemos > 0 ? totalMemos.ToString("N0") : string.Empty;

        var totalTransfers = Transfers.Count;
        TransfersCountText = totalTransfers > 0 ? totalTransfers.ToString("N0") : string.Empty;

        var totalConns = ActiveConnections.Count;
        ConnectionsCountText = totalConns > 0 ? totalConns.ToString("N0") : string.Empty;

        IndexingOnlyStatus = MeshCore.ShareBuilder?.Going == true
            ? (string.IsNullOrWhiteSpace(IndexingCurrentFile) ? "(Starting...)" : IndexingCurrentFile)
            : "(Idle)";
        HashingOnlyStatus = HashingFilesRemaining > 0
            ? (string.IsNullOrWhiteSpace(IndexingCurrentFile) ? "(Starting...)" : IndexingCurrentFile)
            : "(Idle)";
    }

    public string BuildClassicPublicKeyClipboardText()
    {
        var netName = (IsConnectDialogOpen ? ConnectDialogNetwork?.NetworkName : null)
            ?? SelectedNetwork?.NetworkName
            ?? MeshCore.Networks.FirstOrDefault()?.NetworkName
            ?? "Meshwork";
        var pub = new PublicKey(Settings.NickName, MeshCore.MyNodeID);
        return pub.ToInviteUri(netName);
    }

    public string BuildClassicArmoredPublicKey()
    {
        var pub = new PublicKey(Settings.NickName, MeshCore.MyNodeID);
        return pub.ToArmoredString();
    }

    private void RebuildConnectDialogPeers()
    {
        ConnectDialogPeers.Clear();
        var net = ConnectDialogNetwork ?? SelectedNetwork;
        if (net == null) return;
        foreach (var trusted in net.TrustedNodes.Values.OrderBy(t => t.Identifier, StringComparer.OrdinalIgnoreCase))
        {
            if (!trusted.AllowConnect) continue;
            var dest = trusted.GetFirstConnectableDestination(MeshCore);
            var sub = dest != null ? dest.ToString() ?? "WebRTC / Serverless" : "WebRTC / Serverless";
            ConnectDialogPeers.Add(new TrustedPeerItemViewModel(trusted.Identifier ?? ShortenId(trusted.NodeId), trusted.NodeId, sub, trusted));
        }
    }

    [RelayCommand]
    private void ConnectFromClassicDialog()
    {
        var net = ConnectDialogNetwork ?? SelectedNetwork;
        if (net == null)
        {
            StatusBanner = "No network selected.";
            return;
        }

        var input = ConnectToInput?.Trim() ?? string.Empty;

        // 1. Trusted friend selected from dropdown or typed
        var matchingPeer = ConnectDialogDropdownPeer
            ?? ConnectDialogPeers.FirstOrDefault(p =>
                string.Equals(p.Identifier, input, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.NodeId, input, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.FlagsSummary, input, StringComparison.OrdinalIgnoreCase));

        if (matchingPeer != null)
        {
            SelectedNetwork = net;
            SelectedConnectTrustedPeer = TrustedPeers.FirstOrDefault(t => t.NodeId == matchingPeer.NodeId) ?? matchingPeer;
            ConnectSelectedTrustedFriendCommand.Execute(null);
            return;
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            StatusBanner = "Select a friend or enter an address to connect.";
            return;
        }

        // 2. Invite URI, armored public key, or 64-hex NodeID pasted directly into Connect To:
        if (input.StartsWith("meshwork://", StringComparison.OrdinalIgnoreCase) ||
            input.Contains("BEGIN MESHWORK", StringComparison.OrdinalIgnoreCase) ||
            (input.Length == 64 && input.All(Uri.IsHexDigit)))
        {
            SelectedNetwork = net;
            InviteOrKeyInput = input;
            PeerNickNameInput = string.Empty;
            ImportInviteCommand.Execute(null);
            return;
        }

        // 3. IP[:port] or hostname (Desktop TCP)
        if (OperatingSystem.IsBrowser())
        {
            StatusBanner = "Direct IP connections require the desktop client. Click 'Connect to a new Friend...' to add a friend's public key or invite link.";
            return;
        }

        var host = input;
        var port = TcpTransport.DefaultPort;
        if (input.StartsWith('['))
        {
            var closeBracket = input.IndexOf(']');
            if (closeBracket > 1)
            {
                host = input[1..closeBracket];
                if (closeBracket + 2 < input.Length && input[closeBracket + 1] == ':' &&
                    int.TryParse(input[(closeBracket + 2)..], out var p6))
                {
                    port = p6;
                }
            }
        }
        else if (input.Count(c => c == ':') == 1)
        {
            var idx = input.IndexOf(':');
            host = input[..idx];
            if (int.TryParse(input[(idx + 1)..], out var p4))
            {
                port = p4;
            }
        }

        try
        {
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip!))
            {
                var addrs = Dns.GetHostAddresses(host);
                if (addrs.Length == 0)
                {
                    StatusBanner = $"Unable to resolve hostname '{host}'.";
                    return;
                }
                ip = addrs[0];
            }

            net.ConnectTo(new TcpTransport(ip, port, ConnectionType.NodeConnection));
            IsConnectDialogOpen = false;
            StatusBanner = $"Connecting to {ip}:{port} on {net.NetworkName}...";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Connection failed: {ex.Message}";
        }
    }

    // --- Classic AddNetworkDialog ---
    [RelayCommand]
    private void OpenAddNetworkDialog()
    {
        AddNetworkDialogName = string.Empty;
        IsAddNetworkDialogOpen = true;
    }

    [RelayCommand]
    private void CancelAddNetworkDialog()
    {
        IsAddNetworkDialogOpen = false;
    }

    [RelayCommand]
    private void ConfirmAddNetworkDialog()
    {
        var name = AddNetworkDialogName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusBanner = "Enter a network name.";
            return;
        }

        if (MeshCore.Networks.Any(n => string.Equals(n.NetworkName, name, StringComparison.OrdinalIgnoreCase)))
        {
            StatusBanner = "A network with that name has already been added.";
            return;
        }

        NewNetworkNameInput = name;
        AddNetworkCommand.Execute(null);
        RebuildAutoConnectFriends();
        IsAddNetworkDialogOpen = false;
    }

    // --- Classic EditNetworkDialog ---
    [RelayCommand]
    private void OpenEditNetworkDialog(NetworkListItemViewModel? item)
    {
        var target = item ?? SelectedNetworkItem;
        if (target == null) return;
        EditingNetworkRef = target.NetworkRef;
        EditNetworkDialogTitle = $"Editing network: {target.NetworkName}";
        RebuildEditNetworkTrustedPeers();
        IsEditNetworkDialogOpen = true;
    }

    [RelayCommand]
    private void CloseEditNetworkDialog()
    {
        IsEditNetworkDialogOpen = false;
        RebuildNetworkItems();
        RebuildTrustedPeers();
        RebuildAutoConnectFriends();
    }

    private void RebuildEditNetworkTrustedPeers()
    {
        EditNetworkTrustedPeers.Clear();
        if (EditingNetworkRef == null) return;
        foreach (var trusted in EditingNetworkRef.TrustedNodes.Values.OrderBy(t => t.Identifier, StringComparer.OrdinalIgnoreCase))
        {
            var dest = trusted.GetFirstConnectableDestination(MeshCore);
            EditNetworkTrustedPeers.Add(new TrustedPeerItemViewModel(
                trusted.Identifier,
                trusted.NodeId,
                dest?.ToString() ?? string.Empty,
                trusted));
        }
    }

    [RelayCommand]
    private void RemoveEditNetworkTrustedPeer()
    {
        if (EditingNetworkRef == null || SelectedEditNetworkPeer == null) return;
        var peer = SelectedEditNetworkPeer;
        EditingNetworkRef.RemoveTrustedNode(peer.NodeId);
        Settings.SyncNetworkInfoAndSave(MeshCore);
        RebuildEditNetworkTrustedPeers();
        RebuildTrustedPeers();
        RebuildNetworkItems();
        RebuildAutoConnectFriends();
        StatusBanner = $"Removed trusted friend {peer.Identifier}.";
    }

    [RelayCommand]
    private void OpenEditFriendFromEditNetwork(TrustedPeerItemViewModel? item)
    {
        var target = item ?? SelectedEditNetworkPeer;
        if (target == null || EditingNetworkRef == null) return;
        pendingNewFriendFromAddDialog = false;
        pendingAddFriendInfo = null;
        pendingAddFriendNetwork = EditingNetworkRef;
        OpenEditFriendForTrustedNode(EditingNetworkRef, target.TrustedRef);
    }

    // --- Classic AddTrustedNodeDialog & DownloadPublicKeyDialog ---
    [RelayCommand]
    private void OpenAddTrustedNodeFromConnect()
    {
        pendingAddFriendNetwork = ConnectDialogNetwork ?? SelectedNetwork;
        IsConnectDialogOpen = false;
        AddTrustedPublicKeyInput = string.Empty;
        IsAddTrustedNodeDialogOpen = true;
    }

    [RelayCommand]
    private void OpenAddTrustedNodeFromEditNetwork()
    {
        pendingAddFriendNetwork = EditingNetworkRef ?? SelectedNetwork;
        AddTrustedPublicKeyInput = string.Empty;
        IsAddTrustedNodeDialogOpen = true;
    }

    [RelayCommand]
    private void CancelAddTrustedNodeDialog()
    {
        IsAddTrustedNodeDialogOpen = false;
    }

    public void ImportPublicKeyFileContent(string content)
    {
        if (!string.IsNullOrWhiteSpace(content))
        {
            AddTrustedPublicKeyInput = content.Trim();
        }
    }

    [RelayCommand]
    private void OpenDownloadPublicKeyDialog()
    {
        DownloadKeyUrlInput = "http://";
        IsDownloadPublicKeyDialogOpen = true;
    }

    [RelayCommand]
    private void CancelDownloadPublicKeyDialog()
    {
        IsDownloadPublicKeyDialogOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmDownloadPublicKeyAsync()
    {
        var url = DownloadKeyUrlInput?.Trim();
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            StatusBanner = "Enter a valid web address.";
            return;
        }

        IsDownloadingPublicKey = true;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var text = await http.GetStringAsync(uri);
            AddTrustedPublicKeyInput = text.Trim();
            IsDownloadPublicKeyDialogOpen = false;
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to download public key: {ex.Message}";
        }
        finally
        {
            IsDownloadingPublicKey = false;
        }
    }

    [RelayCommand]
    private void ConfirmAddTrustedNode()
    {
        var raw = AddTrustedPublicKeyInput?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            StatusBanner = "Paste a public key or invite link.";
            return;
        }

        var targetNet = pendingAddFriendNetwork ?? EditingNetworkRef ?? SelectedNetwork;
        if (targetNet == null)
        {
            StatusBanner = "No active network selected.";
            return;
        }

        try
        {
            PublicKey pub;
            if (CryptoIdentity.IsValidNodeId(raw))
            {
                pub = new PublicKey($"Peer-{raw[..8]}", raw.ToUpperInvariant());
            }
            else
            {
                pub = PublicKey.ParseInviteOrArmored(raw);
            }

            if (string.Equals(pub.Fingerprint, MeshCore.MyNodeID, StringComparison.OrdinalIgnoreCase))
            {
                StatusBanner = "Cannot add your own key!";
                return;
            }

            if (!string.IsNullOrWhiteSpace(pub.NetworkName))
            {
                targetNet = ResolveOrJoinInviteNetwork(pub.NetworkName, out _);
            }

            if (targetNet.TrustedNodes.ContainsKey(pub.Fingerprint))
            {
                StatusBanner = "This node already exists!";
                return;
            }

            var tni = new TrustedNodeInfo(pub)
            {
                AllowAutoConnect = true
            };

            // Classic workflow: AddTrustedNodeDialog chains straight into View/Edit Trusted Friend!
            pendingNewFriendFromAddDialog = true;
            pendingAddFriendInfo = tni;
            pendingAddFriendNetwork = targetNet;
            IsAddTrustedNodeDialogOpen = false;
            OpenEditFriendForTrustedNode(targetNet, tni);
        }
        catch (Exception ex)
        {
            StatusBanner = $"Invalid public key: {ex.Message}";
        }
    }

    private void OpenEditFriendForTrustedNode(Network net, TrustedNodeInfo trusted)
    {
        var item = new TrustedPeerItemViewModel(trusted.Identifier ?? ShortenId(trusted.NodeId), trusted.NodeId, string.Empty, trusted);
        SelectedTrustedPeer = item;
        SyncEditFriendFields(item);
        EditFriendFormattedFingerprint = PendingIncomingKeyViewModel.FormatFingerprint(trusted.NodeId, 8);

        EditFriendAddressRows.Clear();
        foreach (var dest in trusted.GetDestinations(MeshCore))
        {
            EditFriendAddressRows.Add(new AddressRowViewModel(
                dest.FriendlyTypeName ?? dest.GetType().Name,
                dest.ToString() ?? string.Empty,
                "Yes",
                dest.IsExternal ? "Yes" : "No",
                dest.CanConnect ? "Yes" : "No"));
        }

        IsEditFriendDialogOpen = true;
    }

    private void ClearPendingNewFriendState()
    {
        pendingNewFriendFromAddDialog = false;
        pendingAddFriendInfo = null;
        pendingAddFriendNetwork = null;
    }

    private bool TryFinalizePendingNewFriend()
    {
        if (!pendingNewFriendFromAddDialog || pendingAddFriendInfo == null || pendingAddFriendNetwork == null)
        {
            return false;
        }

        var tni = pendingAddFriendInfo;
        var net = pendingAddFriendNetwork;
        tni.AllowConnect = SelectedTrustedAllowConnect;
        tni.AllowProfile = SelectedTrustedAllowProfile;
        tni.AllowNetworkInfo = SelectedTrustedAllowNetworkInfo;
        tni.AllowSharedFiles = SelectedTrustedAllowSharedFiles;

        net.AddTrustedNode(tni);
        Settings.SyncNetworkInfoAndSave(MeshCore);

        ClearPendingNewFriendState();
        IsEditFriendDialogOpen = false;

        RebuildTrustedPeers();
        RebuildMeshPeers();
        RebuildEditNetworkTrustedPeers();
        RebuildNetworkItems();
        RebuildAutoConnectFriends();
        RebuildConnectDialogPeers();
        StatusBanner = $"Added trusted friend {tni.Identifier} on {net.NetworkName}.";
        return true;
    }

    // --- Classic AcceptKeyDialog 20s Countdown ---
    private void StartAcceptKeyCountdown()
    {
        StopAcceptKeyCountdown();
        AcceptKeyCountdownSeconds = 20;
        acceptKeyCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        acceptKeyCountdownTimer.Tick += (_, _) =>
        {
            if (!IsAcceptKeyDialogOpen)
            {
                StopAcceptKeyCountdown();
                return;
            }
            AcceptKeyCountdownSeconds--;
            if (AcceptKeyCountdownSeconds <= 0)
            {
                StopAcceptKeyCountdown();
                DeclineIncomingKeyCommand.Execute(null);
            }
        };
        acceptKeyCountdownTimer.Start();
    }

    private void StopAcceptKeyCountdown()
    {
        if (acceptKeyCountdownTimer != null)
        {
            acceptKeyCountdownTimer.Stop();
            acceptKeyCountdownTimer = null;
        }
    }

    // --- Classic MemoWindow ---
    [RelayCommand]
    private void OpenMemoWindow(MemoItemViewModel? item)
    {
        var target = item ?? SelectedMemo;
        if (target == null) return;
        ViewingMemo = target;
        IsMemoWindowOpen = true;
    }

    [RelayCommand]
    private void CloseMemoWindow()
    {
        IsMemoWindowOpen = false;
    }

    [RelayCommand]
    private void OpenMemoSignerInfo()
    {
        if (ViewingMemo == null) return;
        var net = ViewingMemo.MemoRef.Network;
        var node = ViewingMemo.MemoRef.Node;
        if (net == null || node == null) return;
        IsMemoWindowOpen = false;
        InspectedUser = BuildUserInfo(net, node);
        IsUserInfoDialogOpen = true;
    }

    // --- Classic ChatRoomPasswordDialog ---
    public void OpenChatRoomPasswordDialog(ChatRoomListEntry roomEntry)
    {
        PasswordPromptRoomEntry = roomEntry;
        PasswordPromptTitleText = $"The room {roomEntry.Name} is password-protected.";
        PasswordPromptInput = string.Empty;
        PasswordPromptErrorVisible = false;
        IsChatRoomPasswordDialogOpen = true;
    }

    [RelayCommand]
    private void CancelChatRoomPasswordDialog()
    {
        IsChatRoomPasswordDialogOpen = false;
        PasswordPromptInput = string.Empty;
        PasswordPromptErrorVisible = false;
    }

    [RelayCommand]
    private void ConfirmChatRoomPassword()
    {
        var entry = PasswordPromptRoomEntry;
        if (entry == null) return;
        var pwd = PasswordPromptInput ?? string.Empty;
        if (!entry.RoomRef.TestPassword(pwd))
        {
            PasswordPromptErrorVisible = true;
            return;
        }

        IsChatRoomPasswordDialogOpen = false;
        PasswordPromptInput = string.Empty;
        PasswordPromptErrorVisible = false;
        entry.NetworkRef.JoinChat(entry.RoomRef, pwd);
        var convo = EnsureRoomConversation(entry.RoomRef, entry.NetworkRef);
        SelectConversation(convo);
        RebuildChatRooms();
        RefreshClassicSidebarCounts();
    }

    // --- Classic JoinChatroomDialog helpers ---
    private void RebuildJoinDialogExistingRooms()
    {
        JoinDialogExistingRooms.Clear();
        var net = JoinChatNetwork ?? SelectedNetwork;
        if (net == null) return;
        foreach (var room in net.ChatRooms.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            JoinDialogExistingRooms.Add(new ChatRoomListEntry(
                room.Id, room.Name, net.NetworkName, room.Users.Count, room.HasPassword, room.InRoom, room, net));
        }
    }

    [RelayCommand]
    private void SelectJoinDialogExistingRoom(ChatRoomListEntry? entry)
    {
        if (entry == null) return;
        JoinRoomName = entry.Name;
        JoinRoomIsPasswordProtected = entry.HasPassword;
        OnPropertyChanged(nameof(CanJoinChatroom));
    }

    // --- Classic InviteToChatDialog launched from UserMenu ---
    [RelayCommand]
    private void OpenInviteUserToChatFromUserMenu()
    {
        var peer = SelectedPeer;
        if (peer == null || peer.NodeRef == peer.NetworkRef.LocalNode)
        {
            StatusBanner = "Select an online friend to invite.";
            return;
        }
        var net = peer.NetworkRef;
        CloseAllDialogs();
        InvitablePeers.Clear();
        InvitablePeers.Add(peer);
        InviteChatTargetPeer = peer;

        InvitableChatRooms.Clear();
        foreach (var room in net.ChatRooms.Where(r => r.InRoom).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            InvitableChatRooms.Add(room);
        }
        InviteChatTargetRoom = InvitableChatRooms.FirstOrDefault();
        InviteChatMessageInput = string.Empty;
        InviteChatIncludePassword = false;
        IsInviteToChatDialogOpen = true;
        OnPropertyChanged(nameof(CanSendChatInvitation));
    }

    // --- Classic FilePropertiesWindow Actions ---
    [RelayCommand]
    private void RefreshFileOtherSources()
    {
        var props = InspectedFile;
        if (props?.FileRef == null) return;
        props.OtherSources.Clear();
        if (!string.IsNullOrWhiteSpace(props.InfoHash))
        {
            foreach (var res in SearchResults.Where(r =>
                string.Equals(r.InfoHash, props.InfoHash, StringComparison.OrdinalIgnoreCase)))
            {
                if (!props.OtherSources.Contains(res.PeerNick))
                {
                    props.OtherSources.Add(res.PeerNick);
                }
            }
        }
    }

    [RelayCommand]
    private void FetchFilePieces()
    {
        var props = InspectedFile;
        if (props?.FileRef is not RemoteFile rf) return;
        try
        {
            MeshCore.FileSystem.BeginGetFileDetails(rf.FullPath, details =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (details?.Pieces != null && InspectedFile != null)
                    {
                        InspectedFile.PieceHashes.Clear();
                        foreach (var piece in details.Pieces)
                        {
                            InspectedFile.PieceHashes.Add(piece);
                        }
                        InspectedFile.CanFetchPieces = false;
                    }
                });
            });
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to fetch pieces: {ex.Message}";
        }
    }

    // --- Classic FileTransferWindow Actions ---
    [RelayCommand]
    private void OpenTransferFileProperties()
    {
        var file = SelectedTransfer?.TransferRef.File;
        if (file == null) return;
        IsTransferDetailsDialogOpen = false;
        InspectedFile = BuildFileProperties(
            file,
            file is RemoteFile rf ? $"{rf.Node.NickName} ({rf.Node.NodeID})" : "You");
        IsFilePropertiesDialogOpen = true;
    }

    [RelayCommand]
    private void ToggleActiveTransferPause()
    {
        var item = SelectedTransfer;
        if (item == null) return;
        if (item.TransferRef.Status == FileTransferStatus.Paused)
        {
            item.TransferRef.Resume();
        }
        else
        {
            item.TransferRef.Pause();
        }
        item.RefreshFromModel();
    }

    [RelayCommand]
    private void CancelActiveTransferFromWindow()
    {
        var item = SelectedTransfer;
        if (item == null) return;
        item.TransferRef.Cancel();
        item.RefreshFromModel();
    }

    [RelayCommand]
    private void RemoveSelectedTransfer()
    {
        var item = SelectedTransfer;
        if (item == null) return;
        if (item.TransferRef.Status != FileTransferStatus.Completed &&
            item.TransferRef.Status != FileTransferStatus.Canceled)
        {
            item.TransferRef.Cancel();
        }
        MeshCore.FileTransferManager.RemoveTransfer(item.TransferRef);
        RebuildTransfers();
        RefreshClassicSidebarCounts();
    }

    // --- Classic Connections Context Menu Actions ---
    [RelayCommand]
    private async Task ReconnectSelectedConnectionAsync()
    {
        var conn = SelectedConnection;
        if (conn == null) return;
        var net = MeshCore.Networks.FirstOrDefault(n =>
            string.Equals(n.NetworkName, conn.NetworkName, StringComparison.OrdinalIgnoreCase)) ?? SelectedNetwork;
        if (net == null) return;
        if (!string.IsNullOrWhiteSpace(conn.RemoteNodeId) &&
            net.TrustedNodes.TryGetValue(conn.RemoteNodeId, out var trusted))
        {
            var stub = net.Nodes.TryGetValue(trusted.NodeId, out var onlineNode)
                ? onlineNode
                : new Node(net, trusted.NodeId);
            var msg = await net.ConnectToPeerAsync(stub);
            net.Core.SignalingService.TriggerPeerDiscovery(net, trusted.NodeId);
            StatusBanner = msg;
        }
        else
        {
            OpenConnectDialogCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void DeleteSelectedConnection()
    {
        var conn = SelectedConnection;
        if (conn == null) return;
        if (conn.ConnectionRef != null && !conn.IsDisconnected)
        {
            try { conn.ConnectionRef.Disconnect(); } catch { }
        }
        disconnectedConnections.RemoveAll(c =>
            string.Equals(c.RemoteNodeId, conn.RemoteNodeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Address, conn.Address, StringComparison.OrdinalIgnoreCase));
        ActiveConnections.Remove(conn);
        RefreshClassicSidebarCounts();
    }

    [RelayCommand]
    private void ClearDisconnectedConnections()
    {
        disconnectedConnections.Clear();
        RebuildConnections();
        RefreshClassicSidebarCounts();
    }

    // --- Classic SearchResultsPage Categories & Actions ---
    private void RebuildSearchCategories()
    {
        var allResults = activeSearch?.Results.ToList() ?? new List<SearchResult>();
        int countAudio = 0, countVideo = 0, countImages = 0, countDocs = 0, countFolders = 0, countOther = 0;

        foreach (var r in allResults)
        {
            if (r.Type == SearchResultType.Directory) { countFolders++; continue; }
            var classified = r.FileListing != null && r.FileListing.Type != FileType.Other
                ? r.FileListing.Type
                : SharedFileListing.ClassifyFileType(r.Name);
            switch (classified)
            {
                case FileType.Audio: countAudio++; break;
                case FileType.Video: countVideo++; break;
                case FileType.Image: countImages++; break;
                case FileType.Document: countDocs++; break;
                default: countOther++; break;
            }
        }

        SearchCategories.Clear();
        SearchCategories.Add(new SearchCategoryItemViewModel("All", "All Results", "avares://Meshwork.Client.Avalonia/Assets/stock_icons/system-search_16.png", allResults.Count, SelectedSearchCategoryKey == "All"));
        SearchCategories.Add(new SearchCategoryItemViewModel("Audio", "Audio", "avares://Meshwork.Client.Avalonia/Assets/stock_icons/audio-x-generic_16.png", countAudio, SelectedSearchCategoryKey == "Audio"));
        SearchCategories.Add(new SearchCategoryItemViewModel("Video", "Video", "avares://Meshwork.Client.Avalonia/Assets/stock_icons/video-x-generic_16.png", countVideo, SelectedSearchCategoryKey == "Video"));
        SearchCategories.Add(new SearchCategoryItemViewModel("Images", "Images", "avares://Meshwork.Client.Avalonia/Assets/stock_icons/image-x-generic_16.png", countImages, SelectedSearchCategoryKey == "Images"));
        SearchCategories.Add(new SearchCategoryItemViewModel("Documents", "Documents", "avares://Meshwork.Client.Avalonia/Assets/stock_icons/x-office-document_16.png", countDocs, SelectedSearchCategoryKey == "Documents"));
        SearchCategories.Add(new SearchCategoryItemViewModel("Folders", "Folders", "avares://Meshwork.Client.Avalonia/Assets/stock_icons/folder_16.png", countFolders, SelectedSearchCategoryKey == "Folders"));
        SearchCategories.Add(new SearchCategoryItemViewModel("Other", "Other", "avares://Meshwork.Client.Avalonia/Assets/stock_icons/text-x-generic_16.png", countOther, SelectedSearchCategoryKey == "Other"));
    }

    [RelayCommand]
    private void SelectSearchCategory(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        SelectedSearchCategoryKey = key;
        SelectedSearchFileType = key == "All" ? "All Types" : key;
        RebuildSearchCategories();
        RefreshFilteredSearchResults();
    }

    [RelayCommand]
    private void ToggleSearchFilterBar()
    {
        ShowSearchFilterBar = !ShowSearchFilterBar;
    }

    [RelayCommand]
    private void BrowseSelectedSearchResult()
    {
        var item = SelectedSearchResult;
        if (item == null) return;
        var parentPath = item.FullPath;
        if (!item.IsFolder)
        {
            var lastSlash = parentPath.LastIndexOf('/');
            if (lastSlash > 0)
            {
                parentPath = parentPath[..lastSlash];
            }
        }
        SelectedSectionIndex = 3;
        BrowseDirectory(parentPath);
    }

    [RelayCommand]
    private void SearchAgainActiveSearch(ActiveSearchSidebarItem? item)
    {
        var target = item?.SearchRef ?? activeSearch;
        if (target == null) return;
        SearchQuery = target.Name;
        ShowSearchResultsView = true;
        RunSearchCommand.Execute(null);
    }

    [RelayCommand]
    private void SetToolbarSearchScope(Network? network)
    {
        ToolbarSearchNetworkFilter = network;
        ToolbarSearchPlaceholder = network == null
            ? "Search for files"
            : $"Search '{network.NetworkName}' for files";
    }

    [RelayCommand]
    private void ClearToolbarSearchText()
    {
        ToolbarSearchText = string.Empty;
    }

    [RelayCommand]
    private void ExecuteNewSearchPageSubmit()
    {
        if (string.IsNullOrWhiteSpace(NewSearchEntryText)) return;
        SearchQuery = NewSearchEntryText.Trim();
        NewSearchEntryText = string.Empty;
        ShowSearchResultsView = true;
        RunSearchCommand.Execute(null);
    }

    // --- Classic Preferences: Connection Status + AutoConnect + Advanced Subpages ---
    [RelayCommand]
    private void SelectAdvancedSubpage(int index)
    {
        SelectedAdvancedSubpageIndex = Math.Clamp(index, 0, AdvancedSubpageNames.Count - 1);
    }

    private void RebuildAutoConnectFriends()
    {
        AutoConnectFriends.Clear();
        foreach (var net in MeshCore.Networks)
        {
            foreach (var trusted in net.TrustedNodes.Values.OrderBy(t => t.Identifier, StringComparer.OrdinalIgnoreCase))
            {
                var dest = trusted.GetFirstConnectableDestination(MeshCore);
                AutoConnectFriends.Add(new AutoConnectFriendItemViewModel(
                    net,
                    trusted,
                    dest?.ToString() ?? "<unknown>"));
            }
        }
    }

    [RelayCommand]
    private async Task RefreshConnectionStatusAsync()
    {
        if (OperatingSystem.IsBrowser())
        {
            ConnectionTcpPortStatus = "WebRTC DataChannel (Browser)";
            ConnectionFirewallStatus = "Serverless NAT traversal via WebRTC / ICE.";
            ConnectionNatStatus = "Browser WebRTC handles NAT traversal automatically.";
            ConnectionExternalIpStatus = "Managed by ICE / STUN";
            ConnectionIpv6Status = "Supported by browser";
            return;
        }

        var port = MeshCore.TcpListener?.LocalPort ?? Settings.TcpListenPort;
        ConnectionTcpPortStatus = port > 0 ? port.ToString() : "Disabled";
        ConnectionIpv6Status = System.Net.Sockets.Socket.OSSupportsIPv6 ? "Yes" : "No";
        ConnectionNatStatus = "Detecting...";
        ConnectionFirewallStatus = "Checking...";

        try
        {
            var stunHost = string.IsNullOrWhiteSpace(Settings.StunServer)
                ? SettingsBase.DefaultStunServer
                : Settings.StunServer;
            StunClient.StunServer = stunHost;
            var extAddr = await StunClient.GetExternalAddressAsync();

            if (extAddr != null)
            {
                var extIp = extAddr.ToString();
                ConnectionExternalIpStatus = extIp;
                SettingsExternalIp = extIp;
                ConnectionNatStatus = "External address detected via STUN.";
                ConnectionFirewallStatus = "Meshwork will operate properly with the port closed (WebRTC active).";
            }
            else
            {
                ConnectionExternalIpStatus = string.IsNullOrWhiteSpace(SettingsExternalIp) ? "Unknown" : SettingsExternalIp;
                ConnectionNatStatus = "Unable to detect NAT router via STUN.";
                ConnectionFirewallStatus = "Meshwork will operate properly with the port closed.";
            }
        }
        catch
        {
            ConnectionNatStatus = "Unable to detect NAT router.";
            ConnectionFirewallStatus = "Meshwork will operate properly with the port closed.";
        }
    }

    // --- Classic UserInfoDialog Actions Menu ---
    [RelayCommand]
    private void UserInfoSendMessage()
    {
        if (InspectedUser == null || InspectedUser.IsLocal) return;
        var net = InspectedUser.NetworkRef;
        var node = InspectedUser.NodeRef;
        IsUserInfoDialogOpen = false;
        SelectedNetwork = net;
        var convo = EnsureDirectConversation(node, net);
        SelectedSectionIndex = 1;
        SelectConversation(convo);
    }

    [RelayCommand]
    private void UserInfoBrowseFiles()
    {
        if (InspectedUser == null) return;
        var net = InspectedUser.NetworkRef;
        var node = InspectedUser.NodeRef;
        IsUserInfoDialogOpen = false;
        SelectedSectionIndex = 3;
        BrowseDirectory($"/{net.NetworkID}/{node.NodeID}");
    }

    [RelayCommand]
    private void UserInfoInviteToChat()
    {
        if (InspectedUser == null || InspectedUser.IsLocal) return;
        SelectedMapNode = InspectedUser.NodeRef;
        IsUserInfoDialogOpen = false;
        OpenInviteUserToChatFromUserMenu();
    }

    [RelayCommand]
    private void UserInfoConnect()
    {
        if (InspectedUser == null || !InspectedUser.CanConnect) return;
        SelectedMapNode = InspectedUser.NodeRef;
        IsUserInfoDialogOpen = false;
        ConnectSelectedPeerCommand.Execute(null);
    }

    // --- Classic Context Menu "Trust" ---
    [RelayCommand]
    private void TrustSelectedPeer()
    {
        RequestSelectedPeerKeyCommand.Execute(null);
    }

    [RelayCommand]
    private void CloseConversationByItem(ChatConversationItem? item)
    {
        if (item == null) return;
        CloseConversation(item);
        RefreshClassicSidebarCounts();
    }
}
