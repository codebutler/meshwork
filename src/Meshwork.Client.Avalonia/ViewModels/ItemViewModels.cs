using System;
using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Transport.WebRtc;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;

namespace Meshwork.Client.Avalonia.ViewModels;

public sealed record NavigationSectionItem(int Index, string Title, string Subtitle);

public sealed record BreadcrumbSegment(
    string Label,
    string FullPath,
    string IconKind = "Folder",
    bool IsLast = false)
{
    public bool IsHome => IconKind == "Home";
    public bool IsNetwork => IconKind == "Network";
    public bool IsNode => IconKind == "Node";
    public bool IsFolder => IconKind == "Folder";
}

public sealed record ActiveSearchSidebarItem(
    string Query,
    string DisplayLabel,
    FileSearch SearchRef,
    int ResultCount = 0,
    bool IsSelected = false)
{
    public string ResultCountText => ResultCount > 0 ? ResultCount.ToString("N0") : string.Empty;
}

public sealed record SavedSearchSidebarItem(
    string Name,
    string Query,
    string SummaryText,
    FileSearch SearchRef,
    bool IsSelected = false);

public sealed record NetworkListItemViewModel(
    string NetworkId,
    string NetworkName,
    int OnlineUsers,
    int TrustedCount,
    Network NetworkRef)
{
    public string SummaryText => $"{OnlineUsers} online • {TrustedCount} trusted";
    public string ClassicLabel => $"{NetworkName} ({TrustedCount} {(TrustedCount == 1 ? "friend" : "friends")})";
}

public sealed class NetworkUserGroupViewModel
{
    public NetworkUserGroupViewModel(Network network)
    {
        NetworkRef = network;
        NetworkId = network.NetworkID;
        NetworkName = network.NetworkName;
    }

    public Network NetworkRef { get; }
    public string NetworkId { get; }
    public string NetworkName { get; }
    public ObservableCollection<PeerSummaryItem> Users { get; } = new();
    public string HeaderText => $"{NetworkName} ({Users.Count})";
}

public sealed record ChatRoomListEntry(
    string RoomId,
    string Name,
    string NetworkName,
    int UserCount,
    bool HasPassword,
    bool InRoom,
    ChatRoom RoomRef,
    Network NetworkRef)
{
    public string ProtectedText => HasPassword ? "Yes" : "No";
    public string UsersLabel => UserCount == 1 ? "1 user" : $"{UserCount} users";
    public string ContextActionLabel => InRoom ? $"Show {Name}" : $"Join {Name}";
}

public sealed record PeerSummaryItem(
    string NodeId,
    string NickName,
    string StatusText,
    string EndpointsText,
    string StatsText,
    bool IsVerified,
    bool IsConnectedLocally,
    Node NodeRef,
    Network NetworkRef,
    Bitmap? AvatarBitmap = null,
    bool IsSelected = false)
{
    public bool HasCustomAvatar => AvatarBitmap != null;
    public string ClassicDisplayName => NodeRef?.NickName ?? NickName;
}

public sealed partial class ChatConversationItem : ObservableObject
{
    public string Key { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Kind { get; init; } = "Room"; // "Room" or "DM"
    public ChatRoom? RoomRef { get; init; }
    public Node? DirectNodeRef { get; init; }
    public Network? NetworkRef { get; init; }
    public bool IsRoom => RoomRef != null;

    [ObservableProperty]
    private string subtitle = string.Empty;

    [ObservableProperty]
    private bool isActive;

    [ObservableProperty]
    private int unreadCount;

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(TabLabel));
    }

    public bool HasUnread => UnreadCount > 0;
    public string TabLabel => UnreadCount > 0 ? $"{Title} ({UnreadCount})" : Title;

    public ObservableCollection<ChatMessageEntry> Messages { get; } = new();
    public ObservableCollection<string> RoomMembers { get; } = new();
    public ObservableCollection<PeerSummaryItem> RoomMemberItems { get; } = new();
}

