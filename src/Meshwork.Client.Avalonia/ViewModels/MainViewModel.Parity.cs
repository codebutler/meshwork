using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileIndexing;
using Meshwork.Backend.Feature.FileSearch;

namespace Meshwork.Client.Avalonia.ViewModels;

public sealed partial class MainViewModel
{
    private readonly Dictionary<string, Bitmap?> avatarBitmapCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> requestedAvatarNodeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<PendingChatInviteViewModel> pendingChatInvites = new();
    private readonly Queue<PendingIncomingKeyViewModel> pendingIncomingKeys = new();
    private Memo? editingMemoRef;

    public ObservableCollection<NetworkListItemViewModel> NetworkItems { get; } = new();
    public ObservableCollection<NetworkUserGroupViewModel> NetworkUserGroups { get; } = new();
    public ObservableCollection<SavedSearchSidebarItem> SavedSearches { get; } = new();
    public ObservableCollection<PeerSummaryItem> InvitablePeers { get; } = new();
    public ObservableCollection<StartupProblemItemViewModel> StartupProblems { get; } = new();

    public IReadOnlyList<string> SearchFileTypeOptions { get; } = ["All Types", "Audio", "Video", "Images", "Documents", "Other"];
    public IReadOnlyList<string> SearchScopeOptions { get; } = ["All Networks", "Selected Network"];

    public bool IsDesktopPlatform => !OperatingSystem.IsBrowser();
    public bool HasMultipleNetworks => Networks.Count > 1;
    public bool HasStartupProblems => StartupProblems.Count > 0;
    public bool HasLocalAvatar => LocalAvatarBitmap != null;
    public bool CanEditOrDeleteSelectedMemo => SelectedMemo?.IsMine == true;
    public bool CanInviteToActiveChat => HasActiveConversation && SelectedConversation?.IsRoom == true;
    public bool CanOpenSelectedTransferFile => SelectedTransfer?.CanOpenLocalFile == true;
    public string CurrentPrivateKeyBase64 => Settings.PrivateKey ?? string.Empty;

    public string WindowTitle => TotalUnreadMessages > 0
        ? $"({TotalUnreadMessages}) Meshwork 3.0 (Protocol Version: {Core.ProtocolVersion})"
        : $"Meshwork 3.0 (Protocol Version: {Core.ProtocolVersion})";

    [ObservableProperty]
    private int totalUnreadMessages;

    [ObservableProperty]
    private Bitmap? localAvatarBitmap;

    [ObservableProperty]
    private NetworkListItemViewModel? selectedNetworkItem;

    [ObservableProperty]
    private string newNetworkNameInput = string.Empty;

    // Additional classic dialogs
    [ObservableProperty]
    private bool isInviteToChatDialogOpen;

    [ObservableProperty]
    private bool isChatInviteDialogOpen;

    [ObservableProperty]
    private bool isAcceptKeyDialogOpen;

    [ObservableProperty]
    private bool isUserInfoDialogOpen;

    [ObservableProperty]
    private bool isFilePropertiesDialogOpen;

    [ObservableProperty]
    private bool isTransferDetailsDialogOpen;

    [ObservableProperty]
    private bool isIndexingStatusDialogOpen;

    [ObservableProperty]
    private bool isStartupProblemsDialogOpen;

    [ObservableProperty]
    private bool isEditFriendDialogOpen;

    [ObservableProperty]
    private bool showPacketInspector;

    [ObservableProperty]
    private bool selectedTrustedAllowProfile = true;

    [ObservableProperty]
    private bool selectedTrustedAllowConnect = true;

    [ObservableProperty]
    private string selectedTrustedDestinationsText = string.Empty;

    [ObservableProperty]
    private string selectedTrustedArmoredKey = string.Empty;

    [ObservableProperty]
    private TrustedPeerItemViewModel? selectedConnectTrustedPeer;

    [ObservableProperty]
    private bool showNewFriendConnectSection = true;

    public bool HasTrustedPeersInSelectedNetwork => TrustedPeers.Count > 0;

    // Chatroom Invite dialog state
    [ObservableProperty]
    private PeerSummaryItem? inviteChatTargetPeer;

    [ObservableProperty]
    private string inviteChatMessageInput = "Come join this chatroom!";

    [ObservableProperty]
    private PendingChatInviteViewModel? activeChatInvite;

    [ObservableProperty]
    private string acceptChatInvitePassword = string.Empty;

    // Accept Public Key dialog state
    [ObservableProperty]
    private PendingIncomingKeyViewModel? activeIncomingKey;

    // Memo edit modal titles
    [ObservableProperty]
    private string memoDialogTitle = "Post Memo";

    [ObservableProperty]
    private string memoDialogSubmitLabel = "Post Signed Memo";

    // User Info & File Properties inspection state
    [ObservableProperty]
    private UserInfoViewModel? inspectedUser;

    [ObservableProperty]
    private FilePropertiesViewModel? inspectedFile;

    // Advanced Search filters
    [ObservableProperty]
    private string selectedSearchFileType = "All Types";

    [ObservableProperty]
    private string selectedSearchScope = "All Networks";

    [ObservableProperty]
    private string searchMinSizeMb = string.Empty;

    [ObservableProperty]
    private string searchMaxSizeMb = string.Empty;

    [ObservableProperty]
    private string saveSearchNameInput = string.Empty;

    // Speed limits & autoconnect preferences
    [ObservableProperty]
    private bool settingsEnableDownloadLimit;

    [ObservableProperty]
    private int settingsDownloadLimitKb = 80;

    [ObservableProperty]
    private bool settingsEnableUploadLimit;

    [ObservableProperty]
    private int settingsUploadLimitKb = 10;

    [ObservableProperty]
    private int settingsAutoConnectCount = 2;

    // Identity key management
    [ObservableProperty]
    private string importPrivateKeyInput = string.Empty;

    [ObservableProperty]
    private bool confirmRegenerateKey;

    // Indexing & hashing status
    [ObservableProperty]
    private bool isIndexingOrHashing;

    [ObservableProperty]
    private string indexingStatusText = "Idle";

    [ObservableProperty]
    private string indexingCurrentFile = string.Empty;

    [ObservableProperty]
    private int hashingFilesRemaining;

    partial void OnTotalUnreadMessagesChanged(int value) => OnPropertyChanged(nameof(WindowTitle));
    partial void OnLocalAvatarBitmapChanged(Bitmap? value) => OnPropertyChanged(nameof(HasLocalAvatar));
    partial void OnSelectedMemoChanged(MemoItemViewModel? value) => OnPropertyChanged(nameof(CanEditOrDeleteSelectedMemo));
    partial void OnSelectedTransferChanged(TransferItemViewModel? value) => OnPropertyChanged(nameof(CanOpenSelectedTransferFile));

