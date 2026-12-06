using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Destination;
using BackendCore = Meshwork.Backend.Core.Core;

namespace Meshwork.Client.Avalonia.Controls;

public class ZoomableNetworkMapControl : Control
{
    public static readonly StyledProperty<BackendCore?> MeshCoreProperty =
        AvaloniaProperty.Register<ZoomableNetworkMapControl, BackendCore?>(nameof(MeshCore));

    public static readonly StyledProperty<Node?> SelectedNodeProperty =
        AvaloniaProperty.Register<ZoomableNetworkMapControl, Node?>(nameof(SelectedNode));

    public BackendCore? MeshCore {
        get => GetValue(MeshCoreProperty);
        set => SetValue(MeshCoreProperty, value);
    }

    public Node? SelectedNode {
        get => GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public event Action<Node?>? NodeSelected;
    public event Action<Node>? NodeDoubleClicked;

    private sealed class NodeLayout
    {
        public required Node Node { get; init; }
        public Point Position { get; set; }
        public string GroupKey { get; set; } = string.Empty;
    }

    private readonly Dictionary<string, NodeLayout> nodeLayouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object layoutLock = new();

    private double zoom = 1.0;
    private Point panOffset = new(40, 40);
    private NodeLayout? draggedNode;
    private bool isPanning;
    private Point lastPointerPos;
    private Node? hoveredNode;

    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#141821"));
    private static readonly IBrush GridBrush = new SolidColorBrush(Color.Parse("#1D2330"));
    private static readonly IBrush NetworkPanelBrush = new SolidColorBrush(Color.FromArgb(140, 32, 41, 56));
    private static readonly IPen NetworkBorderPen = new Pen(new SolidColorBrush(Color.Parse("#334155")), 1.5);
    private static readonly IBrush GroupPanelBrush = new SolidColorBrush(Color.FromArgb(130, 45, 55, 72));
    private static readonly IPen GroupBorderPen = new Pen(new SolidColorBrush(Color.Parse("#475569")), 1.0);
    private static readonly IBrush NodeCardBrush = new SolidColorBrush(Color.Parse("#1E293B"));
    private static readonly IBrush LocalNodeCardBrush = new SolidColorBrush(Color.Parse("#1E3A5F"));
    private static readonly IBrush SelectedCardBrush = new SolidColorBrush(Color.Parse("#294D7D"));
    private static readonly IPen NodeBorderPen = new Pen(new SolidColorBrush(Color.Parse("#64748B")), 1.5);
    private static readonly IPen SelectedBorderPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 2.5);
    private static readonly IPen HoveredBorderPen = new Pen(new SolidColorBrush(Color.Parse("#94A3B8")), 2.0);
    private static readonly IPen LocalReadyLinePen = new Pen(new SolidColorBrush(Color.Parse("#22C55E")), 2.5);
    private static readonly IPen LocalConnectingLinePen = new Pen(new SolidColorBrush(Color.Parse("#F59E0B")), 2.0, new DashStyle(new[] { 4.0, 4.0 }, 0));
    private static readonly IPen RemoteLinePen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 1.75, new DashStyle(new[] { 6.0, 4.0 }, 0));
    private static readonly IBrush TextPrimaryBrush = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly IBrush TextMutedBrush = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush VerifiedBadgeBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush UnverifiedBadgeBrush = new SolidColorBrush(Color.Parse("#F59E0B"));

    private const double NodeCardWidth = 148;
    private const double NodeCardHeight = 58;

    static ZoomableNetworkMapControl()
    {
        AffectsRender<ZoomableNetworkMapControl>(MeshCoreProperty, SelectedNodeProperty);
    }

    public ZoomableNetworkMapControl()
    {
        ClipToBounds = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MeshCoreProperty) {
            if (change.OldValue is BackendCore oldCore) {
                UnhookCore(oldCore);
            }
            if (change.NewValue is BackendCore newCore) {
                HookCore(newCore);
                RefreshLayout(autoArrangeIfEmpty: true);
            }
        }
    }

    private void HookCore(BackendCore core)
    {
        core.NetworkAdded += OnNetworkAdded;
        core.NetworkRemoved += OnNetworkRemoved;
        foreach (var net in core.Networks) {
            HookNetwork(net);
        }
    }

    private void UnhookCore(BackendCore core)
    {
        core.NetworkAdded -= OnNetworkAdded;
        core.NetworkRemoved -= OnNetworkRemoved;
        foreach (var net in core.Networks) {
            UnhookNetwork(net);
        }
    }

    private void HookNetwork(Network net)
    {
        net.UserOnline += OnTopologyChanged;
        net.UserOffline += OnTopologyChanged;
        net.UpdateNodeInfo += OnNodeUpdated;
        net.ConnectionUp += OnConnectionChanged;
        net.ConnectionDown += OnConnectionChanged;
        net.NewIncomingConnection += OnLocalConnectionChanged;
        net.ConnectingTo += OnLocalConnectionChanged;
        net.CleanupFinished += OnCleanupFinished;
    }

    private void UnhookNetwork(Network net)
    {
        net.UserOnline -= OnTopologyChanged;
        net.UserOffline -= OnTopologyChanged;
        net.UpdateNodeInfo -= OnNodeUpdated;
        net.ConnectionUp -= OnConnectionChanged;
        net.ConnectionDown -= OnConnectionChanged;
        net.NewIncomingConnection -= OnLocalConnectionChanged;
        net.ConnectingTo -= OnLocalConnectionChanged;
        net.CleanupFinished -= OnCleanupFinished;
    }

    private void OnNetworkAdded(Network network)
    {
        HookNetwork(network);
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: true));
    }

    private void OnNetworkRemoved(Network network)
    {
        UnhookNetwork(network);
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: false));
    }

    private void OnTopologyChanged(Network network, Node node) =>
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: false));

    private void OnNodeUpdated(Network network, string oldNick, Node node) =>
        Dispatcher.UIThread.Post(InvalidateVisual);

    private void OnConnectionChanged(INodeConnection connection) =>
        Dispatcher.UIThread.Post(InvalidateVisual);

    private void OnLocalConnectionChanged(Network network, LocalNodeConnection connection) =>
        Dispatcher.UIThread.Post(InvalidateVisual);

    private void OnCleanupFinished(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => RefreshLayout(autoArrangeIfEmpty: false));

    public void RefreshLayout(bool autoArrangeIfEmpty = false)
    {
        var core = MeshCore;
        if (core == null) {
            return;
        }

        lock (layoutLock) {
            var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var netIndex = 0;

            foreach (var network in core.Networks) {
                var nodes = network.Nodes.Values.ToList();
                var centerX = 280.0 + netIndex * 540.0;
                var centerY = 230.0;
                var radius = Math.Max(140.0, nodes.Count * 28.0);

                var remoteIndex = 0;
                var remoteCount = Math.Max(1, nodes.Count - 1);

                foreach (var node in nodes) {
                    var key = $"{network.NetworkID}:{node.NodeID}";
                    activeKeys.Add(key);

                    var groupKey = GetGroupKey(node);
                    if (!nodeLayouts.TryGetValue(key, out var existing)) {
                        Point pos;
                        if (node.IsMe) {
                            pos = new Point(centerX, centerY);
                        } else {
                            var angle = (2.0 * Math.PI * remoteIndex) / remoteCount - Math.PI / 2.0;
                            pos = new Point(centerX + Math.Cos(angle) * radius, centerY + Math.Sin(angle) * radius);
                            remoteIndex++;
                        }

                        nodeLayouts[key] = new NodeLayout {
                            Node = node,
                            Position = pos,
                            GroupKey = groupKey
                        };
                    } else {
                        existing.GroupKey = groupKey;
                    }
                }
                netIndex++;
            }

            foreach (var staleKey in nodeLayouts.Keys.Where(k => !activeKeys.Contains(k)).ToList()) {
                nodeLayouts.Remove(staleKey);
            }

            if (autoArrangeIfEmpty) {
                ArrangeAllLocked();
            }
        }

        InvalidateVisual();
    }

    public void AutoArrange()
    {
        lock (layoutLock) {
            ArrangeAllLocked();
        }
        InvalidateVisual();
    }

    public void ResetView()
    {
        zoom = 1.0;
        panOffset = new Point(40, 40);
        InvalidateVisual();
    }

    private void ArrangeAllLocked()
    {
        var core = MeshCore;
        if (core == null) {
            return;
        }

        var netIndex = 0;
        foreach (var network in core.Networks) {
            var nodes = network.Nodes.Values.ToList();
            var centerX = Math.Max(260, (Bounds.Width > 100 ? Bounds.Width / 2.0 - 40 : 280)) + netIndex * 520.0;
            var centerY = Math.Max(210, (Bounds.Height > 100 ? Bounds.Height / 2.0 - 40 : 220));
            var radius = Math.Max(155.0, nodes.Count * 30.0);

            var remoteIdx = 0;
            var remoteTotal = Math.Max(1, nodes.Count(n => !n.IsMe));

            foreach (var node in nodes) {
                var key = $"{network.NetworkID}:{node.NodeID}";
                if (!nodeLayouts.TryGetValue(key, out var layout)) {
                    layout = new NodeLayout { Node = node, GroupKey = GetGroupKey(node) };
                    nodeLayouts[key] = layout;
                }

                if (node.IsMe) {
                    layout.Position = new Point(centerX, centerY);
                } else {
                    var angle = (2.0 * Math.PI * remoteIdx) / remoteTotal - Math.PI / 2.0;
                    layout.Position = new Point(centerX + Math.Cos(angle) * radius, centerY + Math.Sin(angle) * radius);
                    remoteIdx++;
                }
            }
            netIndex++;
        }
    }

    private static string GetGroupKey(Node node)
    {
        var dests = node.Destinations;
        if (dests != null) {
            foreach (var dest in dests) {
                if (dest is IPv4Destination v4 && v4.IsExternal) {
                    return v4.IPAddress.ToString();
                }
            }
        }
        return node.NickName;
    }

    private Point WorldToScreen(Point world) => new(world.X * zoom + panOffset.X, world.Y * zoom + panOffset.Y);
    private Point ScreenToWorld(Point screen) => new((screen.X - panOffset.X) / zoom, (screen.Y - panOffset.Y) / zoom);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, Bounds.Width, Bounds.Height));
        DrawBackgroundGrid(context);

        var core = MeshCore;
        if (core == null) {
            DrawCenteredHint(context, "Initializing Meshwork Core...");
            return;
        }

        lock (layoutLock) {
            if (nodeLayouts.Count == 0) {
                RefreshLayout();
            }

            foreach (var network in core.Networks) {
                var netNodes = nodeLayouts
                    .Where(kvp => kvp.Key.StartsWith(network.NetworkID + ":", StringComparison.OrdinalIgnoreCase))
                    .Select(kvp => kvp.Value)
                    .ToList();

                if (netNodes.Count == 0) {
                    continue;
                }

                // 1. Network outer bounding box
                var minX = netNodes.Min(n => n.Position.X - NodeCardWidth / 2.0) - 36;
                var minY = netNodes.Min(n => n.Position.Y - NodeCardHeight / 2.0) - 48;
                var maxX = netNodes.Max(n => n.Position.X + NodeCardWidth / 2.0) + 36;
                var maxY = netNodes.Max(n => n.Position.Y + NodeCardHeight / 2.0) + 36;

                var topLeft = WorldToScreen(new Point(minX, minY));
                var bottomRight = WorldToScreen(new Point(maxX, maxY));
                var netRect = new Rect(topLeft, bottomRight);
                context.DrawRectangle(NetworkPanelBrush, NetworkBorderPen, netRect, 14, 14);

                var netTitle = new FormattedText(
                    $"{network.NetworkName} ({netNodes.Count} nodes)",
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    Typeface.Default,
                    Math.Max(10, 14 * zoom),
                    TextPrimaryBrush);
                context.DrawText(netTitle, new Point(topLeft.X + 12, topLeft.Y + 8));

                // 2. IP-grouped node clusters (when multiple nodes share an external IP)
                foreach (var group in netNodes.GroupBy(n => n.GroupKey).Where(g => g.Count() > 1)) {
                    var gMinX = group.Min(n => n.Position.X - NodeCardWidth / 2.0) - 14;
                    var gMinY = group.Min(n => n.Position.Y - NodeCardHeight / 2.0) - 22;
                    var gMaxX = group.Max(n => n.Position.X + NodeCardWidth / 2.0) + 14;
                    var gMaxY = group.Max(n => n.Position.Y + NodeCardHeight / 2.0) + 14;
                    var gRect = new Rect(WorldToScreen(new Point(gMinX, gMinY)), WorldToScreen(new Point(gMaxX, gMaxY)));
                    context.DrawRectangle(GroupPanelBrush, GroupBorderPen, gRect, 10, 10);

                    var groupLabel = new FormattedText(
                        group.Key,
                        CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        Typeface.Default,
                        Math.Max(9, 11 * zoom),
                        TextMutedBrush);
                    context.DrawText(groupLabel, new Point(gRect.X + 8, gRect.Y + 4));
                }

                // 3. Connections (Local & Remote Multi-Hop)
                foreach (var conn in network.Connections) {
                    if (conn.NodeLocal == null || conn.NodeRemote == null) {
                        continue;
                    }
                    var k1 = $"{network.NetworkID}:{conn.NodeLocal.NodeID}";
                    var k2 = $"{network.NetworkID}:{conn.NodeRemote.NodeID}";
                    if (!nodeLayouts.TryGetValue(k1, out var l1) || !nodeLayouts.TryGetValue(k2, out var l2)) {
                        continue;
                    }

                    var p1 = WorldToScreen(l1.Position);
                    var p2 = WorldToScreen(l2.Position);
                    var pen = conn is LocalNodeConnection lc
                        ? (lc.ConnectionState == ConnectionState.Ready ? LocalReadyLinePen : LocalConnectingLinePen)
                        : RemoteLinePen;

                    context.DrawLine(pen, p1, p2);

                    if (conn is LocalNodeConnection localConn && localConn.Latency > 0) {
                        var mid = new Point((p1.X + p2.X) / 2.0, (p1.Y + p2.Y) / 2.0 - 10);
                        var latText = new FormattedText(
                            $"{localConn.Latency:F0} ms",
                            CultureInfo.CurrentCulture,
                            FlowDirection.LeftToRight,
                            Typeface.Default,
                            10,
                            TextMutedBrush);
                        context.DrawText(latText, mid);
                    }
                }

                // 4. Node cards
                foreach (var layout in netNodes) {
                    DrawNodeCard(context, layout);
                }
            }
        }
    }

    private void DrawNodeCard(DrawingContext context, NodeLayout layout)
    {
        var center = WorldToScreen(layout.Position);
        var w = NodeCardWidth * zoom;
        var h = NodeCardHeight * zoom;
        var rect = new Rect(center.X - w / 2.0, center.Y - h / 2.0, w, h);

        var isSelected = SelectedNode == layout.Node;
        var isHovered = hoveredNode == layout.Node;
        var fill = isSelected ? SelectedCardBrush : (layout.Node.IsMe ? LocalNodeCardBrush : NodeCardBrush);
        var border = isSelected ? SelectedBorderPen : (isHovered ? HoveredBorderPen : NodeBorderPen);

        context.DrawRectangle(fill, border, rect, 9, 9);

        var badgeRadius = Math.Max(4.0, 5.0 * zoom);
        var badgeBrush = layout.Node.Verified ? VerifiedBadgeBrush : UnverifiedBadgeBrush;
        context.DrawEllipse(badgeBrush, null, new Point(rect.X + 14 * zoom, rect.Y + 18 * zoom), badgeRadius, badgeRadius);

        var title = layout.Node.IsMe ? $"{layout.Node.NickName} (You)" : layout.Node.NickName;
        if (title.Length > 18) {
            title = title[..17] + "…";
        }
        var titleText = new FormattedText(
            title,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            Math.Max(9, 12 * zoom),
            TextPrimaryBrush);
        context.DrawText(titleText, new Point(rect.X + 24 * zoom, rect.Y + 10 * zoom));

        var sub = layout.Node.Files > 0
            ? $"{layout.Node.Files} files"
            : $"{layout.Node.NodeID[..8]}…";
        var subText = new FormattedText(
            sub,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            Math.Max(8, 10 * zoom),
            TextMutedBrush);
        context.DrawText(subText, new Point(rect.X + 12 * zoom, rect.Y + 32 * zoom));
    }

    private void DrawBackgroundGrid(DrawingContext context)
    {
        var step = Math.Max(16.0, 32.0 * zoom);
        var pen = new Pen(GridBrush, 1.0);
        var startX = panOffset.X % step;
        var startY = panOffset.Y % step;
        for (var x = startX; x < Bounds.Width; x += step) {
            context.DrawLine(pen, new Point(x, 0), new Point(x, Bounds.Height));
        }
        for (var y = startY; y < Bounds.Height; y += step) {
            context.DrawLine(pen, new Point(0, y), new Point(Bounds.Width, y));
        }
    }

    private void DrawCenteredHint(DrawingContext context, string message)
    {
        var text = new FormattedText(
            message,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            14,
            TextMutedBrush);
        context.DrawText(text, new Point(
            Math.Max(12, (Bounds.Width - text.Width) / 2.0),
            Math.Max(12, (Bounds.Height - text.Height) / 2.0)));
    }

    private NodeLayout? HitTestNode(Point screenPos)
    {
        var world = ScreenToWorld(screenPos);
        lock (layoutLock) {
            foreach (var layout in nodeLayouts.Values.Reverse()) {
                var rect = new Rect(
                    layout.Position.X - NodeCardWidth / 2.0,
                    layout.Position.Y - NodeCardHeight / 2.0,
                    NodeCardWidth,
                    NodeCardHeight);
                if (rect.Contains(world)) {
                    return layout;
                }
            }
        }
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pos = e.GetPosition(this);
        lastPointerPos = pos;

        var hit = HitTestNode(pos);
        if (hit != null) {
            SelectedNode = hit.Node;
            NodeSelected?.Invoke(hit.Node);

            if (e.ClickCount >= 2) {
                NodeDoubleClicked?.Invoke(hit.Node);
            } else {
                draggedNode = hit;
            }
        } else {
            isPanning = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var delta = pos - lastPointerPos;
        lastPointerPos = pos;

        if (draggedNode != null) {
            draggedNode.Position = new Point(
                draggedNode.Position.X + delta.X / zoom,
                draggedNode.Position.Y + delta.Y / zoom);
            InvalidateVisual();
        } else if (isPanning) {
            panOffset = new Point(panOffset.X + delta.X, panOffset.Y + delta.Y);
            InvalidateVisual();
        } else {
            var hit = HitTestNode(pos)?.Node;
            if (hit != hoveredNode) {
                hoveredNode = hit;
                InvalidateVisual();
            }
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        draggedNode = null;
        isPanning = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var pos = e.GetPosition(this);
        var oldWorld = ScreenToWorld(pos);
        var factor = e.Delta.Y > 0 ? 1.12 : 0.89;
        zoom = Math.Clamp(zoom * factor, 0.35, 3.0);
        panOffset = new Point(pos.X - oldWorld.X * zoom, pos.Y - oldWorld.Y * zoom);
        InvalidateVisual();
        e.Handled = true;
    }
}