public sealed record ChatMessageEntry(
    string TimestampText,
    string SenderNick,
    string SenderNodeId,
    string Text,
    bool IsLocal,
    bool IsSystem = false,
    bool IsAction = false)
{
    public string SenderColor => IsSystem
        ? "#333333"
        : (IsLocal ? "#00008B" : "#8B0000");

    public string ClassicTimePrefix => $"({TimestampText}) ";
    public string ClassicSenderPrefix => IsSystem
        ? "*** "
        : (IsAction ? $"* {SenderNick} " : $"{SenderNick}: ");
}

public sealed record MemoItemViewModel(
    string Id,
    string Subject,
    string AuthorNick,
    string AuthorNodeId,
    string CreatedText,
    string Text,
    string SignatureBadge,
    bool SignatureValid,
    bool IsMine,
    string NetworkName,
    Memo MemoRef,
    bool IsUnread = false,
    bool HasAttachments = false,
    bool IsTrustedAuthor = true)
{
    public bool ShowSignatureBanner => !IsMine;
    public string SignatureBannerTitle => SignatureValid && IsTrustedAuthor
        ? "This memo has a valid digital signature."
        : "Unable to verify digital signature (Node not trusted)";
    public string SignedByLabel => $"{AuthorNick} ({AuthorNodeId})";
}

public sealed record FileBrowserItemViewModel(
    string Name,
    string FullPath,
    string SizeText,
    string ItemType,
    bool IsDirectory,
    string InfoHash,
    IDirectory? DirectoryRef,
    IFile? FileRef,
    string IconKind = "File",
    Bitmap? AvatarBitmap = null)
{
    public bool IsNetworkIcon => IconKind == "Network";
    public bool IsNodeIcon => IconKind == "Node";
    public bool IsFolderIcon => IconKind == "Folder";
    public bool IsFileIcon => IconKind == "File";
    public bool HasCustomAvatar => AvatarBitmap != null;
}

public sealed record SearchResultItemViewModel(
    string Name,
    string PeerNick,
    string NetworkName,
    string SizeText,
    long RawSizeBytes,
    string ItemType,
    string FullPath,
    string InfoHash,
    SearchResult ResultRef,
    string SourcesText = "1 source",
    bool IsFolder = false);

public sealed record SearchCategoryItemViewModel(
    string Key,
    string Label,
    string IconUri,
    int Count,
    bool IsSelected = false)
{
    public string CountText => Count > 0 ? Count.ToString("N0") : string.Empty;
    public bool IsAll => Key == "All";
}

public sealed record TransferPeerItemViewModel(
    string PeerNick,
    string NetworkName,
    string StatusText,
    string ProgressText,
    string DownSpeedText,
    string UpSpeedText,
    string StatusDetail,
    double ProgressValue = 0)
{
    public string FullStatusText => string.IsNullOrWhiteSpace(StatusDetail) ? StatusText : $"{StatusText} {StatusDetail}";
}

public sealed partial class TransferItemViewModel : ObservableObject
{
    private readonly DateTime startedUtc = DateTime.UtcNow;

    public TransferItemViewModel(IFileTransfer transfer)
    {
        TransferRef = transfer;
        Id = transfer.Id;
        FileName = transfer.File?.Name ?? transfer.Id;
        InfoHash = transfer.File?.InfoHash ?? string.Empty;
    }

    public IFileTransfer TransferRef { get; }
    public string Id { get; }
    public string FileName { get; }
    public string InfoHash { get; }

    public ObservableCollection<TransferPeerItemViewModel> PeerRows { get; } = new();

    [ObservableProperty]
    private string direction = string.Empty;

    [ObservableProperty]
    private bool isDownload = true;

    [ObservableProperty]
    private string status = string.Empty;

    [ObservableProperty]
    private string statusDetail = string.Empty;

    [ObservableProperty]
    private double progressPercent;

    [ObservableProperty]
    private string downSpeedText = "0 B/s";

    [ObservableProperty]
    private string upSpeedText = "0 B/s";

    [ObservableProperty]
    private string speedSummary = string.Empty;

