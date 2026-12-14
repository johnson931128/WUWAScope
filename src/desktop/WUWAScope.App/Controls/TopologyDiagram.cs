using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Controls;

/// <summary>
/// Flat, top-down drawing of a simulated cluster. Nodes are plain outlined
/// rectangles on a white background. Template layouts take precedence over
/// the compacted coordinates supplied by the simulation.
/// </summary>
public sealed partial class TopologyDiagram : Control
{
    private const string TaskSchedulingScenarioId = "task-scheduling";
    private const string ZooKeeperScenarioId = "zookeeper-coordination";
    private const double DragThresholdPx = 6.0;
    private const double MinZoom = 0.25;
    private const double MaxZoom = 2.2;
    private const double GridScaleX = 210.0;
    private const double GridScaleY = 158.0;
    private const double LayoutGapX = 30.0;
    private const double LayoutGapY = 24.0;

    private static readonly Color InkColor = Color.Parse("#1A1A1A");
    private static readonly Color MutedInkColor = Color.Parse("#5F6368");
    private static readonly Color SelectionBlue = Color.Parse("#2563EB");
    private static readonly Color FailureRed = Color.Parse("#C23B3B");
    private static readonly Color EventGreen = Color.Parse("#2F8F5B");
    private static readonly Color WarningAmber = Color.Parse("#B7791F");
    private static readonly Color HeartbeatGray = Color.Parse("#8A8A8A");

    private static readonly IBrush InkBrush = new SolidColorBrush(InkColor);
    private static readonly IBrush MutedInkBrush = new SolidColorBrush(MutedInkColor);
    private static readonly IBrush WhiteBrush = Brushes.White;
    private static readonly IBrush SelectionBrush = new SolidColorBrush(SelectionBlue);
    private static readonly IBrush FailureBrush = new SolidColorBrush(FailureRed);
    private static readonly IBrush EventBrush = new SolidColorBrush(EventGreen);
    private static readonly IBrush WarningBrush = new SolidColorBrush(WarningAmber);
    private static readonly IBrush HeartbeatBrush = new SolidColorBrush(HeartbeatGray);

