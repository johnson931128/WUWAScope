using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using WUWAScope.App.ViewModels;

namespace WUWAScope.App.Controls;

/// <summary>
/// White, thin-outline Task Scheduling topology for live Docker runs. Links
/// show the configured connections only; no traffic or outcome is inferred.
/// </summary>
public sealed class TeachingTopologyDiagram : Control
{
    private const double PadX = 12;
    private const double ClientY = 4;
    private const double CoordinatorY = 100;
    private const double WorkerTop = 198;
    private const double ClientHeight = 72;
    private const double CoordinatorHeight = 72;
    private const double WorkerHeight = 76;
    private const double TotalHeight = 278;

    private static readonly IBrush InkBrush = LiveBrushes.Ink;
    private static readonly IBrush WhiteBrush = Brushes.White;
    private static readonly IBrush SelectedFill = new SolidColorBrush(Color.Parse("#F7FAFF"));
    private static readonly IPen BoxPen = new Pen(InkBrush, 1.5, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    private static readonly IPen SelectedPen = new Pen(LiveBrushes.ActiveBrush, 2.4, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    private static readonly IPen LinkPen = new Pen(InkBrush, 1.4, lineJoin: PenLineJoin.Miter, lineCap: PenLineCap.Round);
    private static readonly IPen DividerPen = new Pen(new SolidColorBrush(Color.Parse("#DDE2E9")), 1);
    private static readonly IPen FocusPen = new Pen(LiveBrushes.ActiveBrush, 1.5);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    private readonly Dictionary<string, Rect> _hitRects = [];
    private string? _hoveredId;

    public static readonly StyledProperty<IReadOnlyList<LiveNodeView>?> NodesProperty =
        AvaloniaProperty.Register<TeachingTopologyDiagram, IReadOnlyList<LiveNodeView>?>(nameof(Nodes));

    public static readonly StyledProperty<string?> SelectedNodeIdProperty =
        AvaloniaProperty.Register<TeachingTopologyDiagram, string?>(nameof(SelectedNodeId));

    static TeachingTopologyDiagram()
    {
        AffectsRender<TeachingTopologyDiagram>(NodesProperty, SelectedNodeIdProperty);
    }

    public TeachingTopologyDiagram()
    {
        Focusable = true;
    }

    public IReadOnlyList<LiveNodeView>? Nodes
    {
        get => GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    public string? SelectedNodeId
    {
        get => GetValue(SelectedNodeIdProperty);
        set => SetValue(SelectedNodeIdProperty, value);
    }

    public event Action<string>? NodeSelected;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 620 : Math.Max(0, availableSize.Width);
        return new Size(width, TotalHeight);
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        _hitRects.Clear();
        var nodes = Nodes;
        if (nodes is null || nodes.Count == 0) return;
        var width = Bounds.Width;
        if (width <= 1) return;

        var y0 = Math.Max(0, (Bounds.Height - TotalHeight) / 2);
        var available = Math.Max(260, width - PadX * 2);
        var client = nodes.FirstOrDefault(n => n.Id == "client");
        var coordinator = nodes.FirstOrDefault(n => n.Id == "coordinator");
        var workers = nodes.Where(n => n.IsWorker).ToList();

        var clientWidth = Math.Min(172, available);
        var coordinatorWidth = Math.Min(188, available);
        Rect? clientRect = client is null
            ? null
            : new Rect((width - clientWidth) / 2, y0 + ClientY, clientWidth, ClientHeight);
        Rect? coordinatorRect = coordinator is null
            ? null
            : new Rect((width - coordinatorWidth) / 2, y0 + CoordinatorY, coordinatorWidth, CoordinatorHeight);

        var workerRects = new List<(LiveNodeView Node, Rect Rect)>();
        if (workers.Count > 0)
        {
            var gap = workers.Count >= 5 ? 8.0 : 12.0;
            var workerWidth = Math.Min(150, Math.Max(74, (available - gap * (workers.Count - 1)) / workers.Count));
            var total = workerWidth * workers.Count + gap * (workers.Count - 1);
            var left = (width - total) / 2;
            for (var i = 0; i < workers.Count; i++)
            {
                workerRects.Add((workers[i],
                    new Rect(left + i * (workerWidth + gap), y0 + WorkerTop, workerWidth, WorkerHeight)));
            }
        }

        if (clientRect is { } cr && coordinatorRect is { } co)
        {
            ctx.DrawLine(LinkPen, new Point(cr.Center.X, cr.Bottom), new Point(co.Center.X, co.Top));
        }

        if (coordinatorRect is { } root && workerRects.Count > 0)
        {
            var branchY = root.Bottom + (workerRects[0].Rect.Top - root.Bottom) / 2;
            var branchXs = workerRects.Select(w => w.Rect.Center.X).Append(root.Center.X).ToArray();
            ctx.DrawLine(LinkPen, new Point(branchXs.Min(), branchY), new Point(branchXs.Max(), branchY));
            ctx.DrawLine(LinkPen, new Point(root.Center.X, root.Bottom), new Point(root.Center.X, branchY));
            foreach (var (_, rect) in workerRects)
            {
                ctx.DrawLine(LinkPen, new Point(rect.Center.X, branchY), new Point(rect.Center.X, rect.Top));
            }
        }

        if (client is not null && clientRect is { } clientBox)
        {
            _hitRects[client.Id] = clientBox;
            DrawNode(ctx, client, clientBox, client.Id == SelectedNodeId);
        }

        if (coordinator is not null && coordinatorRect is { } coordinatorBox)
        {
            _hitRects[coordinator.Id] = coordinatorBox;
            DrawNode(ctx, coordinator, coordinatorBox, coordinator.Id == SelectedNodeId);
        }

        foreach (var (node, rect) in workerRects)
        {
            _hitRects[node.Id] = rect;
            DrawNode(ctx, node, rect, node.Id == SelectedNodeId);
        }

        if (IsFocused)
        {
            ctx.DrawRectangle(null, FocusPen, new Rect(1, 1, width - 2, Math.Max(1, Bounds.Height - 2)), 3, 3);
        }
    }

    private static void DrawNode(DrawingContext ctx, LiveNodeView node, Rect rect, bool selected)
    {
        ctx.DrawRectangle(selected ? SelectedFill : WhiteBrush, selected ? SelectedPen : BoxPen, rect);
        var innerWidth = Math.Max(24, rect.Width - 12);
        var titleSize = rect.Width < 108 ? 11.0 : 12.0;
        var title = FitText(node.Title, titleSize, FontWeight.SemiBold, InkBrush, innerWidth);
        ctx.DrawText(title, new Point(rect.Center.X - title.Width / 2, rect.Top + 4));

        var dividerY = rect.Top + 4 + title.Height + 2;
        ctx.DrawLine(DividerPen, new Point(rect.Left + 6, dividerY), new Point(rect.Right - 6, dividerY));

        var statusTop = dividerY + 3;
        var slot = (rect.Bottom - 3 - statusTop) / 3.0;
        var statusSize = rect.Width < 108 ? 9.5 : 10.5;
        DrawStatusLine(ctx, node.ContainerLine, node.ContainerTone, rect, statusTop, slot, statusSize, innerWidth);
        DrawStatusLine(ctx, node.SecondLine, node.SecondTone, rect, statusTop + slot, slot, statusSize, innerWidth);
        DrawStatusLine(ctx, node.ThirdLine, node.ThirdTone, rect, statusTop + slot * 2, slot, statusSize, innerWidth);
    }

    private static void DrawStatusLine(
        DrawingContext ctx,
        string text,
        LiveTone tone,
        Rect rect,
        double slotTop,
        double slotHeight,
        double fontSize,
        double maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return;
        var formatted = FitText(text, fontSize, FontWeight.Normal, LiveBrushes.For(tone), maxWidth);
        var y = slotTop + (slotHeight - formatted.Height) / 2;
        ctx.DrawText(formatted, new Point(rect.Center.X - formatted.Width / 2, y));
    }

    private static FormattedText FitText(string text, double fontSize, FontWeight weight, IBrush brush, double maxWidth)
    {
        var typeface = new Typeface("Inter, Segoe UI, Arial", FontStyle.Normal, weight);
        FormattedText Make(double size) => new(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            brush);

        var size = fontSize;
        var formatted = Make(size);
        while (formatted.Width > maxWidth && size > 8.0)
        {
            size = Math.Max(8.0, size - 0.5);
            formatted = Make(size);
        }

        if (formatted.Width <= maxWidth) return formatted;
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            brush)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        var hit = _hitRects.FirstOrDefault(pair => pair.Value.Contains(point)).Key;
        if (hit == _hoveredId) return;
        _hoveredId = hit;
        Cursor = hit is null ? ArrowCursor : HandCursor;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoveredId = null;
        Cursor = ArrowCursor;
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(this);
        foreach (var (id, rect) in _hitRects)
        {
            if (!rect.Contains(point)) continue;
            Focus();
            NodeSelected?.Invoke(id);
            e.Handled = true;
            return;
        }

        Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var nodes = Nodes;
        if (nodes is null || nodes.Count == 0) return;
        var index = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Id == SelectedNodeId) index = i;
        }

        if (e.Key is Key.Right or Key.Down) index = index < 0 ? 0 : (index + 1) % nodes.Count;
        else if (e.Key is Key.Left or Key.Up) index = index < 0 ? nodes.Count - 1 : (index - 1 + nodes.Count) % nodes.Count;
        else if (e.Key == Key.Home) index = 0;
        else if (e.Key == Key.End) index = nodes.Count - 1;
        else return;

        NodeSelected?.Invoke(nodes[index].Id);
        e.Handled = true;
    }
}
