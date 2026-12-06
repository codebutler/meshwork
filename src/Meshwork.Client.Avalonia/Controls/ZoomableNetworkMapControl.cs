using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Transport.WebRtc;
using Meshwork.Client.Avalonia.Services;

namespace Meshwork.Client.Avalonia.Controls;

/// <summary>
/// Faithful Avalonia port of Meshwork's original Cairo ZoomableNetworkMap:
/// charcoal canvas, light-gray network containers, dark translucent node pods with
/// 40x40 rounded avatars, orange selection ring, and 8-zone smooth cubic Bezier green links.
/// </summary>
public class ZoomableNetworkMapControl : Control
{
    public static readonly StyledProperty<Core?> MeshCoreProperty =
        AvaloniaProperty.Register<ZoomableNetworkMapControl, Core?>(nameof(MeshCore));

    public static readonly StyledProperty<Node?> SelectedNodeProperty =
        AvaloniaProperty.Register<ZoomableNetworkMapControl, Node?>(nameof(SelectedNode));

    private const double AvatarDimension = 40.0;
    private const double HalfAvatar = AvatarDimension / 2.0;
    private const double PodPadding = 8.0;
    private const double PodHeaderHeight = 22.0;
    private const double PodMinWidth = 104.0;
    private const double PodHeight = PodHeaderHeight + AvatarDimension + PodPadding * 2 + 16.0;

