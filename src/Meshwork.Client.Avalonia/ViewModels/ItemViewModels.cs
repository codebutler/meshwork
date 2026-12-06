using System;
using System.Collections.ObjectModel;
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

public sealed record ChatRoomListEntry(
    string RoomId,
    string Name,
    string NetworkName,
    int UserCount,
    bool HasPassword,
    bool InRoom,
    ChatRoom RoomRef)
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
    Node NodeRef);

public sealed partial class ChatConversationItem : ObservableObject
{
    public string Key { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Kind { get; init; } = "Room"; // "Room" or "DM"
    public ChatRoom? RoomRef { get; init; }
    public Node? DirectNodeRef { get; init; }
    public bool IsRoom => RoomRef != null;

    [ObservableProperty]
    private string subtitle = string.Empty;

    [ObservableProperty]
    private bool isActive;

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
    string SizeText,
    string ItemType,
    string FullPath,
    string InfoHash,
    SearchResult ResultRef);

public sealed partial class TransferItemViewModel : ObservableObject
{
    public TransferItemViewModel(IFileTransfer transfer)
    {
        TransferRef = transfer;
        Id = transfer.Id;
        FileName = transfer.File?.Name ?? transfer.Id;
    }

    public IFileTransfer TransferRef { get; }
    public string Id { get; }
    public string FileName { get; }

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
        PeerSummary = $"{TransferRef.Peers?.Length ?? 0} peer(s) • {FormatBytes(transferredBytes)} / {FormatBytes(TransferRef.File?.Size ?? 0)}";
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
    string Message);