    private static readonly IPen BoxPen = new Pen(InkBrush, 1.6, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    private static readonly IPen HoverPen = new Pen(InkBrush, 1.9, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    private static readonly IPen SelectedPen = new Pen(SelectionBrush, 2.5, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    private static readonly IPen FailedPen = new Pen(FailureBrush, 2.1, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    private static readonly IPen EventPen = new Pen(EventBrush, 2.2, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    private static readonly IPen LinkPen = new Pen(InkBrush, 1.4, lineJoin: PenLineJoin.Miter, lineCap: PenLineCap.Round);
    private static readonly IPen ActiveLinkPen = new Pen(InkBrush, 1.8, lineJoin: PenLineJoin.Miter, lineCap: PenLineCap.Round);
    private static readonly IPen HighlightLinkPen = new Pen(EventBrush, 2.2, lineJoin: PenLineJoin.Miter, lineCap: PenLineCap.Round);
    private static readonly IPen HeartbeatPen = new Pen(
        HeartbeatBrush,
        1.4,
        dashStyle: new DashStyle([5, 4], 0),
        lineJoin: PenLineJoin.Miter,
        lineCap: PenLineCap.Round);
    private static readonly IPen PacketOutlinePen = new Pen(InkBrush, 0.9);

    private readonly List<HitTarget> _hitTargets = [];
    private readonly Dictionary<string, Point> _nodeDragOffsets = [];
    private readonly Dictionary<string, Point> _moduleDragOffsets = [];

    private Dictionary<string, Rect> _nodeRects = new();
    private Dictionary<string, Rect> _moduleRects = new();
    private string? _layoutSignature;

    private double _zoom = 1.0;
    private Point _panOffset = new(0, 0);
    private bool _hasAutoFit;

    private bool _isPanning;
    private Point _panStartScreen;
    private Point _panStartOffset;

    private HitTarget? _pressedTarget;
    private Point _pressStartScreen;
    private Point _dragItemInitialOffset;
    private bool _isDraggingItem;

    private string? _hoveredId;
    private DateTime _lastClickTime;
    private string? _lastClickedId;
    private string? _lastActiveNodeId;
    private string? _lastScenarioId;

    public static readonly StyledProperty<SimulationState?> SimulationStateProperty =
        AvaloniaProperty.Register<TopologyDiagram, SimulationState?>(nameof(SimulationState));

    public static readonly StyledProperty<double> VisualTimeMsProperty =
        AvaloniaProperty.Register<TopologyDiagram, double>(nameof(VisualTimeMs));

    public static readonly StyledProperty<NodeState?> ActiveNodeProperty =
        AvaloniaProperty.Register<TopologyDiagram, NodeState?>(nameof(ActiveNode));

    public static readonly StyledProperty<string?> SelectedNodeIdProperty =
        AvaloniaProperty.Register<TopologyDiagram, string?>(nameof(SelectedNodeId));

    public static readonly StyledProperty<string?> SelectedModuleIdProperty =
        AvaloniaProperty.Register<TopologyDiagram, string?>(nameof(SelectedModuleId));

    public static readonly StyledProperty<EventRecord?> HighlightedEventProperty =
        AvaloniaProperty.Register<TopologyDiagram, EventRecord?>(nameof(HighlightedEvent));

    public static readonly StyledProperty<string> ZoomLabelProperty =
        AvaloniaProperty.Register<TopologyDiagram, string>(nameof(ZoomLabel), "100%");

    /// <summary>Worker numbers proposed by the current draft, in display order.</summary>
    public static readonly StyledProperty<IReadOnlyList<int>?> DraftWorkerNumbersProperty =
        AvaloniaProperty.Register<TopologyDiagram, IReadOnlyList<int>?>(nameof(DraftWorkerNumbers));

    /// <summary>Worker numbers that belong to the run currently drawn on the canvas.</summary>
    public static readonly StyledProperty<IReadOnlyList<int>?> AppliedWorkerNumbersProperty =
        AvaloniaProperty.Register<TopologyDiagram, IReadOnlyList<int>?>(nameof(AppliedWorkerNumbers));

    /// <summary>World-space centres chosen for workers, including pending draft additions.</summary>
    public static readonly StyledProperty<IReadOnlyDictionary<int, Point>?> WorkerPositionsProperty =
        AvaloniaProperty.Register<TopologyDiagram, IReadOnlyDictionary<int, Point>?>(nameof(WorkerPositions));

    /// <summary>True while another worker may be added to the draft.</summary>
    public static readonly StyledProperty<bool> CanAddWorkerProperty =
        AvaloniaProperty.Register<TopologyDiagram, bool>(nameof(CanAddWorker));

    static TopologyDiagram()
    {
        AffectsRender<TopologyDiagram>(
            SimulationStateProperty,
            VisualTimeMsProperty,
            ActiveNodeProperty,
            SelectedNodeIdProperty,
            SelectedModuleIdProperty,
            HighlightedEventProperty,
            DraftWorkerNumbersProperty,
            DisconnectedWorkersProperty,
            AppliedWorkerNumbersProperty,
            WorkerPositionsProperty,
            FixedPositionsProperty,
            CanAddWorkerProperty);
    }

    public TopologyDiagram()
    {
        ClipToBounds = true;
        Focusable = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDiagramDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDiagramDragLeave);
        AddHandler(DragDrop.DropEvent, OnDiagramDrop);
    }

    public SimulationState? SimulationState
    {
        get => GetValue(SimulationStateProperty);
        set => SetValue(SimulationStateProperty, value);
    }

    public double VisualTimeMs
    {
        get => GetValue(VisualTimeMsProperty);
        set => SetValue(VisualTimeMsProperty, value);
    }

    public NodeState? ActiveNode
    {
        get => GetValue(ActiveNodeProperty);
        set => SetValue(ActiveNodeProperty, value);
    }

    public string? SelectedNodeId
    {
        get => GetValue(SelectedNodeIdProperty);
        set => SetValue(SelectedNodeIdProperty, value);
    }

    public string? SelectedModuleId
    {
        get => GetValue(SelectedModuleIdProperty);
        set => SetValue(SelectedModuleIdProperty, value);
    }

    public EventRecord? HighlightedEvent
    {
        get => GetValue(HighlightedEventProperty);
        set => SetValue(HighlightedEventProperty, value);
    }

    public string ZoomLabel
    {
        get => GetValue(ZoomLabelProperty);
        private set => SetValue(ZoomLabelProperty, value);
    }

    public IReadOnlyList<int>? DraftWorkerNumbers
    {
        get => GetValue(DraftWorkerNumbersProperty);
        set => SetValue(DraftWorkerNumbersProperty, value);
    }

    public IReadOnlyList<int>? AppliedWorkerNumbers
    {
        get => GetValue(AppliedWorkerNumbersProperty);
        set => SetValue(AppliedWorkerNumbersProperty, value);
    }

    public IReadOnlyDictionary<int, Point>? WorkerPositions
    {
        get => GetValue(WorkerPositionsProperty);
        set => SetValue(WorkerPositionsProperty, value);
    }

    public bool CanAddWorker
    {
        get => GetValue(CanAddWorkerProperty);
        set => SetValue(CanAddWorkerProperty, value);
    }

    public event Action<string?>? NodeSelected;
    public event Action<string>? NodeDoubleClicked;
    public event Action<string?>? ModuleSelected;

    /// <summary>
    /// A worker tile was dropped on the drawing. The returned number, when present, is the
    /// worker that the host added so the diagram can keep it selected as a draft.
    /// </summary>
    public event Func<double, double, int?>? WorkerDropRequested;

    /// <summary>A draft worker should be removed or the selected applied worker deferred.</summary>
    public event Action<int>? WorkerRemoveRequested;

    /// <summary>A worker was dragged to a new world-space centre.</summary>
    public event Action<int, double, double>? WorkerMoveRequested;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SimulationStateProperty)
        {
            var nextScenario = SimulationState?.ScenarioId;
            if (nextScenario is not null && nextScenario != _lastScenarioId)
            {
                _lastScenarioId = nextScenario;
                _openObjects.Clear();
                _linkSource = null;
                _hoveredId = null;
                _nodeDragOffsets.Clear();
                _moduleDragOffsets.Clear();
                _autoDraftPositions.Clear();
                _selectedDraftNumber = null;
                _dropPreviewCenter = null;
                _layoutSignature = null;
                FitToView();
            }
        }
        else if (change.Property == ActiveNodeProperty)
        {
            var nextId = ActiveNode?.Id;
            if (nextId != _lastActiveNodeId)
            {
                _lastActiveNodeId = nextId;
                _hoveredId = null;
                _selectedDraftNumber = null;
                _dropPreviewCenter = null;
                FitToView();
            }
        }
        else if (change.Property == DraftWorkerNumbersProperty)
        {
            PruneAutoDraftPositions();
            // Keep a clicked tile's automatic placement visible without moving a drop under the pointer.
            if (ActiveNode is null && SimulationState?.ScenarioId == TaskSchedulingScenarioId &&
                _dropPreviewCenter is null)
            {
                FitToView();
            }
        }
        else if (change.Property == CanAddWorkerProperty && !CanAddWorker)
        {
            _dropPreviewCenter = null;
        }
        else if (change.Property == BoundsProperty && Bounds.Width > 100 && Bounds.Height > 100)
        {
            FitToView();
        }
    }

    public void ZoomIn()
    {
        SetZoom(Math.Clamp(_zoom * 1.15, MinZoom, MaxZoom), new Point(Bounds.Width / 2, Bounds.Height / 2));
    }

    public void ZoomOut()
    {
        SetZoom(Math.Clamp(_zoom / 1.15, MinZoom, MaxZoom), new Point(Bounds.Width / 2, Bounds.Height / 2));
    }

    public void ResetCustomLayout()
    {
        _nodeDragOffsets.Clear();
        _moduleDragOffsets.Clear();
        _autoDraftPositions.Clear();
        _selectedDraftNumber = null;
        _dropPreviewCenter = null;
        _hoveredId = null;
        _layoutSignature = null;
        FitToView();
    }

    public void FitToView()
    {
        if (Bounds.Width <= 40 || Bounds.Height <= 40)
        {
            return;
        }

        EnsureLayout();
        var contentBounds = ComputeContentBounds();

        if (contentBounds is null || contentBounds.Value.Width <= 1 || contentBounds.Value.Height <= 1)
        {
            _zoom = 1.0;
            _panOffset = new Point(Bounds.Width / 2, Bounds.Height / 2);
            _hasAutoFit = true;
            ZoomLabel = "100%";
            InvalidateVisual();
            return;
        }

        const double paddingX = 28;
        var paddingY = SimulationState?.ScenarioId == TaskSchedulingScenarioId ? 50 : 28;
        var availableWidth = Math.Max(80, Bounds.Width - paddingX * 2);
        var availableHeight = Math.Max(80, Bounds.Height - paddingY * 2);
        var content = contentBounds.Value;

        var scale = Math.Min(availableWidth / content.Width, availableHeight / content.Height);
        _zoom = Math.Clamp(scale, MinZoom, 1.6);

        _panOffset = new Point(
            Bounds.Width / 2 - content.Center.X * _zoom,
            Bounds.Height / 2 - content.Center.Y * _zoom);

        _hasAutoFit = true;
        ZoomLabel = $"{Math.Round(_zoom * 100)}%";
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _hitTargets.Clear();

        context.FillRectangle(WhiteBrush, new Rect(0, 0, Bounds.Width, Bounds.Height));

        if (SimulationState is null)
        {
            return;
        }

        EnsureLayout();

        if (!_hasAutoFit && Bounds.Width > 40 && Bounds.Height > 40)
        {
            FitToView();
        }

        using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_panOffset.X, _panOffset.Y)))
        {
            if (ActiveNode is { } activeNode)
            {
                RenderModuleView(context, activeNode);
            }
            else
            {
                RenderClusterView(context, SimulationState);
            }
        }
    }

    private void EnsureLayout()
    {
        var state = SimulationState;
        if (state is null)
        {
            _nodeRects.Clear();
            _moduleRects.Clear();
            _draftRects.Clear();
            _layoutSignature = null;
            return;
        }

        var activeNode = ActiveNode;
        var signature = activeNode is not null
            ? $"modules|{state.ScenarioId}|{activeNode.Id}|{string.Join(",", activeNode.Modules.Select(m => m.Id).OrderBy(id => id, StringComparer.Ordinal))}"
            : $"cluster|{state.ScenarioId}|{string.Join(",", state.Nodes.Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal))}{BuildDraftLayoutSignature(state)}";

        if (signature == _layoutSignature)
        {
            return;
        }

        _layoutSignature = signature;

        if (activeNode is not null)
        {
            _moduleRects = BuildModuleLayout(activeNode.Modules);
            _nodeRects.Clear();
            _draftRects.Clear();
        }
        else
        {
            _nodeRects = BuildClusterLayout(state);
            ExpandObjects(state);
            _moduleRects.Clear();
            _draftRects = BuildDraftWorkerLayout(state);
        }
    }

    private Dictionary<string, Rect> BuildClusterLayout(SimulationState state)
    {
        if (state.ScenarioId == TaskSchedulingScenarioId && TryBuildTaskSchedulingLayout(state.Nodes, out var taskLayout))
        {
            return taskLayout;
        }

        if (state.ScenarioId == ZooKeeperScenarioId)
        {
            return BuildZooKeeperLayout(state.Nodes);
        }
        return BuildGenericLayout(state.Nodes);
    }

    private static bool TryBuildTaskSchedulingLayout(IReadOnlyList<NodeState> nodes, out Dictionary<string, Rect> layout)
    {
        var client = nodes.FirstOrDefault(n => n.Role == NodeRole.Client);
        var coordinator = nodes.FirstOrDefault(n => n.Role == NodeRole.Coordinator);
        var workers = nodes
            .Where(n => n.Role == NodeRole.Worker)
            .OrderBy(GetWorkerNumber)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .ToList();

        layout = new Dictionary<string, Rect>();
        if (client is null || coordinator is null || workers.Count == 0)
        {
            return false;
        }

        layout[client.Id] = new Rect(-80, -176, 160, 76);
        layout[coordinator.Id] = new Rect(-88, -30, 176, 84);

        var workerPitch = workers.Count switch { 2 => 232, 3 => 174, 4 => 150, _ => 122 };
        var workerWidth = GetTaskWorkerWidth(workers.Count);
        const double workerHeight = DraftWorkerHeight;
        const double workerTop = 150;

        for (var i = 0; i < workers.Count; i++)
        {
            var centerX = (i - (workers.Count - 1) / 2.0) * workerPitch;
            layout[workers[i].Id] = new Rect(centerX - workerWidth / 2, workerTop, workerWidth, workerHeight);
        }

        return true;
    }

    private static int GetWorkerNumber(NodeState node)
    {
        var fromName = GetTrailingNumber(node.Name);
        if (fromName > 0)
        {
            return fromName;
        }

        var fromId = GetTrailingNumber(node.Id);
        return fromId > 0 ? fromId : int.MaxValue;
    }

    private static int? GetWorkerNumberOrNull(NodeState node)
    {
        var number = GetWorkerNumber(node);
        return number == int.MaxValue ? null : number;
    }

    private static int GetTrailingNumber(string value)
    {
        var start = value.Length;
        while (start > 0 && char.IsDigit(value[start - 1]))
        {
            start--;
        }

        return start < value.Length && int.TryParse(value.AsSpan(start), out var number)
            ? number
            : -1;
    }

    // Use the original spacing for nearby objects, but don't let sparse engine
    // coordinates force Fit to shrink the labels to a fraction of their size.
    private static double CompactPitch(IEnumerable<double> coordinates, double pitch, double span)
    {
        var values = coordinates.ToArray();
        if (values.Length < 2) return pitch;
        var extent = values.Max() - values.Min();
        return extent > 0 ? Math.Min(pitch, span / extent) : pitch;
    }

    private static Dictionary<string, Rect> BuildGenericLayout(IReadOnlyList<NodeState> nodes)
    {
        var pitchX = CompactPitch(nodes.Select(n => n.GridX), GridScaleX, 450);
        var pitchY = CompactPitch(nodes.Select(n => n.GridY), GridScaleY, 440);
        var rects = new List<Rect>(nodes.Count);
        foreach (var node in nodes)
        {
            var size = GetNodeSize(node.Role);
            rects.Add(new Rect(
                node.GridX * pitchX - size.Width / 2,
                node.GridY * pitchY - size.Height / 2,
                size.Width,
                size.Height));
        }

        // Align near-neighbours so small differences in engine coordinates
        // don't turn straight connections into three-segment doglegs.
        foreach (var axis in new[] { Orientation.Horizontal, Orientation.Vertical })
        {
            var horizontal = axis == Orientation.Horizontal;
            double Center(int i) => horizontal ? rects[i].Center.X : rects[i].Center.Y;
            var sorted = Enumerable.Range(0, rects.Count).OrderBy(Center).ToArray();
            for (var first = 0; first < sorted.Length;)
            {
                var end = first + 1;
                while (end < sorted.Length && Center(sorted[end]) - Center(sorted[first]) < 32) end++;
                var middle = (Center(sorted[first]) + Center(sorted[end - 1])) / 2;
                for (; first < end; first++)
                {
                    var i = sorted[first];
                    var delta = middle - Center(i);
                    rects[i] = horizontal ? Offset(rects[i], delta, 0) : Offset(rects[i], 0, delta);
                }
            }
        }
        var separated = SeparateBoxes(rects, LayoutGapX, LayoutGapY);
        var layout = new Dictionary<string, Rect>(nodes.Count);
        for (var i = 0; i < nodes.Count; i++)
        {
            layout[nodes[i].Id] = separated[i];
        }

        return layout;
    }

    private static Dictionary<string, Rect> BuildModuleLayout(IReadOnlyList<ModuleState> modules)
    {
        var pitchX = CompactPitch(modules.Select(m => m.GridX), GridScaleX, 440);
        var pitchY = CompactPitch(modules.Select(m => m.GridY), GridScaleY, 420);
        var rects = new List<Rect>(modules.Count);
        foreach (var module in modules)
        {
            const double width = 176;
            const double height = 62;
            rects.Add(new Rect(
                module.GridX * pitchX - width / 2,
                module.GridY * pitchY - height / 2,
                width,
                height));
        }

        var separated = SeparateBoxes(rects, 28, 22);
        var layout = new Dictionary<string, Rect>(modules.Count);
        for (var i = 0; i < modules.Count; i++)
        {
            layout[modules[i].Id] = separated[i];
        }

        return layout;
    }

    private static Size GetNodeSize(NodeRole role) => role switch
    {
        NodeRole.Client => new Size(170, 68),
        NodeRole.Coordinator => new Size(190, 76),
        _ => new Size(174, 70)
    };

    /// <summary>
    /// Deterministically pushes overlapping rectangles apart. The engine still
    /// supplies the starting positions, so scenarios keep their original shape.
    /// A simple shelf layout is used only if the separation pass cannot settle.
    /// </summary>
    private static List<Rect> SeparateBoxes(IReadOnlyList<Rect> source, double gapX, double gapY)
    {
        var rects = source.ToList();

        for (var pass = 0; pass < 180; pass++)
        {
            var moved = false;

            for (var i = 0; i < rects.Count; i++)
            {
                for (var j = i + 1; j < rects.Count; j++)
                {
                    var a = rects[i];
                    var b = rects[j];
                    var overlapX = (a.Width + b.Width) / 2 + gapX - Math.Abs(a.Center.X - b.Center.X);
                    var overlapY = (a.Height + b.Height) / 2 + gapY - Math.Abs(a.Center.Y - b.Center.Y);

                    if (overlapX <= 0 || overlapY <= 0)
                    {
                        continue;
                    }

                    moved = true;

                    if (overlapX <= overlapY)
                    {
                        var direction = Math.Sign(b.Center.X - a.Center.X);
                        if (direction == 0)
                        {
                            direction = 1;
                        }

                        var shift = overlapX / 2 + 0.1;
                        rects[i] = Offset(a, -direction * shift, 0);
                        rects[j] = Offset(b, direction * shift, 0);
                    }
                    else
                    {
                        var direction = Math.Sign(b.Center.Y - a.Center.Y);
                        if (direction == 0)
                        {
                            direction = 1;
                        }

                        var shift = overlapY / 2 + 0.1;
                        rects[i] = Offset(a, 0, -direction * shift);
                        rects[j] = Offset(b, 0, direction * shift);
                    }
                }
            }

            if (!moved)
            {
                break;
            }
        }

        return HasOverlap(rects, gapX, gapY)
            ? BuildFallbackShelf(rects, gapX, gapY)
            : rects;
    }

    private static bool HasOverlap(IReadOnlyList<Rect> rects, double gapX, double gapY)
    {
        for (var i = 0; i < rects.Count; i++)
        {
            for (var j = i + 1; j < rects.Count; j++)
            {
                var a = rects[i];
                var b = rects[j];
                if ((a.Width + b.Width) / 2 + gapX > Math.Abs(a.Center.X - b.Center.X) &&
                    (a.Height + b.Height) / 2 + gapY > Math.Abs(a.Center.Y - b.Center.Y))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<Rect> BuildFallbackShelf(IReadOnlyList<Rect> rects, double gapX, double gapY)
    {
        var order = Enumerable.Range(0, rects.Count)
            .OrderBy(i => rects[i].Center.Y)
            .ThenBy(i => rects[i].Center.X)
            .ToArray();

        var columns = Math.Min(4, Math.Max(1, (int)Math.Ceiling(Math.Sqrt(rects.Count))));
        var pitchX = rects.Max(r => r.Width) + gapX;
        var pitchY = rects.Max(r => r.Height) + gapY;
        var result = new Rect[rects.Count];

        for (var rank = 0; rank < order.Length; rank++)
        {
            var source = rects[order[rank]];
            var column = rank % columns;
            var row = rank / columns;
            result[order[rank]] = new Rect(
                column * pitchX + (pitchX - source.Width) / 2,
                row * pitchY + (pitchY - source.Height) / 2,
                source.Width,
                source.Height);
        }

        return result.ToList();
    }

    private Rect GetNodeRect(string nodeId)
    {
        if (!_nodeRects.TryGetValue(nodeId, out var rect))
        {
            return default;
        }

        rect = ApplyWorkerPosition(nodeId, rect);
        if (SimulationState?.ScenarioId == TaskSchedulingScenarioId && FixedPositions?.TryGetValue(nodeId, out var center) == true)
            rect = RectFromCenter(center, rect.Width, rect.Height);

        return _nodeDragOffsets.TryGetValue(nodeId, out var offset)
            ? Offset(rect, offset.X, offset.Y)
            : rect;
    }

    private Rect GetModuleRect(string moduleId)
    {
        if (!_moduleRects.TryGetValue(moduleId, out var rect))
        {
            return default;
        }

        return _moduleDragOffsets.TryGetValue(moduleId, out var offset)
            ? Offset(rect, offset.X, offset.Y)
            : rect;
    }

    private Rect? ComputeContentBounds()
    {
        var rects = new List<Rect>();

        if (ActiveNode is { } activeNode)
        {
            foreach (var module in activeNode.Modules)
            {
                if (_moduleRects.ContainsKey(module.Id))
                {
                    rects.Add(GetModuleRect(module.Id));
                }
            }
        }
        else if (SimulationState is { } state)
        {
            foreach (var node in state.Nodes)
            {
                if (_nodeRects.ContainsKey(node.Id))
                {
                    rects.Add(GetNodeRect(node.Id));
                }
            }

            foreach (var number in _draftRects.Keys)
            {
                rects.Add(GetDraftWorkerRect(number));
            }
        }

        if (rects.Count == 0)
        {
            return null;
        }

        var minX = rects.Min(r => r.X);
        var minY = rects.Min(r => r.Y);
        var maxX = rects.Max(r => r.Right);
        var maxY = rects.Max(r => r.Bottom);
        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    private void SetZoom(double newZoom, Point anchorScreen)
    {
        var worldBefore = ScreenToWorld(anchorScreen);
        _zoom = newZoom;
        _panOffset = new Point(
            anchorScreen.X - worldBefore.X * _zoom,
            anchorScreen.Y - worldBefore.Y * _zoom);
        ZoomLabel = $"{Math.Round(_zoom * 100)}%";
        InvalidateVisual();
    }

    private Point ScreenToWorld(Point screen) =>
        new((screen.X - _panOffset.X) / _zoom, (screen.Y - _panOffset.Y) / _zoom);

    private void RenderClusterView(DrawingContext ctx, SimulationState state)
    {
        var routes = new List<(LinkState Link, IReadOnlyList<Point> Route)>();
        var pendingRemovals = state.ScenarioId == TaskSchedulingScenarioId
            ? GetPendingRemovalWorkerNumbers()
            : new HashSet<int>();
        HashSet<string> removalNodeIds = pendingRemovals.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : state.Nodes
                .Where(n => n.Role == NodeRole.Worker && pendingRemovals.Contains(GetWorkerNumber(n)))
                .Select(n => n.Id)
                .ToHashSet(StringComparer.Ordinal);

        foreach (var link in state.Links)
        {
            var route = BuildNodeRoute(link.SourceNodeId, link.TargetNodeId);
            if (route.Count < 2)
            {
                continue;
            }

            if (removalNodeIds.Contains(link.SourceNodeId) || removalNodeIds.Contains(link.TargetNodeId)
                || DisconnectedWorkers.Any(n => link.TargetNodeId == $"worker-{n}"))
            {
                DrawRouteWithPen(ctx, route, DraftRemovalLinkPen);
            }
            else
            {
                var tree = state.ScenarioId == TaskSchedulingScenarioId;
                DrawRoute(ctx, route, !tree && link.IsHeartbeatChannel, link.IsActive, IsHighlightedLink(link), !tree);
                if (UseZooKeeperRoute(link.SourceNodeId, link.TargetNodeId))
                    DrawLinkCaption(ctx, link.Label, route);
            }

            routes.Add((link, route));
        }

        DrawDraftWorkerLinks(ctx, state);

        foreach (var node in state.Nodes)
        {
            if (!_nodeRects.ContainsKey(node.Id))
            {
                continue;
            }

            DrawNode(ctx, node, GetNodeRect(node.Id));
        }

        DrawPendingRemovalMarkers(ctx, state);
        DrawDraftWorkerBoxes(ctx);
        DrawPorts(ctx);

        var renderTimeMs = VisualTimeMs > 0 ? VisualTimeMs : state.SimulatedTimeMs;
        foreach (var (link, route) in routes)
        {
            DrawPackets(ctx, state.InFlightMessages, link, route, renderTimeMs);
        }

        DrawDropPreview(ctx);
    }

    private void RenderModuleView(DrawingContext ctx, NodeState activeNode)
    {
        foreach (var link in activeNode.InternalLinks)
        {
            if (!_moduleRects.ContainsKey(link.SourceModuleId) || !_moduleRects.ContainsKey(link.TargetModuleId))
            {
                continue;
            }

            var route = BuildOrthogonalRoute(GetModuleRect(link.SourceModuleId), GetModuleRect(link.TargetModuleId));
            if (route.Count < 2)
            {
                continue;
            }

            DrawRoute(ctx, route, link.IsDashed, active: false, IsHighlightedModuleLink(link));
        }

        foreach (var module in activeNode.Modules)
        {
            if (!_moduleRects.ContainsKey(module.Id))
            {
                continue;
            }

            DrawModule(ctx, module, GetModuleRect(module.Id));
        }
    }

    private void DrawNode(DrawingContext ctx, NodeState node, Rect rect)
    {
        var selected = node.Id == SelectedNodeId;
        var eventLinked = IsEventNode(node);
        var hovered = node.Id == _hoveredId;
        var pen = selected
            ? SelectedPen
            : node.Health == NodeHealthStatus.Failed
                ? FailedPen
                : eventLinked
                    ? EventPen
                    : hovered
                        ? HoverPen
                        : BoxPen;

        ctx.DrawRectangle(WhiteBrush, pen, rect, 3, 3);

        var nameSize = node.Role == NodeRole.Coordinator ? 14.0 : 13.2;
        DrawObject(ctx, node, rect, nameSize);

        var workerNumber = node.Role == NodeRole.Worker ? GetWorkerNumberOrNull(node) : null;
        _hitTargets.Add(new HitTarget(node.Id, IsModule: false, rect, workerNumber));
    }

    private void DrawModule(DrawingContext ctx, ModuleState module, Rect rect)
    {
        var selected = module.Id == SelectedModuleId;
        var eventLinked = IsEventModule(module.Id);
        var hovered = module.Id == _hoveredId;
        var pen = selected
            ? SelectedPen
            : module.Status == ModuleStatus.Failed
                ? FailedPen
                : eventLinked
                    ? EventPen
                    : hovered
                        ? HoverPen
                        : BoxPen;

        ctx.DrawRectangle(WhiteBrush, pen, rect, 3, 3);
        DrawLabel(ctx, rect, module.Name, FormatModuleStatus(module.Status), 12.4, GetModuleStatusBrush(module.Status));

        _hitTargets.Add(new HitTarget(module.Id, IsModule: true, rect));
    }

    private static void DrawLabel(
        DrawingContext ctx,
        Rect rect,
        string name,
        string status,
        double nameSize,
        IBrush statusBrush)
    {
        var maxWidth = Math.Max(24, rect.Width - 14);
        var nameText = CreateText(name, nameSize, FontWeight.SemiBold, InkBrush, maxWidth);
        var statusText = CreateText(status, Math.Max(8.5, nameSize - 3.0), FontWeight.Normal, statusBrush, maxWidth);
        const double gap = 2.0;

        var totalHeight = nameText.Height + gap + statusText.Height;
        var top = rect.Center.Y - totalHeight / 2;

        ctx.DrawText(nameText, new Point(rect.Center.X - nameText.Width / 2, top));
        ctx.DrawText(statusText, new Point(rect.Center.X - statusText.Width / 2, top + nameText.Height + gap));
    }

    private static FormattedText CreateText(
        string text,
        double fontSize,
        FontWeight weight,
        IBrush brush,
        double maxWidth)
    {
        var typeface = new Typeface("Inter, Segoe UI, Arial", FontStyle.Normal, weight);
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

        return formatted;
    }

    private void DrawRoute(
        DrawingContext ctx,
        IReadOnlyList<Point> route,
        bool dashed,
        bool active,
        bool highlighted,
        bool directional = true)
    {
        var pen = highlighted
            ? HighlightLinkPen
            : dashed
                ? HeartbeatPen
                : active
                    ? ActiveLinkPen
                    : LinkPen;

        for (var i = 1; i < route.Count; i++)
        {
            ctx.DrawLine(pen, route[i - 1], route[i]);
        }

        if (!directional) return;
        var arrowBrush = highlighted ? EventBrush : dashed ? HeartbeatBrush : InkBrush;
        DrawArrowHead(ctx, route[^1], route[^2], arrowBrush);
    }

    private void DrawPackets(
        DrawingContext ctx,
        IReadOnlyList<MessageState> messages,
        LinkState link,
        IReadOnlyList<Point> route,
        double renderTimeMs)
    {
        foreach (var message in messages)
        {
            var forward = IsForwardMessage(message, link);
            var matches = forward ||
                          (message.SourceNodeId == link.TargetNodeId && message.TargetNodeId == link.SourceNodeId);
            if (!matches)
            {
                continue;
            }

            var span = Math.Max(1.0, message.DeliverAtMs - message.SentAtMs);
            var progress = Math.Clamp((renderTimeMs - message.SentAtMs) / span, 0.04, 0.96);
            var travel = forward ? progress : 1.0 - progress;
            var point = PointAlongRoute(route, travel);
            var color = GetMessageColor(message);
            var radius = message.IsDelayed ? 5.2 : 4.4;

            ctx.DrawEllipse(new SolidColorBrush(color), PacketOutlinePen, point, radius, radius);
        }
    }

    private static bool IsForwardMessage(MessageState message, LinkState link) =>
        message.SourceNodeId == link.SourceNodeId && message.TargetNodeId == link.TargetNodeId;

    private static Color GetMessageColor(MessageState message)
    {
        if (message.IsDelayed)
        {
            return WarningAmber;
        }

        return message.Kind switch
        {
            MessageKind.Heartbeat or MessageKind.AppendEntries => HeartbeatGray,
            MessageKind.VoteDenied or MessageKind.TwoPcVoteNo or MessageKind.TwoPcAbort or MessageKind.TamperedBlock => FailureRed,
            _ => SelectionBlue
        };
    }

    private static Point PointAlongRoute(IReadOnlyList<Point> route, double progress)
    {
        if (route.Count == 0)
        {
            return default;
        }

        var totalLength = 0.0;
        for (var i = 1; i < route.Count; i++)
        {
            totalLength += Distance(route[i - 1], route[i]);
        }

        if (totalLength <= 0.001)
        {
            return route[0];
        }

        var target = Math.Clamp(progress, 0, 1) * totalLength;
        var travelled = 0.0;

        for (var i = 1; i < route.Count; i++)
        {
            var segment = Distance(route[i - 1], route[i]);
            if (segment <= 0.001)
            {
                continue;
            }

            if (travelled + segment >= target)
            {
                var local = (target - travelled) / segment;
                return new Point(
                    route[i - 1].X + (route[i].X - route[i - 1].X) * local,
                    route[i - 1].Y + (route[i].Y - route[i - 1].Y) * local);
            }

            travelled += segment;
        }

        return route[^1];
    }

    private static double Distance(Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static void DrawArrowHead(DrawingContext ctx, Point tip, Point previous, IBrush brush)
    {
        var dx = tip.X - previous.X;
        var dy = tip.Y - previous.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1)
        {
            return;
        }

        const double size = 7.5;
        var ux = dx / length;
        var uy = dy / length;
        var baseX = tip.X - ux * size;
        var baseY = tip.Y - uy * size;
        var offsetX = -uy * size * 0.48;
        var offsetY = ux * size * 0.48;

        var geometry = new StreamGeometry();
        using (var figure = geometry.Open())
        {
            figure.BeginFigure(tip, true);
            figure.LineTo(new Point(baseX + offsetX, baseY + offsetY));
            figure.LineTo(new Point(baseX - offsetX, baseY - offsetY));
            figure.EndFigure(true);
        }

        ctx.DrawGeometry(brush, null, geometry);
    }

    private IReadOnlyList<Point> BuildNodeRoute(string sourceNodeId, string targetNodeId)
    {
        if (!_nodeRects.ContainsKey(sourceNodeId) || !_nodeRects.ContainsKey(targetNodeId))
        {
            return [];
        }

        var sourceRect = GetNodeRect(sourceNodeId);
        var targetRect = GetNodeRect(targetNodeId);

        if (SimulationState?.ScenarioId == TaskSchedulingScenarioId)
        {
            var source = FindNode(sourceNodeId);
            var target = FindNode(targetNodeId);

            if (source?.Role == NodeRole.Coordinator && target?.Role == NodeRole.Worker)
            {
                return BuildCoordinatorWorkerRoute(sourceRect, targetRect);
            }

            if (source?.Role == NodeRole.Worker && target?.Role == NodeRole.Coordinator)
            {
                return ReverseRoute(BuildCoordinatorWorkerRoute(targetRect, sourceRect));
            }
        }

        if (UseZooKeeperRoute(sourceNodeId, targetNodeId))
        {
            return BuildZooKeeperRoute(sourceRect, targetRect);
        }
        return BuildOrthogonalRoute(sourceRect, targetRect);
    }

    private NodeState? FindNode(string nodeId) =>
        SimulationState?.Nodes.FirstOrDefault(n => n.Id == nodeId);

    private static IReadOnlyList<Point> BuildCoordinatorWorkerRoute(Rect coordinator, Rect worker)
    {
        if (worker.Top <= coordinator.Bottom)
        {
            return BuildOrthogonalRoute(coordinator, worker);
        }

        var branchY = coordinator.Bottom + (worker.Top - coordinator.Bottom) / 2;
        return SimplifyRoute(
        [
            new Point(coordinator.Center.X, coordinator.Bottom),
            new Point(coordinator.Center.X, branchY),
            new Point(worker.Center.X, branchY),
            new Point(worker.Center.X, worker.Top)
        ]);
    }

    private static IReadOnlyList<Point> BuildOrthogonalRoute(Rect source, Rect target)
    {
        var dx = target.Center.X - source.Center.X;
        var dy = target.Center.Y - source.Center.Y;

        var gapX = Math.Abs(dx) - (source.Width + target.Width) / 2;
        var gapY = Math.Abs(dy) - (source.Height + target.Height) / 2;
        if (gapX >= gapY)
        {
            var startX = dx >= 0 ? source.Right : source.Left;
            var endX = dx >= 0 ? target.Left : target.Right;
            var start = new Point(startX, source.Center.Y);
            var end = new Point(endX, target.Center.Y);
            var middleX = (start.X + end.X) / 2;

            return SimplifyRoute(
            [
                start,
                new Point(middleX, start.Y),
                new Point(middleX, end.Y),
                end
            ]);
        }
        else
        {
            var startY = dy >= 0 ? source.Bottom : source.Top;
            var endY = dy >= 0 ? target.Top : target.Bottom;
            var start = new Point(source.Center.X, startY);
            var end = new Point(target.Center.X, endY);
            var middleY = (start.Y + end.Y) / 2;

            return SimplifyRoute(
            [
                start,
                new Point(start.X, middleY),
                new Point(end.X, middleY),
                end
            ]);
        }
    }

    private static IReadOnlyList<Point> ReverseRoute(IReadOnlyList<Point> route)
    {
        var reversed = new Point[route.Count];
        for (var i = 0; i < route.Count; i++)
        {
            reversed[i] = route[route.Count - 1 - i];
        }

        return reversed;
    }

    private static IReadOnlyList<Point> SimplifyRoute(IReadOnlyList<Point> route)
    {
        var points = new List<Point>(route.Count);
        foreach (var point in route)
        {
            if (points.Count == 0 || Distance(points[^1], point) > 0.5)
            {
                points.Add(point);
            }
        }

        return points;
    }

    private bool IsHighlightedLink(LinkState link)
    {
        if (HighlightedEvent is not { } highlighted)
        {
            return false;
        }

        return (highlighted.SourceNodeId == link.SourceNodeId && highlighted.TargetNodeId == link.TargetNodeId) ||
               (highlighted.SourceNodeId == link.TargetNodeId && highlighted.TargetNodeId == link.SourceNodeId);
    }

    private bool IsHighlightedModuleLink(ModuleLink link) =>
        link.SourceModuleId == SelectedModuleId ||
        link.TargetModuleId == SelectedModuleId ||
        HighlightedEvent?.ModuleId == link.SourceModuleId ||
        HighlightedEvent?.ModuleId == link.TargetModuleId;

    private bool IsEventNode(NodeState node) =>
        HighlightedEvent is { } highlighted &&
        (highlighted.SourceNodeId == node.Id || highlighted.TargetNodeId == node.Id);

    private bool IsEventModule(string moduleId) => HighlightedEvent?.ModuleId == moduleId;

    private string GetNodeStatus(NodeState node)
    {
        if (SimulationState?.ScenarioId == TaskSchedulingScenarioId)
        {
            if (node.Health == NodeHealthStatus.Failed)
            {
                return "Failed";
            }

            if (node.Health == NodeHealthStatus.Suspected)
            {
                return "Suspected";
            }

            if (node.Health == NodeHealthStatus.Recovering)
            {
                return "Recovering";
            }

            if (node.ActiveTaskCount > 0)
            {
                return node.ActiveTaskCount == 1 ? "Running 1 task" : $"Running {node.ActiveTaskCount} tasks";
            }

            return node.Health switch
            {
                NodeHealthStatus.Processing => "Processing",
                NodeHealthStatus.Idle => "Idle",
                _ => "Healthy"
            };
        }

        var summary = node.StatusSummary.Trim();
        return string.IsNullOrWhiteSpace(summary) ? FormatHealth(node.Health) : summary;
    }

    private static IBrush GetNodeStatusBrush(NodeState node) => node.Health switch
    {
        NodeHealthStatus.Failed => FailureBrush,
        NodeHealthStatus.Suspected or NodeHealthStatus.Recovering => WarningBrush,
        NodeHealthStatus.Processing => SelectionBrush,
        _ => MutedInkBrush
    };

    private static IBrush GetModuleStatusBrush(ModuleStatus status) => status switch
    {
        ModuleStatus.Failed => FailureBrush,
        ModuleStatus.Suspected or ModuleStatus.Recovering or ModuleStatus.Queued => WarningBrush,
        ModuleStatus.Processing => SelectionBrush,
        _ => MutedInkBrush
    };

    private static string FormatHealth(NodeHealthStatus health) => health switch
    {
        NodeHealthStatus.Healthy => "Healthy",
        NodeHealthStatus.Processing => "Processing",
        NodeHealthStatus.Suspected => "Suspected",
        NodeHealthStatus.Failed => "Failed",
        NodeHealthStatus.Recovering => "Recovering",
        _ => "Idle"
    };

    private static string FormatModuleStatus(ModuleStatus status) => status switch
    {
        ModuleStatus.Healthy => "Healthy",
        ModuleStatus.Processing => "Processing",
        ModuleStatus.Queued => "Queued",
        ModuleStatus.Suspected => "Suspected",
        ModuleStatus.Failed => "Failed",
        ModuleStatus.Recovering => "Recovering",
        _ => "Idle"
    };

    private static Rect Offset(Rect rect, double dx, double dy) =>
        new(rect.X + dx, rect.Y + dy, rect.Width, rect.Height);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var factor = e.Delta.Y > 0 ? 1.12 : 1 / 1.12;
        var nextZoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        SetZoom(nextZoom, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();

        var screenPos = e.GetPosition(this);
        var worldPos = ScreenToWorld(screenPos);
        var properties = e.GetCurrentPoint(this).Properties;

        if (properties.IsRightButtonPressed)
        {
            var contextHit = HitTest(worldPos);
            if (contextHit?.WorkerNumber is int contextWorker)
            {
                _selectedDraftNumber = contextHit.IsDraftWorker ? contextWorker : null;
                ShowWorkerContextMenu(contextHit);
                InvalidateVisual();
                e.Handled = true;
            }

            return;
        }

        if (properties.IsMiddleButtonPressed)
        {
            BeginPan(e, screenPos);
            return;
        }

        if (!properties.IsLeftButtonPressed)
        {
            return;
        }

        if (BeginObjectGesture(e, worldPos))
        {
            e.Handled = true;
            return;
        }
        var hit = HitTest(worldPos);
        if (hit is not null)
        {
            _pressedTarget = hit;
            _pressStartScreen = screenPos;
            _isDraggingItem = false;
            var dragOffsets = hit.IsModule ? _moduleDragOffsets : _nodeDragOffsets;
            _dragItemInitialOffset = dragOffsets.TryGetValue(hit.Id, out var existing) ? existing : new Point(0, 0);
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else
        {
            BeginPan(e, screenPos);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_linkSource is not null)
        {
            _linkEnd = ScreenToWorld(e.GetPosition(this));
            InvalidateVisual();
            return;
        }
        var screenPos = e.GetPosition(this);

        if (_isPanning)
        {
            var delta = screenPos - _panStartScreen;
            _panOffset = new Point(_panStartOffset.X + delta.X, _panStartOffset.Y + delta.Y);
            InvalidateVisual();
            return;
        }

        if (_pressedTarget is not null)
        {
            var screenDelta = screenPos - _pressStartScreen;
            var distance = Math.Sqrt(screenDelta.X * screenDelta.X + screenDelta.Y * screenDelta.Y);
            if (!_isDraggingItem && distance >= DragThresholdPx)
            {
                _isDraggingItem = true;
                Cursor = new Cursor(StandardCursorType.SizeAll);
            }

            if (_isDraggingItem)
            {
                var worldDelta = new Point(screenDelta.X / _zoom, screenDelta.Y / _zoom);
                var nextOffset = new Point(
                    _dragItemInitialOffset.X + worldDelta.X,
                    _dragItemInitialOffset.Y + worldDelta.Y);
                var dragOffsets = _pressedTarget.IsModule ? _moduleDragOffsets : _nodeDragOffsets;
                dragOffsets[_pressedTarget.Id] = nextOffset;
                InvalidateVisual();
            }

            return;
        }

        var hit = HitTest(ScreenToWorld(screenPos));
        var nextHover = hit?.Id;
        if (nextHover != _hoveredId)
        {
            _hoveredId = nextHover;
            Cursor = nextHover is not null ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_linkSource is { } source)
        {
            FinishLink(e, source);
            return;
        }

        if (_isPanning)
        {
            _isPanning = false;
            e.Pointer.Capture(null);
            Cursor = Cursor.Default;
            return;
        }

        if (_pressedTarget is null)
        {
            return;
        }

        var target = _pressedTarget;
        var wasDrag = _isDraggingItem;
        _pressedTarget = null;
        _isDraggingItem = false;
        e.Pointer.Capture(null);
        Cursor = _hoveredId is not null ? new Cursor(StandardCursorType.Hand) : Cursor.Default;

        if (wasDrag)
        {
            if (!target.IsModule && SimulationState?.ScenarioId == TaskSchedulingScenarioId &&
                target.Id is "coordinator" or "client")
            {
                var point = GetNodeRect(target.Id).Center;
                _nodeDragOffsets.Remove(target.Id);
                FixedNodeMoved?.Invoke(target.Id, point);
            }
            if (target.WorkerNumber is int workerNumber)
            {
                var center = target.IsDraftWorker
                    ? GetDraftWorkerRect(workerNumber).Center
                    : GetNodeRect(target.Id).Center;
                _nodeDragOffsets.Remove(target.Id);
                _selectedDraftNumber = target.IsDraftWorker ? workerNumber : null;
                WorkerMoveRequested?.Invoke(workerNumber, center.X, center.Y);
                InvalidateVisual();
            }

            return;
        }

        if (target.IsDraftWorker && target.WorkerNumber is int draftNumber)
        {
            _selectedDraftNumber = draftNumber;
            _lastClickedId = null;
            NodeSelected?.Invoke(null);
            InvalidateVisual();
            return;
        }

        _selectedDraftNumber = null;

        var now = DateTime.UtcNow;
        var isDoubleClick = _lastClickedId == target.Id && (now - _lastClickTime).TotalMilliseconds < 380;
        _lastClickedId = target.Id;
        _lastClickTime = now;

        if (target.IsModule)
        {
            ModuleSelected?.Invoke(target.Id);
        }
        else
        {
            NodeSelected?.Invoke(target.Id);
            if (isDoubleClick)
            {
                NodeDoubleClicked?.Invoke(target.Id);
            }
        }
    }

    private void BeginPan(PointerPressedEventArgs e, Point screenPos)
    {
        _isPanning = true;
        _panStartScreen = screenPos;
        _panStartOffset = _panOffset;
        e.Pointer.Capture(this);
        Cursor = new Cursor(StandardCursorType.SizeAll);
    }

    private HitTarget? HitTest(Point worldPos)
    {
        for (var i = _hitTargets.Count - 1; i >= 0; i--)
        {
            if (_hitTargets[i].Bounds.Contains(worldPos))
            {
                return _hitTargets[i];
            }
        }

        return null;
    }

    private sealed record HitTarget(
        string Id,
        bool IsModule,
        Rect Bounds,
        int? WorkerNumber = null,
        bool IsDraftWorker = false);
}