    private static readonly IBrush CanvasBgBrush = new SolidColorBrush(Color.FromRgb(0x4D, 0x4D, 0x4D));
    private static readonly IBrush NetworkBgBrush = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
    private static readonly IPen NetworkBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x76, 0x76, 0x76)), 1.5);
    private static readonly IBrush NetworkTitleBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF5));

    private static readonly IBrush PodFillBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x00, 0x00, 0x00));
    private static readonly IBrush PodHeaderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0x00, 0x00, 0x00));
    private static readonly IPen PodSelectedPen = new Pen(new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xB2, 0x00)), 2.5);
    private static readonly IPen PodTransitPen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xD2, 0x4C)), 2.0);
    private static readonly IPen PodDefaultPen = new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), 1.0);

    private static readonly IBrush AvatarFallbackBg = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8));
    private static readonly IPen AvatarBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x99, 0xD0, 0xD0, 0xD0)), 1.0);
    private static readonly IPen AvatarSelectedPen = new Pen(new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xB2, 0x00)), 2.5);

    private static readonly IPen DirectConnectionPen = new Pen(new SolidColorBrush(Color.FromArgb(0xAA, 0x33, 0xFF, 0x44)), 2.4);
    private static readonly IPen WebRtcConnectionPen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0x4E, 0xD8, 0xFF)), 2.4);
    private static readonly IPen RemoteConnectionPen = new Pen(
        new SolidColorBrush(Color.FromArgb(0x88, 0xCC, 0xFF, 0xCC)),
        2.0,
        new DashStyle([6, 4], 0));

    private static readonly IPen DimmedDirectPen = new Pen(new SolidColorBrush(Color.FromArgb(0x44, 0x33, 0xFF, 0x44)), 1.8);
    private static readonly IPen DimmedWebRtcPen = new Pen(new SolidColorBrush(Color.FromArgb(0x50, 0x4E, 0xD8, 0xFF)), 1.8);
    private static readonly IPen DimmedRemotePen = new Pen(
        new SolidColorBrush(Color.FromArgb(0x38, 0xCC, 0xFF, 0xCC)),
        1.6,
        new DashStyle([6, 4], 0));

    private static readonly IPen BestPathHaloPen = new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xB2, 0x00)), 8.5, lineCap: PenLineCap.Round);
    private static readonly IPen BestPathLinePen = new Pen(new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xC8, 0x32)), 3.2, lineCap: PenLineCap.Round);
    private static readonly IBrush BestPathArrowBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD4, 0x47));
    private static readonly IBrush RouteHudTextBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xE2, 0x8A));
    private static readonly IPen RouteHudBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0xAA, 0xFF, 0xB2, 0x00)), 1.0);

    private static readonly IBrush LatencyBgBrush = new SolidColorBrush(Color.FromArgb(0xB8, 0x28, 0x28, 0x28));
    private static readonly IBrush LatencyTextBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6));
    private static readonly IBrush PodTitleBrush = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEC));
    private static readonly IBrush PodSubBrush = new SolidColorBrush(Color.FromRgb(0xC2, 0xC2, 0xC2));
    private static readonly IBrush NoticeBgBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x24, 0x24, 0x24));
    private static readonly IPen NoticeBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)), 1.0);

    private static readonly IBrush LocalDotBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
    private static readonly IBrush RemoteDotBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));

    private static Bitmap? defaultAvatarBitmap;
    private static Bitmap? noticeIconBitmap;
    private static Bitmap? zoomIconBitmap;

    private readonly Dictionary<string, Point> nodePositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Rect> podRects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Rect> avatarRects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Bitmap> avatarCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Network> subscribedNetworks = new();

    private double zoom = 1.0;
    private Vector pan = new(0, 0);
    private bool isPanning;
    private string? draggingNodeKey;
    private Point lastPointerPos;
    private Node? hoverNode;

    public event Action<Node?>? NodeSelected;
    public event Action<Node>? NodeDoubleClicked;

    static ZoomableNetworkMapControl()
    {
        MeshCoreProperty.Changed.AddClassHandler<ZoomableNetworkMapControl>((ctrl, e) =>
            ctrl.OnMeshCoreChanged(e.OldValue as Core, e.NewValue as Core));
        SelectedNodeProperty.Changed.AddClassHandler<ZoomableNetworkMapControl>((ctrl, _) =>
            ctrl.InvalidateVisual());
    }

    public ZoomableNetworkMapControl()
    {
        ClipToBounds = true;
        Focusable = true;
        EnsureStaticIconsLoaded();
    }

    public Core? MeshCore
    {
        get => GetValue(MeshCoreProperty);
        set => SetValue(MeshCoreProperty, value);
    }

    public Node? SelectedNode
    {
        get => GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    private static void EnsureStaticIconsLoaded()
    {
        defaultAvatarBitmap ??= TryLoadAsset("avares://Meshwork.Client.Avalonia/Assets/avatar-generic-medium.png");
        noticeIconBitmap ??= TryLoadAsset("avares://Meshwork.Client.Avalonia/Assets/stock_icons/dialog-information_24.png");
        zoomIconBitmap ??= TryLoadAsset("avares://Meshwork.Client.Avalonia/Assets/zoom.png");
    }

    private static Bitmap? TryLoadAsset(string uri)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri(uri));
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? GetNodeAvatar(Core core, Node node)
    {
        if (avatarCache.TryGetValue(node.NodeID, out var cached))
        {
            return cached;
        }

        try
        {
            var bytes = core.AvatarManager?.GetAvatarBytes(node.NodeID);
            if (bytes != null && bytes.Length > 0)
            {
                using var ms = new MemoryStream(bytes);
                var bmp = new Bitmap(ms);
                avatarCache[node.NodeID] = bmp;
                return bmp;
            }
        }
        catch
        {
        }

        return defaultAvatarBitmap;
    }

    private Core? attachedCore;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (MeshCore != null && !ReferenceEquals(attachedCore, MeshCore))
        {
            OnMeshCoreChanged(attachedCore, MeshCore);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachCore(attachedCore);
        attachedCore = null;
        ClearAvatarCache();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (nodePositions.Count == 0 && e.NewSize.Width > 10 && e.NewSize.Height > 10 && MeshCore != null)
        {
            RefreshLayout(autoArrangeIfEmpty: true);
        }
    }

    private void ClearAvatarCache()
    {
        foreach (var bmp in avatarCache.Values)
        {
            try
            {
                bmp.Dispose();
            }
            catch
            {
            }
        }
        avatarCache.Clear();
    }

    private void OnAvatarsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ClearAvatarCache();
            InvalidateVisual();
        });
    }

    private void DetachCore(Core? oldCore)
    {
        if (oldCore == null)
        {
            return;
        }

        oldCore.NetworkAdded -= OnNetworkAdded;
        oldCore.NetworkRemoved -= OnNetworkRemoved;
        if (oldCore.AvatarManager is AvaloniaAvatarManager oldAvatars)
        {
            oldAvatars.AvatarsChanged -= OnAvatarsChanged;
        }
        foreach (var net in subscribedNetworks.ToList())
        {
            UnsubscribeNetwork(net);
        }
    }

    private void OnMeshCoreChanged(Core? oldCore, Core? newCore)
    {
        DetachCore(oldCore ?? attachedCore);
        attachedCore = newCore;
        ClearAvatarCache();

        if (newCore != null)
        {
            newCore.NetworkAdded += OnNetworkAdded;
            newCore.NetworkRemoved += OnNetworkRemoved;
            if (newCore.AvatarManager is AvaloniaAvatarManager newAvatars)
            {
                newAvatars.AvatarsChanged += OnAvatarsChanged;
            }
            foreach (var net in newCore.Networks)
            {
                SubscribeNetwork(net);
            }
            RefreshLayout(autoArrangeIfEmpty: true);
        }

        InvalidateVisual();
    }

    private void SubscribeNetwork(Network net)
    {
        if (!subscribedNetworks.Add(net))
        {
            return;
        }

        net.UserOnline += OnUserOnlineOrOffline;
        net.UserOffline += OnUserOnlineOrOffline;
        net.UpdateNodeInfo += OnNodeInfoUpdated;
        net.ConnectionUp += OnConnectionChanged;
        net.ConnectionDown += OnConnectionChanged;
    }

    private void UnsubscribeNetwork(Network net)
    {
        if (!subscribedNetworks.Remove(net))
        {
            return;
        }

        net.UserOnline -= OnUserOnlineOrOffline;
        net.UserOffline -= OnUserOnlineOrOffline;
        net.UpdateNodeInfo -= OnNodeInfoUpdated;
        net.ConnectionUp -= OnConnectionChanged;
        net.ConnectionDown -= OnConnectionChanged;
    }

    private void OnNetworkAdded(Network net)
    {
        SubscribeNetwork(net);
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: true));
    }

    private void OnNetworkRemoved(Network net)
    {
        UnsubscribeNetwork(net);
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: false));
    }

    private void OnUserOnlineOrOffline(Network net, Node node) =>
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: false));

    private void OnNodeInfoUpdated(Network net, string oldNick, Node node) =>
        Dispatcher.UIThread.Post(() => InvalidateVisual());

    private void OnConnectionChanged(INodeConnection conn) =>
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: false));

    public void RefreshLayout(bool autoArrangeIfEmpty = false)
    {
        ComputeLayoutPositions(autoArrangeIfEmpty);
        InvalidateVisual();
    }

    private void ComputeLayoutPositions(bool autoArrangeIfEmpty)
    {
        var core = MeshCore;
        if (core == null)
        {
            return;
        }

        var networks = core.Networks;
        double groupOffsetX = 0;

        for (int nIdx = 0; nIdx < networks.Length; nIdx++)
        {
            var net = networks[nIdx];
            var nodes = net.Nodes.Values.ToList();
            if (nodes.Count == 0)
            {
                continue;
            }

            var centerX = (Bounds.Width > 120 ? Bounds.Width / 2.0 : 420.0) + groupOffsetX;
            var centerY = Bounds.Height > 120 ? Bounds.Height / 2.0 : 280.0;

            var local = net.LocalNode;
            var localKey = MakeNodeKey(net, local);
            if (autoArrangeIfEmpty || !nodePositions.ContainsKey(localKey))
            {
                nodePositions[localKey] = new Point(centerX, centerY);
            }

            var others = nodes.Where(n => n != local).OrderBy(n => n.NickName).ToList();
            double radius = Math.Max(180.0, 115.0 + others.Count * 24.0);
            for (int i = 0; i < others.Count; i++)
            {
                var key = MakeNodeKey(net, others[i]);
                if (autoArrangeIfEmpty || !nodePositions.ContainsKey(key))
                {
                    var angle = (2.0 * Math.PI * i / Math.Max(1, others.Count)) - Math.PI / 2.0;
                    nodePositions[key] = new Point(
                        centerX + Math.Cos(angle) * radius,
                        centerY + Math.Sin(angle) * (radius * 0.78));
                }
            }

            groupOffsetX += 460;
        }
    }

    public void AutoArrange()
    {
        nodePositions.Clear();
        pan = new Vector(0, 0);
        zoom = 1.0;
        RefreshLayout(autoArrangeIfEmpty: true);
    }

    public void ResetView()
    {
        pan = new Vector(0, 0);
        zoom = 1.0;
        InvalidateVisual();
    }

    public void ZoomIn()
    {
        zoom = Math.Clamp(zoom * 1.15, 0.35, 2.5);
        InvalidateVisual();
    }

    public void ZoomOut()
    {
        zoom = Math.Clamp(zoom / 1.15, 0.35, 2.5);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        context.FillRectangle(CanvasBgBrush, bounds);

        var core = MeshCore;
        podRects.Clear();
        avatarRects.Clear();

        if (core == null || core.Networks.Length == 0)
        {
            DrawNoticeBanner(context, "No active Meshwork networks configured.", 20);
            return;
        }

        // Compute initial positions cleanly without calling InvalidateVisual() inside Render()
        if (nodePositions.Count == 0 && bounds.Width > 10 && bounds.Height > 10)
        {
            ComputeLayoutPositions(autoArrangeIfEmpty: true);
        }

        string? activeRouteSummary = null;
        using (context.PushTransform(Matrix.CreateScale(zoom, zoom) * Matrix.CreateTranslation(pan.X, pan.Y)))
        {
            foreach (var net in core.Networks)
            {
                var summary = RenderNetwork(context, core, net);
                if (!string.IsNullOrEmpty(summary))
                {
                    activeRouteSummary = summary;
                }
            }
        }

        // Render disconnected overlay notice just like original ZoomableNetworkMap.DrawOverlay
        double noticeY = 16;
        foreach (var net in core.Networks)
        {
            if (net.ReadyLocalConnections.Length == 0)
            {
                noticeY += DrawNoticeBanner(
                    context,
                    $"You are not connected to anybody on the {net.NetworkName} network.\nSelect \"Connect\" in the toolbar above to get started.",
                    noticeY);
            }
        }

        // Subtle zoom badge in bottom-left corner
        DrawZoomHud(context, bounds);

        // Best-path HUD pill when a remote node is selected
        if (!string.IsNullOrEmpty(activeRouteSummary))
        {
            DrawRouteHud(context, bounds, activeRouteSummary);
        }
    }

    private string? RenderNetwork(DrawingContext context, Core core, Network net)
    {
        var nodes = net.Nodes.Values.ToList();
        if (nodes.Count == 0)
        {
            return null;
        }

        // Compute best weighted Dijkstra path if a remote node in this network is selected
        RoutePath? bestPath = null;
        var bestPathEdges = new Dictionary<string, (string FromId, string ToId)>(StringComparer.OrdinalIgnoreCase);
        var transitNodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? routeSummary = null;

        if (SelectedNode != null &&
            ReferenceEquals(SelectedNode.Network, net) &&
            !string.Equals(SelectedNode.NodeID, net.LocalNode.NodeID, StringComparison.OrdinalIgnoreCase))
        {
            bestPath = net.GetBestPath(SelectedNode.NodeID);
            if (bestPath != null && bestPath.NodeIds.Count >= 2)
            {
                var names = new List<string>(bestPath.NodeIds.Count);
                for (int i = 0; i < bestPath.NodeIds.Count; i++)
                {
                    var id = bestPath.NodeIds[i];
                    var hopNode = net.GetNode(id);
                    names.Add(hopNode?.NickName ?? ShortId(id));
                    if (i > 0 && i < bestPath.NodeIds.Count - 1)
                    {
                        transitNodeIds.Add(id);
                    }
                    if (i + 1 < bestPath.NodeIds.Count)
                    {
                        var nextId = bestPath.NodeIds[i + 1];
                        var eKey = MakeEdgeKey(id, nextId);
                        bestPathEdges[eKey] = (id, nextId);
                    }
                }
                var hopWord = bestPath.HopCount == 1 ? "hop" : "hops";
                routeSummary = $"Best path: {string.Join(" → ", names)} ({bestPath.HopCount} {hopWord} • cost {bestPath.TotalCost:0})";
            }
        }

        // Precompute pod & avatar rectangles for each node
        var nodeKeyToAvatarCenter = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var node in nodes)
        {
            var key = MakeNodeKey(net, node);
            if (!nodePositions.TryGetValue(key, out var center))
            {
                center = new Point(Bounds.Width / 2.0, Bounds.Height / 2.0);
                nodePositions[key] = center;
            }

            var label = node == net.LocalNode ? $"{node.NickName} (You)" : (node.NickName ?? node.NodeID[..8]);
            var labelFt = CreateText(label, 12, PodTitleBrush, FontWeight.SemiBold);
            var podW = Math.Max(PodMinWidth, labelFt.Width + 28);
            var podRect = new Rect(center.X - podW / 2.0, center.Y - PodHeight / 2.0, podW, PodHeight);
            var avRect = new Rect(
                center.X - HalfAvatar,
                podRect.Y + PodHeaderHeight + PodPadding,
                AvatarDimension,
                AvatarDimension);

            podRects[key] = podRect;
            avatarRects[key] = avRect;
            nodeKeyToAvatarCenter[key] = avRect.Center;

            minX = Math.Min(minX, podRect.Left);
            minY = Math.Min(minY, podRect.Top);
            maxX = Math.Max(maxX, podRect.Right);
            maxY = Math.Max(maxY, podRect.Bottom);
        }

        // Draw light-gray rounded Network background enclosure (just like original ZoomableNetworkMap)
        var netTitleFt = CreateText(net.NetworkName, 17, NetworkTitleBrush, FontWeight.Bold);
        var netRect = new Rect(
            minX - 28,
            minY - netTitleFt.Height - 28,
            (maxX - minX) + 56,
            (maxY - minY) + netTitleFt.Height + 52);

        context.DrawRectangle(NetworkBgBrush, NetworkBorderPen, netRect, 16, 16);
        context.DrawText(netTitleFt, new Point(netRect.X + 16, netRect.Y + 10));

        // Pass 1: Draw non-highlighted connections (dimmed when a best path is active)
        // Pass 2: Draw highlighted best-path edges on top with glow + directional arrow
        // Pass 3: Draw latency badges on top of all curves
        var drawnEdges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var highlightedCurves = new List<(Rect FromRect, Rect ToRect)>();
        var linkBadges = new List<(Point Midpoint, string Text, bool OnBestPath)>();
        var hasBestPath = bestPathEdges.Count > 0;

        foreach (var conn in net.Connections)
        {
            if (conn.NodeLocal == null || conn.NodeRemote == null)
            {
                continue;
            }
            if (conn is LocalNodeConnection lc && lc.ConnectionState != ConnectionState.Ready)
            {
                continue;
            }

            var idA = conn.NodeLocal.NodeID;
            var idB = conn.NodeRemote.NodeID;
            var edgeKey = MakeEdgeKey(idA, idB);
            if (!drawnEdges.Add(edgeKey))
            {
                continue;
            }

            var keyA = MakeNodeKey(net, conn.NodeLocal);
            var keyB = MakeNodeKey(net, conn.NodeRemote);
            if (!podRects.TryGetValue(keyA, out var rectA) || !podRects.TryGetValue(keyB, out var rectB))
            {
                continue;
            }

            var isLocal = conn is LocalNodeConnection;
            var isWebRtc = conn is LocalNodeConnection localConn && localConn.Transport is WebRtcTransport;
            var isOnBestPath = bestPathEdges.TryGetValue(edgeKey, out var directedHop);

            Point midpoint;
            if (isOnBestPath)
            {
                var fromRect = string.Equals(directedHop.FromId, idA, StringComparison.OrdinalIgnoreCase) ? rectA : rectB;
                var toRect = string.Equals(directedHop.FromId, idA, StringComparison.OrdinalIgnoreCase) ? rectB : rectA;
                highlightedCurves.Add((fromRect, toRect));
                midpoint = ComputeBezierMidpoint(fromRect, toRect);
            }
            else
            {
                var pen = hasBestPath
                    ? (isWebRtc ? DimmedWebRtcPen : (isLocal ? DimmedDirectPen : DimmedRemotePen))
                    : (isWebRtc ? WebRtcConnectionPen : (isLocal ? DirectConnectionPen : RemoteConnectionPen));
                midpoint = DrawBezierConnection(context, rectA, rectB, pen, drawDirectionArrow: false);
            }

            if (conn is LocalNodeConnection readyConn)
            {
                var badgeText = isWebRtc
                    ? (readyConn.Latency > 0 ? $"WebRTC • {readyConn.Latency:0} ms" : "WebRTC")
                    : (readyConn.Latency > 0 ? $"{readyConn.Latency:0} ms" : "TCP");
                linkBadges.Add((midpoint, badgeText, isOnBestPath));
            }
        }

        // Draw highlighted best-path curves on top of dimmed links
        foreach (var (fromRect, toRect) in highlightedCurves)
        {
            DrawBezierConnection(context, fromRect, toRect, BestPathHaloPen, drawDirectionArrow: false);
            DrawBezierConnection(context, fromRect, toRect, BestPathLinePen, drawDirectionArrow: true);
        }

        foreach (var (midpoint, badgeText, onBestPath) in linkBadges)
        {
            var ft = CreateText(badgeText, 10, onBestPath ? RouteHudTextBrush : LatencyTextBrush, FontWeight.Medium);
            var pillRect = new Rect(
                midpoint.X - ft.Width / 2.0 - 6,
                midpoint.Y - ft.Height / 2.0 - 2,
                ft.Width + 12,
                ft.Height + 4);
            context.DrawRectangle(LatencyBgBrush, onBestPath ? RouteHudBorderPen : null, pillRect, 6, 6);
            context.DrawText(ft, new Point(pillRect.X + 6, pillRect.Y + 2));
        }

        // Render each NodeGroup pod + 40x40 rounded avatar
        foreach (var node in nodes)
        {
            var key = MakeNodeKey(net, node);
            var podRect = podRects[key];
            var avRect = avatarRects[key];
            var isSelected = SelectedNode != null && string.Equals(SelectedNode.NodeID, node.NodeID, StringComparison.OrdinalIgnoreCase);
            var isTransitHop = transitNodeIds.Contains(node.NodeID);

            // Translucent dark pod
            var podPen = isSelected ? PodSelectedPen : (isTransitHop ? PodTransitPen : PodDefaultPen);
            context.DrawRectangle(PodFillBrush, podPen, podRect, 12, 12);

            // Subtle darker pod header strip
            var headerRect = new Rect(podRect.X + 1, podRect.Y + 1, podRect.Width - 2, PodHeaderHeight);
            context.DrawRectangle(PodHeaderBrush, null, headerRect, 11, 11);

            // Status dot + Nickname in header
            var isDirect = node == net.LocalNode || node.IsConnectedLocally;
            context.DrawEllipse(isDirect ? LocalDotBrush : RemoteDotBrush, null, new Point(podRect.X + 12, podRect.Y + PodHeaderHeight / 2.0 + 1), 3.5, 3.5);

            var displayName = node == net.LocalNode ? $"{node.NickName} (You)" : (node.NickName ?? node.NodeID[..8]);
            var nameFt = CreateText(displayName, 11.5, PodTitleBrush, FontWeight.SemiBold);
            context.DrawText(nameFt, new Point(podRect.X + 20, podRect.Y + (PodHeaderHeight - nameFt.Height) / 2.0 + 1));

            // 40x40 rounded avatar thumbnail
            context.DrawRectangle(AvatarFallbackBg, null, avRect, 8, 8);
            var avatar = GetNodeAvatar(core, node);
            if (avatar != null)
            {
                var clipGeo = new RectangleGeometry(avRect, 8, 8);
                using (context.PushGeometryClip(clipGeo))
                {
                    context.DrawImage(avatar, avRect);
                }
            }
            context.DrawRectangle(null, isSelected ? AvatarSelectedPen : (isTransitHop ? PodTransitPen : AvatarBorderPen), avRect, 8, 8);

            // Compact file count / E2E status caption under avatar
            var subText = node.Files > 0
                ? $"{node.Files} file{(node.Files == 1 ? "" : "s")}"
                : (node.FinishedKeyExchange ? "E2E ready" : ShortId(node.NodeID));
            var subFt = CreateText(subText, 10, PodSubBrush, FontWeight.Normal);
            context.DrawText(subFt, new Point(podRect.Center.X - subFt.Width / 2.0, avRect.Bottom + 3));

            // Classic hover tooltip pill
            if (hoverNode == node)
            {
                var tipFt = CreateText($"{displayName} ({ShortId(node.NodeID)})", 11, Brushes.White, FontWeight.Medium);
                var tipRect = new Rect(
                    podRect.Center.X - tipFt.Width / 2.0 - 8,
                    podRect.Y - tipFt.Height - 10,
                    tipFt.Width + 16,
                    tipFt.Height + 6);
                context.DrawRectangle(NoticeBgBrush, NoticeBorderPen, tipRect, 8, 8);
                context.DrawText(tipFt, new Point(tipRect.X + 8, tipRect.Y + 3));
            }
        }

        return routeSummary;
    }

    private static string MakeEdgeKey(string idA, string idB) =>
        string.CompareOrdinal(idA, idB) <= 0 ? $"{idA}|{idB}" : $"{idB}|{idA}";

    private static (Point Start, Point Cp1, Point Cp2, Point End) ComputeBezierPoints(Rect a, Rect b)
    {
        var cA = a.Center;
        var cB = b.Center;
        var dx = cB.X - cA.X;
        var dy = cB.Y - cA.Y;

        Point start, end, cp1, cp2;
        if (Math.Abs(dy) > Math.Abs(dx))
        {
            if (dy >= 0)
            {
                start = new Point(cA.X, a.Bottom);
                end = new Point(cB.X, b.Top);
            }
            else
            {
                start = new Point(cA.X, a.Top);
                end = new Point(cB.X, b.Bottom);
            }
            var midY = (start.Y + end.Y) / 2.0;
            cp1 = new Point(start.X, midY);
            cp2 = new Point(end.X, midY);
        }
        else
        {
            if (dx >= 0)
            {
                start = new Point(a.Right, cA.Y);
                end = new Point(b.Left, cB.Y);
            }
            else
            {
                start = new Point(a.Left, cA.Y);
                end = new Point(b.Right, cB.Y);
            }
            var midX = (start.X + end.X) / 2.0;
            cp1 = new Point(midX, start.Y);
            cp2 = new Point(midX, end.Y);
        }

        return (start, cp1, cp2, end);
    }

    private static Point EvalBezier(Point p0, Point p1, Point p2, Point p3, double t)
    {
        var u = 1.0 - t;
        var x = u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X;
        var y = u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y;
        return new Point(x, y);
    }

    private static Point ComputeBezierMidpoint(Rect a, Rect b)
    {
        var (start, cp1, cp2, end) = ComputeBezierPoints(a, b);
        return EvalBezier(start, cp1, cp2, end, 0.5);
    }

    private static Point DrawBezierConnection(DrawingContext context, Rect a, Rect b, IPen pen, bool drawDirectionArrow)
    {
        var (start, cp1, cp2, end) = ComputeBezierPoints(a, b);

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(start, false);
            ctx.CubicBezierTo(cp1, cp2, end);
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geo);

        if (drawDirectionArrow)
        {
            // Place a crisp directional chevron at t = 0.72 (away from midpoint latency badge)
            var tip = EvalBezier(start, cp1, cp2, end, 0.74);
            var prev = EvalBezier(start, cp1, cp2, end, 0.66);
            var vx = tip.X - prev.X;
            var vy = tip.Y - prev.Y;
            var len = Math.Sqrt(vx * vx + vy * vy);
            if (len > 0.001)
            {
                var ux = vx / len;
                var uy = vy / len;
                const double arrowLen = 9.0;
                const double arrowHalfWidth = 5.0;
                var baseCenter = new Point(tip.X - ux * arrowLen, tip.Y - uy * arrowLen);
                var leftWing = new Point(baseCenter.X - uy * arrowHalfWidth, baseCenter.Y + ux * arrowHalfWidth);
                var rightWing = new Point(baseCenter.X + uy * arrowHalfWidth, baseCenter.Y - ux * arrowHalfWidth);

                var arrowGeo = new StreamGeometry();
                using (var actx = arrowGeo.Open())
                {
                    actx.BeginFigure(tip, true);
                    actx.LineTo(leftWing);
                    actx.LineTo(rightWing);
                    actx.EndFigure(true);
                }
                context.DrawGeometry(BestPathArrowBrush, null, arrowGeo);
            }
        }

        return EvalBezier(start, cp1, cp2, end, 0.5);
    }

    private void DrawRouteHud(DrawingContext context, Rect bounds, string summary)
    {
        var ft = CreateText(summary, 11.5, RouteHudTextBrush, FontWeight.SemiBold);
        var w = Math.Min(bounds.Width - 24, ft.Width + 20);
        var h = ft.Height + 10;
        var rect = new Rect((bounds.Width - w) / 2.0, 12, w, h);
        context.DrawRectangle(NoticeBgBrush, RouteHudBorderPen, rect, 8, 8);
        context.DrawText(ft, new Point(rect.X + 10, rect.Y + 5));
    }

    private double DrawNoticeBanner(DrawingContext context, string message, double topY)
    {
        var ft = CreateText(message, 12.5, Brushes.White, FontWeight.Normal);
        var iconSpace = noticeIconBitmap != null ? 32 : 0;
        var rect = new Rect(20, topY, Math.Min(Bounds.Width - 40, ft.Width + iconSpace + 28), ft.Height + 20);
        context.DrawRectangle(NoticeBgBrush, NoticeBorderPen, rect, 10, 10);
        if (noticeIconBitmap != null)
        {
            context.DrawImage(noticeIconBitmap, new Rect(rect.X + 12, rect.Y + (rect.Height - 24) / 2.0, 24, 24));
        }
        context.DrawText(ft, new Point(rect.X + 14 + iconSpace, rect.Y + 10));
        return rect.Height + 10;
    }

    private void DrawZoomHud(DrawingContext context, Rect bounds)
    {
        var text = $"{(int)Math.Round(zoom * 100)}%";
        var ft = CreateText(text, 11, LatencyTextBrush, FontWeight.Medium);
        var iconW = zoomIconBitmap != null ? 18 : 0;
        var rect = new Rect(12, bounds.Height - 32, ft.Width + iconW + 18, 22);
        context.DrawRectangle(LatencyBgBrush, null, rect, 6, 6);
        if (zoomIconBitmap != null)
        {
            context.DrawImage(zoomIconBitmap, new Rect(rect.X + 6, rect.Y + 3, 16, 16));
        }
        context.DrawText(ft, new Point(rect.X + 8 + iconW, rect.Y + (rect.Height - ft.Height) / 2.0));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pos = e.GetPosition(this);
        lastPointerPos = pos;
        var worldPos = ScreenToWorld(pos);

        var point = e.GetCurrentPoint(this);
        var isRightClick = point.Properties.IsRightButtonPressed;

        var hit = HitTestNode(worldPos);
        if (hit != null)
        {
            SelectedNode = hit.Value.Node;
            NodeSelected?.Invoke(hit.Value.Node);

            if (!isRightClick)
            {
                draggingNodeKey = hit.Value.Key;
                e.Pointer.Capture(this);

                if (e.ClickCount >= 2)
                {
                    draggingNodeKey = null;
                    NodeDoubleClicked?.Invoke(hit.Value.Node);
                }
            }
        }
        else if (!isRightClick)
        {
            SelectedNode = null;
            NodeSelected?.Invoke(null);
            isPanning = true;
            e.Pointer.Capture(this);
        }

        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var delta = pos - lastPointerPos;
        lastPointerPos = pos;

        if (draggingNodeKey != null && nodePositions.TryGetValue(draggingNodeKey, out var current))
        {
            nodePositions[draggingNodeKey] = new Point(current.X + delta.X / zoom, current.Y + delta.Y / zoom);
            InvalidateVisual();
            return;
        }

        if (isPanning)
        {
            pan = new Vector(pan.X + delta.X, pan.Y + delta.Y);
            InvalidateVisual();
            return;
        }

        var hit = HitTestNode(ScreenToWorld(pos));
        var newHover = hit?.Node;
        if (!ReferenceEquals(hoverNode, newHover))
        {
            hoverNode = newHover;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        isPanning = false;
        draggingNodeKey = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var factor = e.Delta.Y > 0 ? 1.12 : 1.0 / 1.12;
        var nextZoom = Math.Clamp(zoom * factor, 0.35, 2.5);
        var pointer = e.GetPosition(this);
        var worldBefore = ScreenToWorld(pointer);
        zoom = nextZoom;
        pan = new Vector(pointer.X - worldBefore.X * zoom, pointer.Y - worldBefore.Y * zoom);
        InvalidateVisual();
    }

    private Point ScreenToWorld(Point screen) => new((screen.X - pan.X) / zoom, (screen.Y - pan.Y) / zoom);

    private (string Key, Node Node)? HitTestNode(Point worldPoint)
    {
        var core = MeshCore;
        if (core == null)
        {
            return null;
        }

        foreach (var net in core.Networks)
        {
            foreach (var node in net.Nodes.Values)
            {
                var key = MakeNodeKey(net, node);
                if (podRects.TryGetValue(key, out var rect) && rect.Contains(worldPoint))
                {
                    return (key, node);
                }
            }
        }

        return null;
    }

    private static string MakeNodeKey(Network net, Node node) => $"{net.NetworkID}:{node.NodeID}";

    private static string ShortId(string id) => id.Length <= 8 ? id : id[..8] + "…";

    private static FormattedText CreateText(string text, double size, IBrush brush, FontWeight weight)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, weight),
            size,
            brush);
    }
}