    partial void OnIsInviteToChatDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsChatInviteDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsAcceptKeyDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsUserInfoDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsFilePropertiesDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsTransferDetailsDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsIndexingStatusDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsStartupProblemsDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));
    partial void OnIsEditFriendDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyDialogOpen));

    partial void OnSelectedNetworkItemChanged(NetworkListItemViewModel? value)
    {
        if (value?.NetworkRef != null && !ReferenceEquals(SelectedNetwork, value.NetworkRef))
        {
            SelectedNetwork = value.NetworkRef;
        }
    }

    partial void OnSelectedSearchFileTypeChanged(string value) => RefreshFilteredSearchResults();
    partial void OnSearchMinSizeMbChanged(string value) => RefreshFilteredSearchResults();
    partial void OnSearchMaxSizeMbChanged(string value) => RefreshFilteredSearchResults();

    private void SubscribeParityEvents()
    {
        AvatarManager.AvatarsChanged += OnAvatarsChanged;
        MeshCore.ShareBuilder.StartedIndexing += OnShareIndexingChanged;
        MeshCore.ShareBuilder.FinishedIndexing += OnShareIndexingChanged;
        MeshCore.ShareBuilder.StoppedIndexing += OnShareIndexingChanged;
        MeshCore.ShareBuilder.IndexingFile += OnShareIndexingFile;
        MeshCore.ShareHasher.QueueChanged += OnShareHashingChanged;
        MeshCore.ShareHasher.StartedHashingFile += OnShareHasherTaskChanged;
        MeshCore.ShareHasher.FinishedHashingFile += OnShareHasherTaskChanged;
    }

    private void UnsubscribeParityEvents()
    {
        AvatarManager.AvatarsChanged -= OnAvatarsChanged;
        MeshCore.ShareBuilder.StartedIndexing -= OnShareIndexingChanged;
        MeshCore.ShareBuilder.FinishedIndexing -= OnShareIndexingChanged;
        MeshCore.ShareBuilder.StoppedIndexing -= OnShareIndexingChanged;
        MeshCore.ShareBuilder.IndexingFile -= OnShareIndexingFile;
        MeshCore.ShareHasher.QueueChanged -= OnShareHashingChanged;
        MeshCore.ShareHasher.StartedHashingFile -= OnShareHasherTaskChanged;
        MeshCore.ShareHasher.FinishedHashingFile -= OnShareHasherTaskChanged;

        foreach (var bmp in avatarBitmapCache.Values)
        {
            try { bmp?.Dispose(); } catch { }
        }
        avatarBitmapCache.Clear();
    }

    private void InitParityState()
    {
        RefreshLocalAvatarPreview();
        RebuildNetworkItems();
        RebuildSavedSearches();
        RefreshIndexingStatus();

        StartupProblems.Clear();
        foreach (var failed in MeshCore.FailedTransportListeners)
        {
            StartupProblems.Add(new StartupProblemItemViewModel(
                failed.Listener?.ToString() ?? "Network Listener",
                failed.Error?.Message ?? "Unknown startup error"));
        }
        OnPropertyChanged(nameof(HasStartupProblems));
        if (StartupProblems.Count > 0)
        {
            StatusBanner = $"Startup warning: {StartupProblems.Count} network listener(s) failed to start.";
            IsStartupProblemsDialogOpen = true;
        }
    }

    private void CloseParityDialogs()
    {
        IsInviteToChatDialogOpen = false;
        IsChatInviteDialogOpen = false;
        IsAcceptKeyDialogOpen = false;
        IsUserInfoDialogOpen = false;
        IsFilePropertiesDialogOpen = false;
        IsTransferDetailsDialogOpen = false;
        IsIndexingStatusDialogOpen = false;
        IsStartupProblemsDialogOpen = false;
        IsEditFriendDialogOpen = false;
    }

    private bool IsAnyParityDialogOpen =>
        IsInviteToChatDialogOpen ||
        IsChatInviteDialogOpen ||
        IsAcceptKeyDialogOpen ||
        IsUserInfoDialogOpen ||
        IsFilePropertiesDialogOpen ||
        IsTransferDetailsDialogOpen ||
        IsIndexingStatusDialogOpen ||
        IsStartupProblemsDialogOpen ||
        IsEditFriendDialogOpen;

    [RelayCommand]
    private void OpenEditFriendDialog()
    {
        var target = SelectedTrustedPeer;
        if (target == null)
        {
            StatusBanner = "Select a trusted friend to edit.";
            return;
        }

        SyncEditFriendFields(target);
        IsEditFriendDialogOpen = true;
    }

    [RelayCommand]
    private void CloseEditFriendDialog()
    {
        ClearPendingNewFriendState();
        IsEditFriendDialogOpen = false;
    }

    private void SyncEditFriendFields(TrustedPeerItemViewModel? value)
    {
        if (value == null)
        {
            SelectedTrustedAllowProfile = false;
            SelectedTrustedAllowConnect = false;
            SelectedTrustedDestinationsText = string.Empty;
            SelectedTrustedArmoredKey = string.Empty;
            return;
        }

        SelectedTrustedAllowProfile = value.TrustedRef.AllowProfile;
        SelectedTrustedAllowConnect = value.TrustedRef.AllowConnect;
        var dests = value.TrustedRef.GetDestinations(MeshCore);
        SelectedTrustedDestinationsText = dests != null && dests.Length > 0
            ? string.Join(Environment.NewLine, dests.Select(d => $"{d.FriendlyTypeName}: {d}"))
            : "Discovered automatically via serverless P2P / LAN";
        try
        {
            SelectedTrustedArmoredKey = new PublicKey(value.Identifier, value.NodeId).ToArmoredString();
        }
        catch
        {
            SelectedTrustedArmoredKey = value.NodeId;
        }
    }

    [RelayCommand]
    private void ToggleNewFriendConnectSection()
    {
        ShowNewFriendConnectSection = !ShowNewFriendConnectSection;
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task ConnectSelectedTrustedFriendAsync()
    {
        var target = SelectedConnectTrustedPeer ?? SelectedTrustedPeer;
        if (SelectedNetwork == null || target == null)
        {
            StatusBanner = "Select a trusted friend to connect to.";
            return;
        }

        try
        {
            IsConnectDialogOpen = false;
            ConnectToInput = string.Empty;

            if (SelectedNetwork.Nodes.TryGetValue(target.NodeId, out var onlineNode))
            {
                var status = await SelectedNetwork.ConnectToPeerAsync(onlineNode);
                StatusBanner = status;
                return;
            }

            var stub = new Node(SelectedNetwork, target.NodeId);
            var result = await SelectedNetwork.ConnectToPeerAsync(stub);
            SelectedNetwork.Core.SignalingService.TriggerPeerDiscovery(SelectedNetwork, target.NodeId);
            StatusBanner = result;
        }
        catch (Exception ex)
        {
            StatusBanner = $"Connect failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CloseConversation(ChatConversationItem? item)
    {
        if (item == null)
        {
            return;
        }
        var net = item.NetworkRef ?? SelectedNetwork;
        try
        {
            if (net != null && item.RoomRef != null && item.RoomRef.InRoom)
            {
                net.LeaveChat(item.RoomRef);
                StatusBanner = $"Left chatroom {item.RoomRef.Name}.";
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"Leave chat failed: {ex.Message}";
        }
        ChatConversations.Remove(item);
        RecalculateUnreadMessages();
        if (ReferenceEquals(SelectedConversation, item))
        {
            SelectedConversation = ChatConversations.FirstOrDefault();
            if (SelectedConversation == null)
            {
                IsShowingChatroomList = true;
            }
        }
        RebuildChatRooms();
    }

    // ------------------------------------------------------------------
    // Multi-Network Management & Grouped Users Sidebar
    // ------------------------------------------------------------------

    private void RebuildNetworkItems()
    {
        var prevId = SelectedNetworkItem?.NetworkId ?? SelectedNetwork?.NetworkID;
        NetworkItems.Clear();
        foreach (var net in MeshCore.Networks)
        {
            NetworkItems.Add(new NetworkListItemViewModel(
                net.NetworkID,
                net.NetworkName,
                net.Nodes.Count,
                net.TrustedNodes.Count,
                net));
        }

        SelectedNetworkItem = NetworkItems.FirstOrDefault(n => string.Equals(n.NetworkId, prevId, StringComparison.OrdinalIgnoreCase))
            ?? NetworkItems.FirstOrDefault();
        OnPropertyChanged(nameof(HasMultipleNetworks));
    }

    private void RebuildNetworkUserGroups()
    {
        NetworkUserGroups.Clear();
        foreach (var net in MeshCore.Networks)
        {
            var group = new NetworkUserGroupViewModel(net);
            foreach (var node in net.Nodes.Values.OrderBy(n => n != net.LocalNode).ThenBy(n => n.NickName))
            {
                group.Users.Add(CreatePeerSummaryItem(net, node));
            }
            NetworkUserGroups.Add(group);
        }
    }

    private PeerSummaryItem CreatePeerSummaryItem(Network net, Node node)
    {
        var isLocal = node == net.LocalNode;
        var status = isLocal
            ? "Local Node"
            : node.IsConnectedLocally
                ? "Direct Peer"
                : "Mesh Hop";
        var isTrusted = isLocal || net.TrustedNodes.ContainsKey(node.NodeID);
        string stats;
        if (!isLocal && !isTrusted)
        {
            stats = "Untrusted Node";
        }
        else if (!isLocal && !node.FinishedKeyExchange)
        {
            stats = "Creating encrypted session...";
        }
        else if (node.Files > 0)
        {
            stats = $"{node.Files:N0} Files ({TransferItemViewModel.FormatBytes(node.Bytes)})";
        }
        else
        {
            stats = "No shared files";
        }
        var ep = node.FirstConnectableDestination?.ToString() ?? (node.Verified ? "Verified" : "Untrusted");
        var isSelected = SelectedMapNode != null && string.Equals(SelectedMapNode.NodeID, node.NodeID, StringComparison.OrdinalIgnoreCase);
        return new PeerSummaryItem(
            node.NodeID,
            node.NickName ?? ShortenId(node.NodeID),
            status,
            ep,
            stats,
            node.Verified,
            node.IsConnectedLocally,
            node,
            net,
            GetAvatarBitmap(node.NodeID),
            isSelected);
    }

    [RelayCommand]
    private void SelectGroupedPeer(PeerSummaryItem? item)
    {
        if (item == null)
        {
            return;
        }

        if (!ReferenceEquals(SelectedNetwork, item.NetworkRef))
        {
            SelectedNetwork = item.NetworkRef;
        }
        SelectedPeer = MeshPeers.FirstOrDefault(p => string.Equals(p.NodeId, item.NodeId, StringComparison.OrdinalIgnoreCase)) ?? item;
        SelectedMapNode = item.NodeRef;
    }

    [RelayCommand]
    private void AddNetwork()
    {
        var name = NewNetworkNameInput?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusBanner = "Enter a network name to join.";
            return;
        }

        var info = new NetworkInfo { NetworkName = name };
        if (MeshCore.GetNetwork(info.NetworkId) != null)
        {
            StatusBanner = $"You are already joined to '{name}'.";
            return;
        }

        try
        {
            if (!Settings.Networks.Any(n => string.Equals(n.NetworkId, info.NetworkId, StringComparison.OrdinalIgnoreCase)))
            {
                Settings.Networks.Add(info);
            }
            var net = MeshCore.AddNetwork(info);
            Settings.SyncNetworkInfoAndSave(MeshCore);
            NewNetworkNameInput = string.Empty;
            SelectedNetwork = net;
            RebuildNetworkItems();
            RebuildNetworkUserGroups();
            GenerateInvite();
            StatusBanner = $"Joined network '{net.NetworkName}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to add network: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RemoveSelectedNetwork()
    {
        var target = SelectedNetworkItem?.NetworkRef ?? SelectedNetwork;
        if (target == null)
        {
            return;
        }

        if (MeshCore.Networks.Length <= 1)
        {
            StatusBanner = "You must keep at least one active network.";
            return;
        }

        try
        {
            var removedName = target.NetworkName;
            var removedId = target.NetworkID;
            MeshCore.RemoveNetwork(target);
            Settings.Networks.RemoveAll(n => string.Equals(n.NetworkId, removedId, StringComparison.OrdinalIgnoreCase));
            Settings.SyncNetworkInfoAndSave(MeshCore);
            RebuildNetworkItems();
            RebuildNetworkUserGroups();
            GenerateInvite();
            StatusBanner = $"Removed network '{removedName}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to remove network: {ex.Message}";
        }
    }

    private Network ResolveOrJoinInviteNetwork(string? inviteNetworkName, out bool joinedNew)
    {
        joinedNew = false;
        if (!string.IsNullOrWhiteSpace(inviteNetworkName))
        {
            var existing = MeshCore.Networks.FirstOrDefault(n =>
                string.Equals(n.NetworkName, inviteNetworkName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                return existing;
            }

            var info = new NetworkInfo { NetworkName = inviteNetworkName.Trim() };
            if (!Settings.Networks.Any(n => string.Equals(n.NetworkId, info.NetworkId, StringComparison.OrdinalIgnoreCase)))
            {
                Settings.Networks.Add(info);
            }
            var created = MeshCore.AddNetwork(info);
            joinedNew = true;
            return created;
        }

        return SelectedNetwork ?? MeshCore.Networks.First();
    }

    // ------------------------------------------------------------------
    // Avatars: Decode, Cache, Local Picker & Peer Sync
    // ------------------------------------------------------------------

    private void OnAvatarsChanged(object? sender, EventArgs e) => RunOnUi(() =>
    {
        foreach (var bmp in avatarBitmapCache.Values)
        {
            try { bmp?.Dispose(); } catch { }
        }
        avatarBitmapCache.Clear();
        RefreshLocalAvatarPreview();
        RebuildMeshPeers();
        RebuildNetworkUserGroups();
        if (IsUserInfoDialogOpen && InspectedUser != null)
        {
            InspectedUser = BuildUserInfo(InspectedUser.NetworkRef, InspectedUser.NodeRef);
        }
        MapLayoutVersion++;
    });

    private void OnNetworkReceivedAvatar(Network network, Node node, byte[] avatarData) => RunOnUi(() =>
    {
        if (node == null || avatarData == null || avatarData.Length == 0)
        {
            return;
        }
        AvatarManager.SetAvatar(node.NodeID, avatarData);
    });

    private void MaybeRequestPeerAvatar(Network network, Node node)
    {
        if (node == null || node == network.LocalNode || node.AvatarSize <= 0 || !node.FinishedKeyExchange)
        {
            return;
        }
        if (AvatarManager.GetAvatarBytes(node.NodeID).Length > 0)
        {
            return;
        }
        var requestKey = $"{network.NetworkID}:{node.NodeID}:{node.AvatarSize}";
        if (!requestedAvatarNodeIds.Add(requestKey))
        {
            return;
        }
        try
        {
            network.RequestAvatar(node);
        }
        catch (Exception ex)
        {
            LoggingService.LogDebug("Avatar request skipped for {0}: {1}", node.NickName, ex.Message);
        }
    }

    private Bitmap? GetAvatarBitmap(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return null;
        }
        if (avatarBitmapCache.TryGetValue(nodeId, out var cached))
        {
            return cached;
        }
        var bytes = AvatarManager.GetAvatarBytes(nodeId);
        if (bytes == null || bytes.Length == 0)
        {
            avatarBitmapCache[nodeId] = null;
            return null;
        }

        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new Bitmap(ms);
            avatarBitmapCache[nodeId] = bmp;
            return bmp;
        }
        catch
        {
            avatarBitmapCache[nodeId] = null;
            return null;
        }
    }

    private void RefreshLocalAvatarPreview()
    {
        LocalAvatarBitmap = GetAvatarBitmap(MeshCore.MyNodeID);
    }

    public void SetLocalAvatarBytes(byte[]? bytes)
    {
        try
        {
            if (bytes != null && bytes.Length > 2 * 1024 * 1024)
            {
                StatusBanner = "Avatar image must be smaller than 2 MB.";
                return;
            }
            AvatarManager.SetLocalAvatar(MeshCore, bytes);
            RefreshLocalAvatarPreview();
            StatusBanner = bytes == null || bytes.Length == 0
                ? "Cleared avatar."
                : "Updated avatar and announced to connected friends.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to update avatar: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearLocalAvatar() => SetLocalAvatarBytes(null);

    // ------------------------------------------------------------------
    // Chatroom Invitations (Send & Receive Dialog)
    // ------------------------------------------------------------------

    [RelayCommand]
    private void OpenInviteToChatDialog()
    {
        if (SelectedConversation?.RoomRef == null)
        {
            StatusBanner = "Open a chatroom first to invite a friend.";
            return;
        }

        var room = SelectedConversation.RoomRef;
        var net = SelectedConversation.NetworkRef ?? SelectedNetwork;
        if (net == null)
        {
            return;
        }

        InvitablePeers.Clear();
        foreach (var node in net.Nodes.Values
            .Where(n => n != net.LocalNode && !room.Users.ContainsKey(n.NodeID))
            .OrderBy(n => n.NickName))
        {
            InvitablePeers.Add(CreatePeerSummaryItem(net, node));
        }

        if (InvitablePeers.Count == 0)
        {
            StatusBanner = "No other online friends in this network to invite.";
            return;
        }

        CloseAllDialogs();
        InvitableChatRooms.Clear();
        foreach (var joinedRoom in net.ChatRooms.Where(r => r.InRoom).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            InvitableChatRooms.Add(joinedRoom);
        }
        InviteChatTargetRoom = InvitableChatRooms.FirstOrDefault(r => ReferenceEquals(r, room)) ?? room;
        InviteChatTargetPeer = InvitablePeers.FirstOrDefault();
        InviteChatMessageInput = string.Empty;
        InviteChatIncludePassword = false;
        OnPropertyChanged(nameof(InviteRoomHasPassword));
        OnPropertyChanged(nameof(CanSendChatInvitation));
        IsInviteToChatDialogOpen = true;
    }

    [RelayCommand]
    private void SendChatInvitation()
    {
        var targetRoom = InviteChatTargetRoom ?? SelectedConversation?.RoomRef;
        var target = InviteChatTargetPeer;
        if (targetRoom == null || target == null)
        {
            StatusBanner = "Select a friend and chatroom to invite.";
            return;
        }

        var net = SelectedConversation?.NetworkRef ?? target.NetworkRef ?? SelectedNetwork;
        if (net == null)
        {
            return;
        }

        try
        {
            // Classic security parity: ONLY include room password if user explicitly checked "Include password in invitation"
            var passwordToSend = targetRoom.HasPassword && InviteChatIncludePassword
                ? (targetRoom.Password ?? string.Empty)
                : string.Empty;
            net.SendChatInvitation(
                target.NodeRef,
                targetRoom,
                InviteChatMessageInput?.Trim() ?? string.Empty,
                passwordToSend);
            IsInviteToChatDialogOpen = false;
            StatusBanner = $"Invited {target.NickName} to {targetRoom.Name}.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to send chat invite: {ex.Message}";
        }
    }

    private void EnqueueIncomingChatInvite(Network network, Node inviteFrom, ChatRoom room, ChatInviteInfo invitation)
    {
        var item = new PendingChatInviteViewModel(
            network,
            inviteFrom,
            room,
            room?.Name ?? invitation.RoomName ?? "#chat",
            inviteFrom?.NickName ?? ShortenId(inviteFrom?.NodeID),
            network.NetworkName,
            invitation.Message?.Trim() ?? string.Empty,
            invitation.Password ?? string.Empty,
            room?.HasPassword == true || !string.IsNullOrEmpty(invitation.Password));

        pendingChatInvites.Enqueue(item);
        if (!IsChatInviteDialogOpen)
        {
            ShowNextChatInvite();
        }
    }

    private void ShowNextChatInvite()
    {
        if (pendingChatInvites.Count == 0)
        {
            ActiveChatInvite = null;
            IsChatInviteDialogOpen = false;
            return;
        }

        ActiveChatInvite = pendingChatInvites.Dequeue();
        AcceptChatInvitePassword = ActiveChatInvite.SuggestedPassword;
        ShowChatInvitePassword = false;
        OnPropertyChanged(nameof(CanAcceptPendingChatInvite));
        IsChatInviteDialogOpen = true;
    }

    [RelayCommand]
    private void AcceptChatInvite()
    {
        var invite = ActiveChatInvite;
        if (invite == null)
        {
            IsChatInviteDialogOpen = false;
            return;
        }

        try
        {
            var password = string.IsNullOrEmpty(AcceptChatInvitePassword) ? null : AcceptChatInvitePassword;
            if (!invite.RoomRef.InRoom)
            {
                invite.NetworkRef.JoinOrCreateChat(invite.RoomName, password);
            }
            RebuildChatRooms();
            var joinedRoom = invite.NetworkRef.ChatRooms.FirstOrDefault(r =>
                string.Equals(r.Name, invite.RoomName, StringComparison.OrdinalIgnoreCase)) ?? invite.RoomRef;
            SelectedConversation = EnsureRoomConversation(joinedRoom, invite.NetworkRef);
            IsShowingChatroomList = false;
            SelectedSectionIndex = 1;
            StatusBanner = $"Joined chatroom {invite.RoomName}.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to join invited chatroom: {ex.Message}";
        }

        ShowNextChatInvite();
    }

    [RelayCommand]
    private void DeclineChatInvite()
    {
        var name = ActiveChatInvite?.RoomName;
        ShowNextChatInvite();
        if (!string.IsNullOrEmpty(name))
        {
            StatusBanner = $"Declined invitation to {name}.";
        }
    }

    // ------------------------------------------------------------------
    // Accept Incoming Public Key & Request Public Key
    // ------------------------------------------------------------------

    private void EnqueueIncomingPublicKey(Network network, ReceivedKeyEventArgs args)
    {
        var rawKey = args.Key.Key?.Trim() ?? string.Empty;
        var nick = !string.IsNullOrWhiteSpace(args.Key.Info)
            ? args.Key.Info
            : (args.Node?.NickName ?? "Unknown Peer");
        string nodeId;
        try
        {
            var parsed = new PublicKey(nick, rawKey);
            nodeId = parsed.Fingerprint;
        }
        catch
        {
            nodeId = args.Node?.NodeID ?? rawKey;
        }

        var connText = args.Connection != null
            ? $"{args.Connection.RemoteAddress ?? "Peer"} ({(args.Connection.Incoming ? "Incoming" : "Outgoing")})"
            : string.Empty;

        var item = new PendingIncomingKeyViewModel(
            network,
            nick,
            nodeId,
            rawKey,
            network.NetworkName,
            args.Node,
            connText);

        pendingIncomingKeys.Enqueue(item);
        if (!IsAcceptKeyDialogOpen)
        {
            ShowNextIncomingKey();
        }
    }

    private void ShowNextIncomingKey()
    {
        if (pendingIncomingKeys.Count == 0)
        {
            StopAcceptKeyCountdown();
            ActiveIncomingKey = null;
            IsAcceptKeyDialogOpen = false;
            return;
        }

        ActiveIncomingKey = pendingIncomingKeys.Dequeue();
        IsAcceptKeyDialogOpen = true;
        StartAcceptKeyCountdown();
    }

    [RelayCommand]
    private void AcceptIncomingKey()
    {
        var pending = ActiveIncomingKey;
        if (pending == null)
        {
            IsAcceptKeyDialogOpen = false;
            return;
        }

        try
        {
            var pub = new PublicKey(pending.NickName, pending.KeyText);
            var trusted = new TrustedNodeInfo(pending.NickName, pub.Fingerprint, pub.Fingerprint);
            if (!pending.NetworkRef.TryGetTrustedNode(trusted.NodeId, out _))
            {
                pending.NetworkRef.AddTrustedNode(trusted);
                Settings.SyncNetworkInfoAndSave(MeshCore);
            }

            if (pending.NetworkRef.Nodes.TryGetValue(trusted.NodeId, out var onlineNode) && !onlineNode.FinishedKeyExchange)
            {
                try { onlineNode.CreateNewSessionKey(); } catch { }
            }

            if (Settings.AutoDiscoveryEnabled)
            {
                MeshCore.SignalingService.TriggerNetworkDiscovery(pending.NetworkRef);
            }

            RebuildTrustedPeers();
            RebuildMeshPeers();
            RebuildNetworkUserGroups();
            StatusBanner = $"Trusted public key for {trusted.Identifier} ({ShortenId(trusted.NodeId)}).";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Failed to trust key: {ex.Message}";
        }

        ShowNextIncomingKey();
    }

    [RelayCommand]
    private void DeclineIncomingKey()
    {
        var who = ActiveIncomingKey?.NickName;
        ShowNextIncomingKey();
        if (!string.IsNullOrEmpty(who))
        {
            StatusBanner = $"Declined public key from {who}.";
        }
    }

    [RelayCommand]
    private void RequestSelectedPeerKey()
    {
        var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
        var net = target?.Network ?? SelectedNetwork;
        if (net == null || target == null || target == net.LocalNode)
        {
            StatusBanner = "Select a remote friend first to request their public key.";
            return;
        }

        try
        {
            net.RequestPublicKey(target);
            StatusBanner = $"Requested Ed25519 public key from {target.NickName}…";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Key request failed: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------
    // Edit Existing Memo
    // ------------------------------------------------------------------

    [RelayCommand]
    private void OpenEditMemoDialog()
    {
        var target = SelectedMemo;
        if (target == null || !target.IsMine)
        {
            StatusBanner = "Select one of your own memos to edit.";
            return;
        }

        CloseAllDialogs();
        editingMemoRef = target.MemoRef;
        MemoDialogTitle = "Edit Memo";
        MemoDialogSubmitLabel = "Post";
        MemoPostNetwork = target.MemoRef.Network;
        NewMemoSubject = target.Subject;
        NewMemoText = target.Text;
        IsPostMemoDialogOpen = true;
    }

    // ------------------------------------------------------------------
    // User Info Dialog
    // ------------------------------------------------------------------

    [RelayCommand]
    private void OpenUserInfoDialog()
    {
        var target = SelectedMapNode ?? SelectedPeer?.NodeRef;
        var net = target?.Network ?? SelectedNetwork;
        if (target == null || net == null)
        {
            StatusBanner = "Select a user first to view their details.";
            return;
        }

        CloseAllDialogs();
        InspectedUser = BuildUserInfo(net, target);
        IsUserInfoDialogOpen = true;
    }

    private UserInfoViewModel BuildUserInfo(Network net, Node node)
    {
        var isLocal = node == net.LocalNode;
        var status = isLocal
            ? "Local Node (You)"
            : node.IsConnectedLocally
                ? "Connected Directly"
                : "Online via Mesh Routing";

        var verification = isLocal
            ? "Local Ed25519 Identity"
            : node.Verified
                ? (node.FinishedKeyExchange ? "Ed25519 Verified • E2E ChaCha20-Poly1305 Active" : "Ed25519 Verified")
                : "Unverified";

        var clientText = string.IsNullOrWhiteSpace(node.ClientName)
            ? "Unknown"
            : $"{node.ClientName} {node.ClientVersion}".Trim();

        var osText = isLocal
            ? Settings.OperatingSystem
            : (string.IsNullOrWhiteSpace(node.OperatingSystem) ? "Not advertised" : node.OperatingSystem);

        var routeSummary = isLocal ? "Localhost (0 hops)" : "No active route";
        if (!isLocal)
        {
            var route = net.GetBestPath(node.NodeID);
            if (route != null)
            {
                var hopNames = route.NodeIds.Select(h => net.Nodes.TryGetValue(h, out var hopNode) ? hopNode.NickName : ShortenId(h));
                routeSummary = $"{route.HopCount} hop{(route.HopCount == 1 ? "" : "s")} ({route.TotalCost:0} ms): {string.Join(" → ", hopNames)}";
            }
        }

        var dests = node.Destinations;
        var destinationsText = dests != null && dests.Length > 0
            ? string.Join(", ", dests.Select(d => d.ToString()))
            : "Serverless WebRTC / Relay";

        var info = new UserInfoViewModel(
            node,
            net,
            GetAvatarBitmap(node.NodeID),
            node.NickName ?? ShortenId(node.NodeID),
            string.IsNullOrWhiteSpace(node.RealName) ? "-" : node.RealName,
            string.IsNullOrWhiteSpace(node.Email) ? "-" : node.Email,
            net.NetworkName,
            node.NodeID,
            status,
            verification,
            clientText,
            osText,
            $"{node.Files:N0} files ({TransferItemViewModel.FormatBytes(node.Bytes)})",
            routeSummary,
            destinationsText,
            isLocal,
            !isLocal && !node.IsConnectedLocally);

        if (dests != null)
        {
            foreach (var d in dests)
            {
                info.AddressRows.Add(new AddressRowViewModel(
                    d.FriendlyTypeName ?? d.GetType().Name,
                    d.ToString() ?? string.Empty,
                    "Yes",
                    d.IsExternal ? "Yes" : "No",
                    d.CanConnect ? "Yes" : "No"));
            }
        }
        return info;
    }

    // ------------------------------------------------------------------
    // File Properties Dialog
    // ------------------------------------------------------------------

    [RelayCommand]
    private void OpenSelectedBrowseFileProperties()
    {
        var item = SelectedBrowseItem;
        if (item == null)
        {
            StatusBanner = "Select a file or folder first.";
            return;
        }

        CloseAllDialogs();
        if (item.FileRef != null)
        {
            InspectedFile = BuildFileProperties(item.FileRef, item.FileRef is RemoteFile rf ? $"{rf.Node.NickName} ({rf.Network.NetworkName})" : "Local Shared Files");
        }
        else
        {
            InspectedFile = new FilePropertiesViewModel
            {
                Name = item.Name,
                FullPath = item.FullPath,
                SizeText = item.SizeText,
                ExactBytesText = "-",
                FileTypeText = "Folder",
                InfoHash = "-",
                Sha1 = "-",
                PieceInfoText = "-",
                SourceText = "Meshwork Virtual Filesystem"
            };
        }
        IsFilePropertiesDialogOpen = true;
    }

    [RelayCommand]
    private void OpenSelectedSearchResultProperties()
    {
        var item = SelectedSearchResult;
        if (item == null)
        {
            StatusBanner = "Select a search result first.";
            return;
        }

        CloseAllDialogs();
        var r = item.ResultRef;
        var listing = r.FileListing;
        var vm = new FilePropertiesViewModel
        {
            Name = r.Name,
            FullPath = r.FullPath ?? "-",
            SizeText = item.SizeText,
            ExactBytesText = r.Size >= 0 ? $"{r.Size:N0} bytes" : "-",
            FileTypeText = listing != null ? SharedFileListing.ClassifyFileType(r.Name).ToString() : r.Type.ToString(),
            InfoHash = string.IsNullOrWhiteSpace(r.InfoHash) ? "-" : r.InfoHash,
            Sha1 = string.IsNullOrWhiteSpace(listing?.SHA1) ? "-" : listing.SHA1,
            PieceInfoText = listing != null && listing.PieceLength > 0
                ? $"{listing.Pieces?.Length ?? 0} piece(s) × {TransferItemViewModel.FormatBytes(listing.PieceLength)}"
                : "-",
            SourceText = $"{item.PeerNick} ({item.NetworkName})"
        };

        if (listing?.Metadata != null)
        {
            foreach (var kvp in listing.Metadata)
            {
                vm.MetadataEntries.Add(new FilePropertyEntry(kvp.Key, kvp.Value));
            }
        }

        InspectedFile = vm;
        IsFilePropertiesDialogOpen = true;
    }

    private static FilePropertiesViewModel BuildFileProperties(IFile file, string source)
    {
        var vm = new FilePropertiesViewModel
        {
            Name = file.Name ?? "-",
            FullPath = file is RemoteFile rf ? (rf.RemoteFullPath ?? rf.FullPath ?? "-") : (file.FullPath ?? "-"),
            SizeText = TransferItemViewModel.FormatBytes(file.Size),
            ExactBytesText = $"{file.Size:N0} bytes",
            FileTypeText = SharedFileListing.ClassifyFileType(file.Name).ToString(),
            InfoHash = string.IsNullOrWhiteSpace(file.InfoHash) ? "-" : file.InfoHash,
            Sha1 = string.IsNullOrWhiteSpace(file.SHA1) ? "-" : file.SHA1,
            PieceInfoText = file.PieceLength > 0
                ? $"{file.Pieces?.Length ?? 0} piece(s) × {TransferItemViewModel.FormatBytes(file.PieceLength)}"
                : "Not hashed yet",
            SourceText = file is RemoteFile rfile ? $"{rfile.Node.NickName} ({rfile.Node.NodeID})" : source,
            FileRef = file,
            CanFetchPieces = file is RemoteFile && (file.Pieces == null || file.Pieces.Length == 0)
        };

        if (file.Pieces != null && file.Pieces.Length > 0)
        {
            foreach (var p in file.Pieces)
            {
                vm.PieceHashes.Add(p);
            }
        }
        else if (file is LocalFile)
        {
            vm.PieceHashes.Add("Hashing, please wait...");
        }

        if (file.Metadata != null)
        {
            foreach (var kvp in file.Metadata)
            {
                vm.MetadataEntries.Add(new FilePropertyEntry(kvp.Key, kvp.Value));
            }
        }

        return vm;
    }

    // ------------------------------------------------------------------
    // Advanced Search Filters & Saved Searches
    // ------------------------------------------------------------------

    private void RefreshFilteredSearchResults()
    {
        if (activeSearch == null)
        {
            return;
        }

        SearchResults.Clear();
        foreach (var r in activeSearch.Results)
        {
            if (MatchesSearchFilters(r))
            {
                SearchResults.Add(CreateSearchResultViewModel(r));
            }
        }
    }

    private bool MatchesSearchFilters(SearchResult result)
    {
        if (!string.Equals(SelectedSearchFileType, "All Types", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(SelectedSearchFileType, "Folders", StringComparison.OrdinalIgnoreCase))
            {
                if (result.Type != SearchResultType.Directory)
                {
                    return false;
                }
            }
            else
            {
                if (result.Type == SearchResultType.Directory)
                {
                    return false;
                }

                var classified = result.FileListing != null && result.FileListing.Type != FileType.Other
                    ? result.FileListing.Type
                    : SharedFileListing.ClassifyFileType(result.Name);

                var expected = SelectedSearchFileType switch
                {
                    "Audio" => FileType.Audio,
                    "Video" => FileType.Video,
                    "Images" => FileType.Image,
                    "Documents" => FileType.Document,
                    _ => FileType.Other
                };
                if (classified != expected)
                {
                    return false;
                }
            }
        }

        if (TryParseMegabytes(SearchMinSizeMb, out var minBytes))
        {
            if (result.Type == SearchResultType.Directory || result.Size < minBytes)
            {
                return false;
            }
        }

        if (TryParseMegabytes(SearchMaxSizeMb, out var maxBytes))
        {
            if (result.Type == SearchResultType.Directory || result.Size > maxBytes)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseMegabytes(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) && mb >= 0)
        {
            bytes = (long)(mb * 1024 * 1024);
            return true;
        }
        return false;
    }

    private SearchResultItemViewModel CreateSearchResultViewModel(SearchResult r)
    {
        var isFolder = r.Type == SearchResultType.Directory;
        var sourceCount = !isFolder && !string.IsNullOrWhiteSpace(r.InfoHash) && activeSearch != null
            ? activeSearch.Results.Count(other => string.Equals(other.InfoHash, r.InfoHash, StringComparison.OrdinalIgnoreCase))
            : 1;
        var sourcesText = isFolder ? string.Empty : (sourceCount == 1 ? "1 source" : $"{sourceCount} sources");
        return new SearchResultItemViewModel(
            r.Name,
            r.Node?.NickName ?? ShortenId(r.Node?.NodeID),
            r.Node?.Network?.NetworkName ?? SelectedNetwork?.NetworkName ?? string.Empty,
            r.Size >= 0 ? TransferItemViewModel.FormatBytes(r.Size) : "-",
            r.Size,
            isFolder ? "Folder" : SharedFileListing.ClassifyFileType(r.Name).ToString(),
            r.FullPath ?? string.Empty,
            r.InfoHash ?? string.Empty,
            r,
            sourcesText,
            isFolder);
    }

    private void RebuildSavedSearches()
    {
        SavedSearches.Clear();
        if (Settings.SavedSearches?.Searches == null)
        {
            return;
        }
        foreach (var saved in Settings.SavedSearches.Searches)
        {
            if (saved == null || string.IsNullOrWhiteSpace(saved.Query))
            {
                continue;
            }
            var label = string.IsNullOrWhiteSpace(saved.Name) ? saved.Query : saved.Name;
            var scope = saved.NetworkIds.Count == 0 ? "All Networks" : "Scoped";
            SavedSearches.Add(new SavedSearchSidebarItem(label, saved.Query, $"{saved.Query} • {scope}", saved));
        }
    }

    [RelayCommand]
    private void SaveCurrentSearch()
    {
        var query = SearchQuery?.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            StatusBanner = "Enter a search query first before saving.";
            return;
        }

        var name = string.IsNullOrWhiteSpace(SaveSearchNameInput) ? query : SaveSearchNameInput.Trim();
        var saved = new FileSearch(MeshCore)
        {
            Name = name,
            Query = query,
            FiltersEnabled = true
        };

        if (string.Equals(SelectedSearchScope, "Selected Network", StringComparison.OrdinalIgnoreCase) && SelectedNetwork != null)
        {
            saved.NetworkIds.Add(SelectedNetwork.NetworkID);
        }

        if (TryParseMegabytes(SearchMinSizeMb, out var minBytes))
        {
            saved.Filters.Add(new FileSearchFilter
            {
                Field = FileSearchFilterField.Size,
                Comparison = FileSearchFilterComparison.GreaterOrEqualTo,
                Text = $"{minBytes} B"
            });
        }
        if (TryParseMegabytes(SearchMaxSizeMb, out var maxBytes))
        {
            saved.Filters.Add(new FileSearchFilter
            {
                Field = FileSearchFilterField.Size,
                Comparison = FileSearchFilterComparison.LessThanOrEqualTo,
                Text = $"{maxBytes} B"
            });
        }

        Settings.SavedSearches.Searches.RemoveAll(s =>
            string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        Settings.SavedSearches.Searches.Add(saved);
        Settings.SaveSettings();
        SaveSearchNameInput = string.Empty;
        RebuildSavedSearches();
        StatusBanner = $"Saved search '{name}'.";
    }

    [RelayCommand]
    private void OpenSavedSearch(SavedSearchSidebarItem? item)
    {
        if (item == null)
        {
            return;
        }

        SearchQuery = item.Query;
        SelectedSearchScope = item.SearchRef.NetworkIds.Count == 0 ? "All Networks" : "Selected Network";
        SelectedSectionIndex = 4;
        ShowSearchResultsView = true;
        RunSearch();
    }

    [RelayCommand]
    private void RemoveSavedSearch(SavedSearchSidebarItem? item)
    {
        if (item == null)
        {
            return;
        }
        Settings.SavedSearches.Searches.Remove(item.SearchRef);
        Settings.SaveSettings();
        RebuildSavedSearches();
        StatusBanner = $"Removed saved search '{item.Name}'.";
    }

    // ------------------------------------------------------------------
    // Transfers Details & Open File / Folder
    // ------------------------------------------------------------------

    [RelayCommand]
    private void OpenTransferDetailsDialog()
    {
        if (SelectedTransfer == null)
        {
            StatusBanner = "Select a transfer first to inspect details.";
            return;
        }

        SelectedTransfer.RefreshFromModel();
        CloseAllDialogs();
        IsTransferDetailsDialogOpen = true;
    }

    [RelayCommand]
    private void OpenCompletedTransferFile()
    {
        if (OperatingSystem.IsBrowser())
        {
            return;
        }

        var path = SelectedTransfer?.CompletedFilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            StatusBanner = "Completed file is not available on disk yet.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusBanner = $"Could not open file: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenCompletedTransferFolder()
    {
        if (OperatingSystem.IsBrowser())
        {
            return;
        }

        var path = SelectedTransfer?.CompletedFilePath;
        var dir = !string.IsNullOrWhiteSpace(path) ? Path.GetDirectoryName(path) : Settings.CompletedDownloadDir;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            StatusBanner = "Download folder does not exist yet.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusBanner = $"Could not open folder: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------
    // Indexing / Hashing Status & Startup Problems
    // ------------------------------------------------------------------

    private void OnShareIndexingChanged(object? sender, EventArgs e) => RunOnUi(RefreshIndexingStatus);

    private void OnShareIndexingFile(ShareBuilder builder, string filePath) => RunOnUi(() =>
    {
        IndexingCurrentFile = filePath ?? string.Empty;
        RefreshIndexingStatus();
    });

    private void OnShareHashingChanged(object? sender, EventArgs e) => RunOnUi(RefreshIndexingStatus);

    private void OnShareHasherTaskChanged(ShareHasherTask task) => RunOnUi(() =>
    {
        IndexingCurrentFile = task?.File?.LocalPath ?? string.Empty;
        RefreshIndexingStatus();
    });

    private void RefreshIndexingStatus()
    {
        var indexing = MeshCore.ShareBuilder.Going;
        var hashing = MeshCore.ShareHasher.Going;
        var remaining = MeshCore.ShareHasher.FilesRemaining;
        HashingFilesRemaining = remaining;
        IsIndexingOrHashing = indexing || hashing;

        if (indexing && hashing)
        {
            IndexingStatusText = $"Indexing shares & hashing ({remaining} queued)";
        }
        else if (indexing)
        {
            IndexingStatusText = "Indexing shared folders…";
        }
        else if (hashing)
        {
            IndexingStatusText = $"Hashing files ({remaining} remaining)…";
        }
        else
        {
            IndexingStatusText = "Shares up to date";
            IndexingCurrentFile = string.Empty;
        }
    }

    [RelayCommand]
    private void OpenIndexingStatusDialog()
    {
        CloseAllDialogs();
        RefreshIndexingStatus();
        IsIndexingStatusDialogOpen = true;
    }

    [RelayCommand]
    private void OpenStartupProblemsDialog()
    {
        CloseAllDialogs();
        IsStartupProblemsDialogOpen = true;
    }

    // ------------------------------------------------------------------
    // Identity Key Management (Import / Regenerate)
    // ------------------------------------------------------------------

    [RelayCommand]
    private void ImportPrivateKey()
    {
        var raw = ImportPrivateKeyInput?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            StatusBanner = "Paste a Base64-encoded Ed25519 private key backup to import.";
            return;
        }

        try
        {
            var identity = CryptoIdentity.FromPrivateKeyBase64(raw);
            Settings.PrivateKey = identity.ExportPrivateKeyBase64();
            Settings.SaveSettings();
            ImportPrivateKeyInput = string.Empty;
            OnPropertyChanged(nameof(CurrentPrivateKeyBase64));
            StatusBanner = $"Imported identity key ({ShortenId(identity.NodeId)}). Restart Meshwork to activate.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Invalid Ed25519 private key: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RegenerateIdentityKey()
    {
        if (!ConfirmRegenerateKey)
        {
            StatusBanner = "Check the confirmation box before regenerating your Ed25519 identity key.";
            return;
        }

        try
        {
            var next = CryptoIdentity.Generate();
            Settings.PrivateKey = next.ExportPrivateKeyBase64();
            Settings.SaveSettings();
            ConfirmRegenerateKey = false;
            OnPropertyChanged(nameof(CurrentPrivateKeyBase64));
            StatusBanner = $"Generated new identity key ({ShortenId(next.NodeId)}). Restart Meshwork to activate.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Key regeneration failed: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------
    // Unread Counter Helpers
    // ------------------------------------------------------------------

    private void RecalculateUnreadMessages()
    {
        TotalUnreadMessages = ChatConversations.Sum(c => c.UnreadCount);
    }

    private void MarkConversationReadIfVisible(ChatConversationItem? convo)
    {
        if (convo != null && IsChatsSelected && !IsShowingChatroomList && ReferenceEquals(SelectedConversation, convo))
        {
            if (convo.UnreadCount > 0)
            {
                convo.UnreadCount = 0;
                RecalculateUnreadMessages();
            }
        }
    }
}