    [ObservableProperty]
    private string peerSummary = string.Empty;

    [ObservableProperty]
    private string completedFilePath = string.Empty;

    [ObservableProperty]
    private bool canOpenLocalFile;

    [ObservableProperty]
    private string statusColor = "#1E1E1E";

    [ObservableProperty]
    private string elapsedText = "00:00:00";

    [ObservableProperty]
    private string remainingText = "Unknown";

    [ObservableProperty]
    private string downloadedText = "0 B";

    [ObservableProperty]
    private string uploadedText = "0 B";

    [ObservableProperty]
    private string fileSizeText = "0 B";

    [ObservableProperty]
    private string progressLabel = "0%";

    [ObservableProperty]
    private string windowTitle = string.Empty;

    [ObservableProperty]
    private bool isPaused;

    [ObservableProperty]
    private bool canControl = true;

    public string StatusFullText => string.IsNullOrWhiteSpace(StatusDetail) ? Status : $"{Status} - {StatusDetail}";

    public void RefreshFromModel()
    {
        Direction = TransferRef.Direction.ToString();
        IsDownload = TransferRef.Direction == FileTransferDirection.Download;
        Status = TransferRef.Status.ToString();
        StatusDetail = TransferRef.StatusDetail ?? string.Empty;
        ProgressPercent = Math.Clamp(TransferRef.Progress, 0, 100);
        IsPaused = TransferRef.Status == FileTransferStatus.Paused;
        CanControl = TransferRef.Status != FileTransferStatus.Completed &&
                     TransferRef.Status != FileTransferStatus.Canceled;

        var isActive = TransferRef.Status == FileTransferStatus.Transfering;
        DownSpeedText = isActive || TransferRef.TotalDownloadSpeed > 0 ? $"{FormatBytes((long)TransferRef.TotalDownloadSpeed)}/s" : string.Empty;
        UpSpeedText = isActive || TransferRef.TotalUploadSpeed > 0 ? $"{FormatBytes((long)TransferRef.TotalUploadSpeed)}/s" : string.Empty;
        SpeedSummary = $"DL {FormatBytes((long)TransferRef.TotalDownloadSpeed)}/s | UL {FormatBytes((long)TransferRef.TotalUploadSpeed)}/s";

        var totalBytes = TransferRef.File?.Size ?? 0;
        var dlBytes = (long)TransferRef.BytesDownloaded;
        var ulBytes = (long)TransferRef.BytesUploaded;
        FileSizeText = FormatBytes(totalBytes);
        DownloadedText = FormatBytes(dlBytes);
        UploadedText = FormatBytes(ulBytes);

        var elapsed = DateTime.UtcNow - startedUtc;
        ElapsedText = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

        if (isActive && IsDownload && TransferRef.TotalDownloadSpeed > 1 && totalBytes > dlBytes)
        {
            var secs = (double)(totalBytes - dlBytes) / (double)TransferRef.TotalDownloadSpeed;
            var rem = TimeSpan.FromSeconds(Math.Min(secs, 86400 * 99));
            RemainingText = $"{(int)rem.TotalHours:00}:{rem.Minutes:00}:{rem.Seconds:00}";
        }
        else if (TransferRef.Status == FileTransferStatus.Completed)
        {
            RemainingText = "00:00:00";
        }
        else
        {
            RemainingText = "Unknown";
        }

        var intPct = (int)Math.Round(ProgressPercent);
        ProgressLabel = TransferRef.Progress < 0
            ? $"({Status}...)"
            : (isActive ? $"{intPct}%" : $"{Status} - {intPct}%");
        WindowTitle = $"{(IsDownload ? "Downloading" : "Uploading")} {FileName} - {intPct}%";

        StatusColor = TransferRef.Status switch
        {
            FileTransferStatus.Canceled or FileTransferStatus.Error => "#A40000",
            FileTransferStatus.Completed => "#006400",
            FileTransferStatus.Transfering => "#1E1E1E",
            _ => "#9A6700"
        };

        var transferredBytes = IsDownload ? dlBytes : ulBytes;
        var peers = TransferRef.Peers ?? Array.Empty<IFileTransferPeer>();
        PeerSummary = $"{peers.Length} peer(s) • {FormatBytes(transferredBytes)} / {FormatBytes(totalBytes)}";

        var resolvedPath = TransferRef.CompletedFilePath;
        if (string.IsNullOrEmpty(resolvedPath) && TransferRef.File is LocalFile localFile)
        {
            resolvedPath = localFile.LocalPath;
        }
        CompletedFilePath = resolvedPath ?? string.Empty;
        CanOpenLocalFile = !OperatingSystem.IsBrowser() &&
                           !string.IsNullOrWhiteSpace(CompletedFilePath) &&
                           File.Exists(CompletedFilePath);

        PeerRows.Clear();
        foreach (var peer in peers)
        {
            var pVal = Math.Clamp(peer.Progress, 0, 100);
            PeerRows.Add(new TransferPeerItemViewModel(
                peer.Node?.NickName ?? peer.Node?.NodeID ?? "Unknown",
                peer.Network?.NetworkName ?? string.Empty,
                peer.Status.ToString(),
                peer.Progress < 0 ? "Unknown" : $"{(int)Math.Round(pVal)}%",
                $"{FormatBytes((long)peer.DownloadSpeed)}/s",
                $"{FormatBytes((long)peer.UploadSpeed)}/s",
                peer.StatusDetail ?? string.Empty,
                pVal));
        }

        OnPropertyChanged(nameof(StatusFullText));
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "-";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }
}

