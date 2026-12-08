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
    private const double PodWidth = AvatarDimension + PodPadding * 2;
    private const double PodHeight = AvatarDimension + PodPadding * 2;

    private static readonly IBrush CanvasBgBrush = new SolidColorBrush(Color.FromRgb(0x4D, 0x4D, 0x4D));
    private static readonly IBrush NetworkBgBrush = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
    private static readonly IBrush NetworkTitleBrush = Brushes.White;

    private static readonly IBrush PodFillBrush = new SolidColorBrush(Color.FromArgb(0x80, 0x00, 0x00, 0x00));
    private static readonly IPen PodSelectedPen = new Pen(new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xB2, 0x00)), 2.5);
    private static readonly IPen PodTransitPen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xD2, 0x4C)), 2.0);

    private static readonly IBrush AvatarFallbackBg = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8));
    private static readonly IPen AvatarSelectedPen = new Pen(new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xB2, 0x00)), 2.5);

    private static readonly IPen ClassicConnectionPen = new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0x00, 0xFF, 0x00)), 2.0);
    private static readonly IPen DimmedConnectionPen = new Pen(new SolidColorBrush(Color.FromArgb(0x38, 0x00, 0xFF, 0x00)), 1.6);

    private static readonly IPen BestPathHaloPen = new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xB2, 0x00)), 7.5, lineCap: PenLineCap.Round);
    private static readonly IPen BestPathLinePen = new Pen(new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xC8, 0x32)), 3.0, lineCap: PenLineCap.Round);
    private static readonly IBrush BestPathArrowBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD4, 0x47));

    private static readonly IBrush HudBgBrush = new SolidColorBrush(Color.FromArgb(0x99, 0x00, 0x00, 0x00));
    private static readonly IBrush HoverLabelBgBrush = new SolidColorBrush(Color.FromArgb(0xC0, 0x00, 0x00, 0x00));
    private static readonly IBrush NoticeBgBrush = new SolidColorBrush(Color.FromArgb(0x99, 0x96, 0x96, 0x96));

    private static Bitmap? defaultAvatarBitmap;
    private static Bitmap? noticeIconBitmap;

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
    public event Action<Node?, Point>? ContextMenuRequested;

    public bool LastRightClickWasOnNode { get; private set; }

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
            DrawNoticeBanner(context, "You have not configured any networks.", "Select \"Preferences\" to add a network.", 16);
            DrawZoomHud(context, bounds);
            return;
        }

        // Compute initial positions cleanly without calling InvalidateVisual() inside Render()
        if (nodePositions.Count == 0 && bounds.Width > 10 && bounds.Height > 10)
        {
            ComputeLayoutPositions(autoArrangeIfEmpty: true);
        }

        using (context.PushTransform(Matrix.CreateScale(zoom, zoom) * Matrix.CreateTranslation(pan.X, pan.Y)))
        {
            foreach (var net in core.Networks)
            {
                if (net.ReadyLocalConnections.Length > 0)
                {
                    RenderNetwork(context, core, net);
                }
            }
        }

        // Classic disconnected overlay notice (ZoomableNetworkMap.DrawOverlay)
        double noticeY = 16;
        foreach (var net in core.Networks)
        {
            if (net.ReadyLocalConnections.Length == 0)
            {
                noticeY += DrawNoticeBanner(
                    context,
                    $"You are not connected to anybody on the {net.NetworkName} network.",
                    "Select \"Connect to a Friend\" above to get started.",
                    noticeY);
            }
        }

        // Classic ZoomableCairoArea bottom-right coordinate & scale HUD
        DrawZoomHud(context, bounds);
    }

    private void RenderNetwork(DrawingContext context, Core core, Network net)
    {
        var nodes = net.Nodes.Values.ToList();
        if (nodes.Count == 0)
        {
            return;
        }

        // Compute best weighted Dijkstra path if a remote node in this network is selected (approved click-to-highlight)
        RoutePath? bestPath = null;
        var bestPathEdges = new Dictionary<string, (string FromId, string ToId)>(StringComparer.OrdinalIgnoreCase);
        var transitNodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (SelectedNode != null &&
            ReferenceEquals(SelectedNode.Network, net) &&
            !string.Equals(SelectedNode.NodeID, net.LocalNode.NodeID, StringComparison.OrdinalIgnoreCase))
        {
            bestPath = net.GetBestPath(SelectedNode.NodeID);
            if (bestPath != null && bestPath.NodeIds.Count >= 2)
            {
                for (int i = 0; i < bestPath.NodeIds.Count; i++)
                {
                    var id = bestPath.NodeIds[i];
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
            }
        }

        // Precompute classic compact pod & avatar rectangles for each node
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

            var podRect = new Rect(center.X - PodWidth / 2.0, center.Y - PodHeight / 2.0, PodWidth, PodHeight);
            var avRect = new Rect(center.X - HalfAvatar, center.Y - HalfAvatar, AvatarDimension, AvatarDimension);

            podRects[key] = podRect;
            avatarRects[key] = avRect;

            minX = Math.Min(minX, podRect.Left);
            minY = Math.Min(minY, podRect.Top);
            maxX = Math.Max(maxX, podRect.Right);
            maxY = Math.Max(maxY, podRect.Bottom);
        }

        // Classic sharp-cornered flat #999999 network container (no border, 20pt white regular title)
        var netTitleFt = CreateText(net.NetworkName, 20, NetworkTitleBrush, FontWeight.Normal);
        var netRect = new Rect(
            minX - 28,
            minY - netTitleFt.Height - 24,
            Math.Max(netTitleFt.Width + 24, (maxX - minX) + 56),
            (maxY - minY) + netTitleFt.Height + 48);

        context.DrawRectangle(NetworkBgBrush, null, netRect);
        context.DrawText(netTitleFt, new Point(netRect.X + 4, netRect.Y + 2));

        // Draw classic translucent green cubic Bezier connections (with click-to-highlight shortest path)
        var drawnEdges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var highlightedCurves = new List<(Rect FromRect, Rect ToRect)>();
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
            if (!avatarRects.TryGetValue(keyA, out var rectA) || !avatarRects.TryGetValue(keyB, out var rectB))
            {
                continue;
            }

            var isOnBestPath = bestPathEdges.TryGetValue(edgeKey, out var directedHop);
            if (isOnBestPath)
            {
                var fromRect = string.Equals(directedHop.FromId, idA, StringComparison.OrdinalIgnoreCase) ? rectA : rectB;
                var toRect = string.Equals(directedHop.FromId, idA, StringComparison.OrdinalIgnoreCase) ? rectB : rectA;
                highlightedCurves.Add((fromRect, toRect));
            }
            else
            {
                var pen = hasBestPath ? DimmedConnectionPen : ClassicConnectionPen;
                DrawBezierConnection(context, rectA, rectB, pen, drawDirectionArrow: false);
            }
        }

        // Draw highlighted shortest-path curves on top
        foreach (var (fromRect, toRect) in highlightedCurves)
        {
            DrawBezierConnection(context, fromRect, toRect, BestPathHaloPen, drawDirectionArrow: false);
            DrawBezierConnection(context, fromRect, toRect, BestPathLinePen, drawDirectionArrow: true);
        }

        // Render classic dark translucent pod + 40x40 rounded avatar (no status dots, no captions, no "(You)")
        foreach (var node in nodes)
        {
            var key = MakeNodeKey(net, node);
            var podRect = podRects[key];
            var avRect = avatarRects[key];
            var isSelected = SelectedNode != null && string.Equals(SelectedNode.NodeID, node.NodeID, StringComparison.OrdinalIgnoreCase);
            var isTransitHop = transitNodeIds.Contains(node.NodeID);

            var podPen = isSelected ? PodSelectedPen : (isTransitHop ? PodTransitPen : null);
            context.DrawRectangle(PodFillBrush, podPen, podRect, 10, 10);

            context.DrawRectangle(AvatarFallbackBg, null, avRect, 6, 6);
            var avatar = GetNodeAvatar(core, node);
            if (avatar != null)
            {
                var clipGeo = new RectangleGeometry(avRect, 6, 6);
                using (context.PushGeometryClip(clipGeo))
                {
                    context.DrawImage(avatar, avRect);
                }
            }
            if (isSelected)
            {
                context.DrawRectangle(null, AvatarSelectedPen, avRect, 6, 6);
            }
        }

        // Classic hover nickname pill rendered directly over hovered node avatar
        if (hoverNode != null && ReferenceEquals(hoverNode.Network, net))
        {
            var hoverKey = MakeNodeKey(net, hoverNode);
            if (podRects.TryGetValue(hoverKey, out var hPod))
            {
                var nick = hoverNode.NickName ?? ShortId(hoverNode.NodeID);
                var ft = CreateText(nick, 11.5, Brushes.White, FontWeight.Normal);
                var pill = new Rect(
                    hPod.Center.X - ft.Width / 2.0 - 7,
                    hPod.Top - ft.Height - 8,
                    ft.Width + 14,
                    ft.Height + 6);
                context.DrawRectangle(HoverLabelBgBrush, null, pill, 4, 4);
                context.DrawText(ft, new Point(pill.X + 7, pill.Y + 3));
            }
        }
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

    private double DrawNoticeBanner(DrawingContext context, string primaryLine, string secondaryLine, double topY)
    {
        var primaryFt = CreateText(primaryLine, 12.5, Brushes.White, FontWeight.Bold);
        var secondaryFt = CreateText(secondaryLine, 11, Brushes.White, FontWeight.Normal);
        var textWidth = Math.Max(primaryFt.Width, secondaryFt.Width);
        var textHeight = primaryFt.Height + 3 + secondaryFt.Height;
        var iconSpace = noticeIconBitmap != null ? 32 : 0;
        var rect = new Rect(16, topY, Math.Min(Math.Max(Bounds.Width - 32, 120), textWidth + iconSpace + 28), textHeight + 20);
        context.DrawRectangle(NoticeBgBrush, null, rect, 8, 8);
        if (noticeIconBitmap != null)
        {
            context.DrawImage(noticeIconBitmap, new Rect(rect.X + 12, rect.Y + (rect.Height - 24) / 2.0, 24, 24));
        }
        context.DrawText(primaryFt, new Point(rect.X + 14 + iconSpace, rect.Y + 10));
        context.DrawText(secondaryFt, new Point(rect.X + 14 + iconSpace, rect.Y + 10 + primaryFt.Height + 3));
        return rect.Height + 10;
    }

    private void DrawZoomHud(DrawingContext context, Rect bounds)
    {
        var text = $"x:{pan.X:0.0} y:{pan.Y:0.0} *:{zoom:0.00}";
        var ft = CreateText(text, 10.5, Brushes.White, FontWeight.Normal);
        var rect = new Rect(
            Math.Max(8, bounds.Width - ft.Width - 22),
            Math.Max(8, bounds.Height - ft.Height - 16),
            ft.Width + 14,
            ft.Height + 8);
        context.DrawRectangle(HudBgBrush, null, rect, 4, 4);
        context.DrawText(ft, new Point(rect.X + 7, rect.Y + 4));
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

            if (isRightClick)
            {
                LastRightClickWasOnNode = true;
                ContextMenuRequested?.Invoke(hit.Value.Node, pos);
            }
            else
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
        else if (isRightClick)
        {
            LastRightClickWasOnNode = false;
            ContextMenuRequested?.Invoke(null, pos);
        }
        else
        {
            if (e.ClickCount >= 3)
            {
                ResetView();
            }
            else
            {
                SelectedNode = null;
                NodeSelected?.Invoke(null);
                isPanning = true;
                e.Pointer.Capture(this);
            }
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
            ToolTip.SetTip(this, BuildNodeTooltip(newHover));
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (hoverNode != null)
        {
            hoverNode = null;
            ToolTip.SetTip(this, null);
            InvalidateVisual();
        }
    }

    public string? BuildNodeTooltip(Node? node)
    {
        if (node == null)
        {
            return null;
        }

        var net = node.Network;
        if (net == null || node == net.LocalNode)
        {
            return $"{node.NickName} (You)";
        }

        var route = net.GetBestPath(node.NodeID);
        if (route != null && route.NodeIds.Count >= 2)
        {
            var names = route.NodeIds
                .Select(id => net.GetNode(id)?.NickName ?? ShortId(id))
                .ToList();
            var hopWord = route.HopCount == 1 ? "hop" : "hops";
            return $"{node.NickName}\nBest path: {string.Join(" → ", names)} ({route.HopCount} {hopWord} • cost {route.TotalCost:0})";
        }

        return $"{node.NickName}\nNo route available";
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
