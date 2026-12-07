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

public sealed record BreadcrumbSegment(string Label, string FullPath);

public sealed record ActiveSearchSidebarItem(string Query, string DisplayLabel, FileSearch SearchRef);

public sealed record SavedSearchSidebarItem(
    string Name,
    string Query,
    string SummaryText,
    FileSearch SearchRef);

public sealed record NetworkListItemViewModel(
    string NetworkId,
    string NetworkName,
    int OnlineUsers,
    int TrustedCount,
    Network NetworkRef)
{
    public string SummaryText => $"{OnlineUsers} online • {TrustedCount} trusted";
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
    Bitmap? AvatarBitmap = null)
{
    public bool HasCustomAvatar => AvatarBitmap != null;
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
}

public sealed record ChatMessageEntry(
    string TimestampText,
    string SenderNick,
    string SenderNodeId,
    string Text,
    bool IsLocal);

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
    Memo MemoRef);

public sealed record FileBrowserItemViewModel(
    string Name,
    string FullPath,
    string SizeText,
    string ItemType,
    bool IsDirectory,
    string InfoHash,
    IDirectory? DirectoryRef,
    IFile? FileRef);

public sealed record SearchResultItemViewModel(
    string Name,
    string PeerNick,
    string NetworkName,
    string SizeText,
    long RawSizeBytes,
    string ItemType,
    string FullPath,
    string InfoHash,
    SearchResult ResultRef);

public sealed record TransferPeerItemViewModel(
    string PeerNick,
    string NetworkName,
    string StatusText,
    string ProgressText,
    string DownSpeedText,
    string UpSpeedText,
    string StatusDetail);

public sealed partial class TransferItemViewModel : ObservableObject
{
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

    public void RefreshFromModel()
    {
        Direction = TransferRef.Direction.ToString();
        IsDownload = TransferRef.Direction == FileTransferDirection.Download;
        Status = TransferRef.Status.ToString();
        StatusDetail = TransferRef.StatusDetail ?? string.Empty;
        ProgressPercent = Math.Clamp(TransferRef.Progress, 0, 100);
        DownSpeedText = $"{FormatBytes((long)TransferRef.TotalDownloadSpeed)}/s";
        UpSpeedText = $"{FormatBytes((long)TransferRef.TotalUploadSpeed)}/s";
        SpeedSummary = $"DL {DownSpeedText} | UL {UpSpeedText}";
        var transferredBytes = IsDownload ? (long)TransferRef.BytesDownloaded : (long)TransferRef.BytesUploaded;
        var peers = TransferRef.Peers ?? Array.Empty<IFileTransferPeer>();
        PeerSummary = $"{peers.Length} peer(s) • {FormatBytes(transferredBytes)} / {FormatBytes(TransferRef.File?.Size ?? 0)}";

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
            PeerRows.Add(new TransferPeerItemViewModel(
                peer.Node?.NickName ?? peer.Node?.NodeID ?? "Unknown",
                peer.Network?.NetworkName ?? string.Empty,
                peer.Status.ToString(),
                $"{Math.Clamp(peer.Progress, 0, 100):0.0}%",
                $"{FormatBytes((long)peer.DownloadSpeed)}/s",
                $"{FormatBytes((long)peer.UploadSpeed)}/s",
                peer.StatusDetail ?? string.Empty));
        }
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
    LocalNodeConnection ConnectionRef);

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
        "Debug" => "#1B4F9C",
        _ => "#333333"
    };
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
    bool HasPassword);

public sealed record PendingIncomingKeyViewModel(
    Network NetworkRef,
    string NickName,
    string NodeId,
    string KeyText,
    string NetworkName,
    Node? SourceNode);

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
    public ObservableCollection<FilePropertyEntry> MetadataEntries { get; } = new();
    public bool HasMetadata => MetadataEntries.Count > 0;
}

public sealed record StartupProblemItemViewModel(
    string Component,
    string ErrorMessage);