public sealed record ConnectionItemViewModel(
    string RemoteNick,
    string RemoteNodeId,
    string Address,
    string TransportType,
    string Direction,
    bool IsIncoming,
    string StateText,
    string LatencyText,
    string InformationText,
    LocalNodeConnection? ConnectionRef,
    bool IsDisconnected = false,
    string NetworkName = "")
{
    public string StatusColor => IsDisconnected
        ? "#A40000"
        : (StateText is "Ready" or "Connected" ? "#006400" : "#9A6700");
}

public sealed record TrustedPeerItemViewModel(
    string Identifier,
    string NodeId,
    string FlagsSummary,
    TrustedNodeInfo TrustedRef);

public sealed record LanPeerItemViewModel(
    string NickName,
    string NodeId,
    string EndpointText,
    string LastSeenText,
    NearbyNode NearbyRef);

public sealed record SignalingRelayItemViewModel(
    string Name,
    string Kind,
    bool IsConnected,
    ISignalingRelay RelayRef)
{
    public string StatusText => IsConnected ? "Connected" : "Disconnected";
}

public sealed record PacketLogEntry(
    string TimestampText,
    string Direction,
    string MessageType,
    string FromShort,
    string ToShort,
    byte Ttl,
    string PayloadSummary,
    string SecurityBadge,
    string SignatureHex);

public sealed record AppLogEntry(
    string TimestampText,
    string Level,
    string Message)
{
    public string LevelColor => Level switch
    {
        "Error" or "Fatal" => "#8B0000",
        "Warn" or "Warning" => "#B85C00",
        "Info" => "#006400",
        "Debug" => "#00008B",
        _ => "#333333"
    };

    public string FormattedLine => $"{Level} [{TimestampText}]: {Message}";
}

public sealed record PendingChatInviteViewModel(
    Network NetworkRef,
    Node InviterNode,
    ChatRoom RoomRef,
    string RoomName,
    string InviterNick,
    string NetworkName,
    string Message,
    string SuggestedPassword,
    bool HasPassword)
{
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public bool HasSuggestedPassword => !string.IsNullOrWhiteSpace(SuggestedPassword);
}

public sealed record PendingIncomingKeyViewModel(
    Network NetworkRef,
    string NickName,
    string NodeId,
    string KeyText,
    string NetworkName,
    Node? SourceNode,
    string ConnectionText = "")
{
    public bool HasConnection => !string.IsNullOrWhiteSpace(ConnectionText);
    public string FormattedFingerprint => FormatFingerprint(NodeId, 8);

    public static string FormatFingerprint(string id, int groupsPerLine)
    {
        if (string.IsNullOrWhiteSpace(id)) return string.Empty;
        var clean = id.Replace(" ", string.Empty).Replace("-", string.Empty).ToUpperInvariant();
        var sb = new System.Text.StringBuilder();
        int groupCount = 0;
        for (int i = 0; i < clean.Length; i += 4)
        {
            if (groupCount > 0)
            {
                sb.Append(groupCount % groupsPerLine == 0 ? '\n' : ' ');
            }
            sb.Append(clean.Substring(i, Math.Min(4, clean.Length - i)));
            groupCount++;
        }
        return sb.ToString();
    }
}

public sealed record AddressRowViewModel(
    string Protocol,
    string AddressDetails,
    string Supported,
    string OpenExternally,
    string Connectable);

public sealed partial class AutoConnectFriendItemViewModel : ObservableObject
{
    public AutoConnectFriendItemViewModel(Network network, TrustedNodeInfo trusted, string destinationText)
    {
        NetworkRef = network;
        TrustedRef = trusted;
        NetworkName = network.NetworkName;
        Identifier = trusted.Identifier;
        NodeId = trusted.NodeId;
        DestinationText = string.IsNullOrWhiteSpace(destinationText) ? "<unknown>" : destinationText;
        isAutoConnect = trusted.AllowAutoConnect;
    }

    public Network NetworkRef { get; }
    public TrustedNodeInfo TrustedRef { get; }
    public string NetworkName { get; }
    public string Identifier { get; }
    public string NodeId { get; }
    public string DestinationText { get; }
    public string DisplayLine => $"{Identifier} ({NodeId[..Math.Min(12, NodeId.Length)]}) — {NetworkName}";

    [ObservableProperty]
    private bool isAutoConnect;

    partial void OnIsAutoConnectChanged(bool value)
    {
        TrustedRef.AllowAutoConnect = value;
    }
}

public sealed record UserInfoViewModel(
    Node NodeRef,
    Network NetworkRef,
    Bitmap? AvatarBitmap,
    string NickName,
    string RealName,
    string Email,
    string NetworkName,
    string NodeId,
    string StatusText,
    string VerificationText,
    string ClientText,
    string OperatingSystemText,
    string SharedSummary,
    string RouteSummary,
    string DestinationsText,
    bool IsLocal,
    bool CanConnect)
{
    public bool HasCustomAvatar => AvatarBitmap != null;
    public string FormattedFingerprint => PendingIncomingKeyViewModel.FormatFingerprint(NodeId, 4);
    public string ClientName => string.IsNullOrWhiteSpace(NodeRef.ClientName) ? "Meshwork" : NodeRef.ClientName;
    public string ClientVersion => string.IsNullOrWhiteSpace(NodeRef.ClientVersion) ? "3.0" : NodeRef.ClientVersion;
    public ObservableCollection<AddressRowViewModel> AddressRows { get; } = new();
}

public sealed record FilePropertyEntry(string Key, string Value);

public sealed class FilePropertiesViewModel
{
    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string ExactBytesText { get; init; } = string.Empty;
    public string FileTypeText { get; init; } = string.Empty;
    public string InfoHash { get; init; } = string.Empty;
    public string Sha1 { get; init; } = string.Empty;
    public string PieceInfoText { get; init; } = string.Empty;
    public string SourceText { get; init; } = string.Empty;
    public IFile? FileRef { get; init; }
    public bool CanFetchPieces { get; set; }
    public ObservableCollection<FilePropertyEntry> MetadataEntries { get; } = new();
    public ObservableCollection<string> OtherSources { get; } = new();
    public ObservableCollection<string> PieceHashes { get; } = new();
    public bool HasMetadata => MetadataEntries.Count > 0;
}

public sealed record StartupProblemItemViewModel(
    string Component,
    string ErrorMessage);
