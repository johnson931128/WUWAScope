using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Controls;

/// <summary>
/// Placement layer for the Task Scheduling draft. Applied workers are drawn from engine state.
/// Workers that only exist in the draft are drawn as dashed rectangles at their world position,
/// and applied workers that the draft removes stay visible until the change is applied or discarded.
/// </summary>
public sealed partial class TopologyDiagram
{
    /// <summary>Data format used when a Worker tile is dragged across controls.</summary>
    public const string WorkerDragFormat = "wuwascope/task-scheduling-worker";
    public event Action<string, Point>? FixedNodeMoved;
    public static readonly StyledProperty<IReadOnlyDictionary<string, Point>?> FixedPositionsProperty =
        AvaloniaProperty.Register<TopologyDiagram, IReadOnlyDictionary<string, Point>?>(nameof(FixedPositions));
    public IReadOnlyDictionary<string, Point>? FixedPositions
    {
        get => GetValue(FixedPositionsProperty);
        set => SetValue(FixedPositionsProperty, value);
    }

    private const double DraftWorkerHeight = 80.0;
    private static readonly Color DraftInkColor = Color.Parse("#41556E");
    private static readonly IBrush DraftInkBrush = new SolidColorBrush(DraftInkColor);
    private static readonly IBrush DraftFillBrush = new SolidColorBrush(Color.Parse("#F7FAFF"));
    private static readonly IBrush DropPreviewFillBrush =
        new SolidColorBrush(Color.FromArgb(24, 37, 99, 235));

    private static readonly IPen DraftWorkerPen = new Pen(
        DraftInkBrush,
        1.6,
        dashStyle: new DashStyle([4, 3], 0),
        lineJoin: PenLineJoin.Round,
        lineCap: PenLineCap.Round);

    private static readonly IPen DraftWorkerSelectedPen = new Pen(
        SelectionBrush,
        2.4,
        dashStyle: new DashStyle([4, 3], 0),
        lineJoin: PenLineJoin.Round,
        lineCap: PenLineCap.Round);

    private static readonly IPen DraftWorkerLinkPen = new Pen(
        new SolidColorBrush(Color.Parse("#9AA7B8")),
        1.3,
        dashStyle: new DashStyle([5, 4], 0),
        lineJoin: PenLineJoin.Miter,
        lineCap: PenLineCap.Round);

    private static readonly IPen DraftRemovalPen = new Pen(
        FailureBrush,
        2.0,
        dashStyle: new DashStyle([4, 3], 0),
        lineJoin: PenLineJoin.Round,
        lineCap: PenLineCap.Round);

    private static readonly IPen DraftRemovalLinkPen = new Pen(
        FailureBrush,
        1.5,
        dashStyle: new DashStyle([5, 4], 0),
        lineJoin: PenLineJoin.Miter,
        lineCap: PenLineCap.Round);

    private static readonly IPen DropPreviewPen = new Pen(
        SelectionBrush,
        1.6,
        dashStyle: new DashStyle([4, 3], 0),
        lineJoin: PenLineJoin.Round,
        lineCap: PenLineCap.Round);

    private readonly Dictionary<int, Point> _autoDraftPositions = [];
    private Dictionary<int, Rect> _draftRects = new();
    private int? _selectedDraftNumber;
    private Point? _dropPreviewCenter;

    private static double GetTaskWorkerWidth(int workerCount) => workerCount switch
    {
        <= 2 => 156,
        3 => 138,
        4 => 128,
        _ => 106
    };

    private static Rect RectFromCenter(Point center, double width, double height) =>
        new(center.X - width / 2, center.Y - height / 2, width, height);

    private static string DraftWorkerKey(int number) => $"draft-worker-{number}";

    private IReadOnlyList<int> EffectiveAppliedWorkerNumbers()
    {
        if (AppliedWorkerNumbers is { Count: > 0 } applied)
        {
            return applied;
        }

        return SimulationState?.Nodes
            .Where(node => node.Role == NodeRole.Worker)
            .Select(GetWorkerNumber)
            .Where(number => number != int.MaxValue)
            .OrderBy(number => number)
            .ToArray()
            ?? Array.Empty<int>();
    }

    private IReadOnlyList<int> EffectiveDraftWorkerNumbers() =>
        DraftWorkerNumbers ?? EffectiveAppliedWorkerNumbers();

    private string BuildDraftLayoutSignature(SimulationState state)
    {
        if (state.ScenarioId != TaskSchedulingScenarioId || ActiveNode is not null)
        {
            return string.Empty;
        }

        var applied = string.Join(",", EffectiveAppliedWorkerNumbers());
        var draft = string.Join(",", EffectiveDraftWorkerNumbers());
        var positions = WorkerPositions is { Count: > 0 } map
            ? string.Join(
                ";",
                map.OrderBy(pair => pair.Key).Select(pair =>
                    $"{pair.Key}:{pair.Value.X.ToString("0.###", CultureInfo.InvariantCulture)}," +
                    $"{pair.Value.Y.ToString("0.###", CultureInfo.InvariantCulture)}"))
            : string.Empty;

        return $"|draft[{draft}]|applied[{applied}]|pos[{positions}]";
    }

    private Dictionary<int, Rect> BuildDraftWorkerLayout(SimulationState state)
    {
        var result = new Dictionary<int, Rect>();
        if (state.ScenarioId != TaskSchedulingScenarioId || ActiveNode is not null)
        {
            return result;
        }

        var applied = EffectiveAppliedWorkerNumbers();
        var appliedSet = applied.ToHashSet();
        var added = EffectiveDraftWorkerNumbers()
            .Where(number => !appliedSet.Contains(number))
            .OrderBy(number => number)
            .ToList();

        if (added.Count == 0)
        {
            return result;
        }

        var width = GetTaskWorkerWidth(Math.Max(1, applied.Count + added.Count));
        var occupied = new List<Rect>();

        foreach (var number in applied)
        {
            var node = state.Nodes.FirstOrDefault(candidate =>
                candidate.Role == NodeRole.Worker && GetWorkerNumber(candidate) == number);
            if (node is not null && _nodeRects.TryGetValue(node.Id, out var rect))
            {
                occupied.Add(ApplyWorkerPosition(node.Id, rect));
            }
        }

        var needsAutoPlacement = new List<int>();
        foreach (var number in added)
        {
            if (WorkerPositions is { } positions && positions.TryGetValue(number, out var center))
            {
                var rect = RectFromCenter(center, width, DraftWorkerHeight);
                result[number] = rect;
                occupied.Add(rect);
            }
            else if (_autoDraftPositions.TryGetValue(number, out var autoCenter))
            {
                var rect = RectFromCenter(autoCenter, width, DraftWorkerHeight);
                result[number] = rect;
                occupied.Add(rect);
            }
            else
            {
                needsAutoPlacement.Add(number);
            }
        }

        var rightEdge = occupied.Count > 0 ? occupied.Max(rect => rect.Right) : 0.0;
        var rowCenterY = occupied.Count > 0 ? occupied.Average(rect => rect.Center.Y) : 190.0;

        foreach (var number in needsAutoPlacement)
        {
            var center = new Point(rightEdge + 28 + width / 2, rowCenterY);
            _autoDraftPositions[number] = center;

            var rect = RectFromCenter(center, width, DraftWorkerHeight);
            result[number] = rect;
            occupied.Add(rect);
            rightEdge = rect.Right;
        }

        return result;
    }

    private Rect ApplyWorkerPosition(string nodeId, Rect rect)
    {
        if (SimulationState?.ScenarioId != TaskSchedulingScenarioId)
        {
            return rect;
        }

        var node = FindNode(nodeId);
        if (node is null || node.Role != NodeRole.Worker)
        {
            return rect;
        }

        var number = GetWorkerNumber(node);
        if (number == int.MaxValue)
        {
            return rect;
        }

        return WorkerPositions is { } positions && positions.TryGetValue(number, out var center)
            ? RectFromCenter(center, rect.Width, rect.Height)
            : rect;
    }

    private Rect GetDraftWorkerRect(int number)
    {
        if (!_draftRects.TryGetValue(number, out var rect))
        {
            return default;
        }

        return _nodeDragOffsets.TryGetValue(DraftWorkerKey(number), out var offset)
            ? Offset(rect, offset.X, offset.Y)
            : rect;
    }

    private void PruneAutoDraftPositions()
    {
        if (_autoDraftPositions.Count == 0)
        {
            return;
        }

        var draft = EffectiveDraftWorkerNumbers().ToHashSet();
        foreach (var number in _autoDraftPositions.Keys.Where(number => !draft.Contains(number)).ToArray())
        {
            _autoDraftPositions.Remove(number);
        }
    }

    private HashSet<int> GetPendingRemovalWorkerNumbers()
    {
        if (SimulationState?.ScenarioId != TaskSchedulingScenarioId)
        {
            return new HashSet<int>();
        }

        var applied = EffectiveAppliedWorkerNumbers();
        if (applied.Count == 0)
        {
            return new HashSet<int>();
        }

        var draft = EffectiveDraftWorkerNumbers().ToHashSet();
        return applied.Where(number => !draft.Contains(number)).ToHashSet();
    }

    private void DrawDraftWorkerLinks(DrawingContext ctx, SimulationState state)
    {
        if (_draftRects.Count == 0)
        {
            return;
        }

        var coordinator = state.Nodes.FirstOrDefault(node => node.Role == NodeRole.Coordinator);
        if (coordinator is null || !_nodeRects.ContainsKey(coordinator.Id))
        {
            return;
        }

        var coordinatorRect = GetNodeRect(coordinator.Id);
        foreach (var number in _draftRects.Keys.OrderBy(number => number))
        {
            if (DisconnectedWorkers.Contains(number)) continue;
            var rect = GetDraftWorkerRect(number);
            if (rect.Width <= 0)
            {
                continue;
            }

            DrawRouteWithPen(ctx, BuildCoordinatorWorkerRoute(coordinatorRect, rect), DraftWorkerLinkPen);
        }
    }

    private void DrawDraftWorkerBoxes(DrawingContext ctx)
    {
        foreach (var number in _draftRects.Keys.OrderBy(number => number))
        {
            var rect = GetDraftWorkerRect(number);
            if (rect.Width <= 0)
            {
                continue;
            }

            var pen = _selectedDraftNumber == number ? DraftWorkerSelectedPen : DraftWorkerPen;
            ctx.DrawRectangle(DraftFillBrush, pen, rect, 3, 3);
            DrawLabel(ctx, rect, $"Worker {number}", "Draft", 12.6, MutedInkBrush);

            _hitTargets.Add(new HitTarget(
                DraftWorkerKey(number),
                IsModule: false,
                rect,
                number,
                IsDraftWorker: true));
        }
    }

    private void DrawPendingRemovalMarkers(DrawingContext ctx, SimulationState state)
    {
        var removals = GetPendingRemovalWorkerNumbers();
        if (removals.Count == 0)
        {
            return;
        }

        foreach (var node in state.Nodes)
        {
            if (node.Role != NodeRole.Worker ||
                !removals.Contains(GetWorkerNumber(node)) ||
                !_nodeRects.ContainsKey(node.Id))
            {
                continue;
            }

            var rect = GetNodeRect(node.Id);
            ctx.DrawRectangle(null, DraftRemovalPen, rect, 3, 3);

            var label = CreateText(
                "Draft · remove",
                10.2,
                FontWeight.SemiBold,
                FailureBrush,
                Math.Max(40, rect.Width - 8));
            ctx.DrawText(label, new Point(rect.Center.X - label.Width / 2, rect.Bottom + 3));
        }
    }

    private void DrawDropPreview(DrawingContext ctx)
    {
        if (_dropPreviewCenter is not { } center || !CanAddWorker)
        {
            return;
        }

        var width = GetTaskWorkerWidth(Math.Max(1, EffectiveDraftWorkerNumbers().Count + 1));
        ctx.DrawRectangle(
            DropPreviewFillBrush,
            DropPreviewPen,
            RectFromCenter(center, width, DraftWorkerHeight),
            3,
            3);
    }

    private static void DrawRouteWithPen(DrawingContext ctx, IReadOnlyList<Point> route, IPen pen)
    {
        for (var i = 1; i < route.Count; i++)
        {
            ctx.DrawLine(pen, route[i - 1], route[i]);
        }
    }

    private void OnDiagramDragOver(object? sender, DragEventArgs e)
    {
        if (!TryGetWorkerDrop(e, out var center))
        {
            if (_dropPreviewCenter is not null)
            {
                _dropPreviewCenter = null;
                InvalidateVisual();
            }

            e.DragEffects = DragDropEffects.None;
            return;
        }

        _dropPreviewCenter = center;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        InvalidateVisual();
    }

    private void OnDiagramDragLeave(object? sender, DragEventArgs e)
    {
        if (_dropPreviewCenter is null)
        {
            return;
        }

        _dropPreviewCenter = null;
        InvalidateVisual();
    }

    private void OnDiagramDrop(object? sender, DragEventArgs e)
    {
        if (!TryGetWorkerDrop(e, out var center))
        {
            _dropPreviewCenter = null;
            InvalidateVisual();
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;

        if (WorkerDropRequested?.Invoke(center.X, center.Y) is int number)
        {
            _selectedDraftNumber = number;
        }

        _dropPreviewCenter = null;
        InvalidateVisual();
    }

    private bool TryGetWorkerDrop(DragEventArgs e, out Point center)
    {
        center = default;

        if (!CanAddWorker ||
            SimulationState?.ScenarioId != TaskSchedulingScenarioId ||
            ActiveNode is not null ||
            !e.Data.Contains(WorkerDragFormat))
        {
            return false;
        }

        var position = e.GetPosition(this);
        if (position.X < 0 ||
            position.Y < 0 ||
            position.X > Bounds.Width ||
            position.Y > Bounds.Height)
        {
            return false;
        }

        center = ScreenToWorld(position);
        return double.IsFinite(center.X) && double.IsFinite(center.Y);
    }

    private void ShowWorkerContextMenu(HitTarget hit)
    {
        if (hit.WorkerNumber is not int number)
        {
            return;
        }

        var remove = new MenuItem
        {
            Header = hit.IsDraftWorker ? $"Remove draft Worker {number}" : $"Remove Worker {number}"
        };
        remove.Click += (_, _) => WorkerRemoveRequested?.Invoke(number);

        var disconnected = DisconnectedWorkers.Contains(number);
        var link = new MenuItem
        {
            Header = disconnected ? "Connect to coordinator" : "Disconnect in draft",
            IsEnabled = EffectiveDraftWorkerNumbers().Contains(number)
        };
        link.Click += (_, _) => WorkerLinkRequested?.Invoke(number, disconnected);
        var menu = new ContextMenu
        {
            ItemsSource = new[] { link, remove }
        };
        menu.Open(this);
    }

    /// <summary>
    /// Removes the locally selected draft worker or the worker selected by the run.
    /// Returns false when nothing removable is selected, so the window can leave the key alone.
    /// </summary>
    public bool TryRemoveSelectedWorker()
    {
        if (SimulationState?.ScenarioId != TaskSchedulingScenarioId || ActiveNode is not null)
        {
            return false;
        }

        if (_selectedDraftNumber is int draft &&
            EffectiveDraftWorkerNumbers().Contains(draft) &&
            !EffectiveAppliedWorkerNumbers().Contains(draft))
        {
            WorkerRemoveRequested?.Invoke(draft);
            _selectedDraftNumber = null;
            InvalidateVisual();
            return true;
        }

        if (SelectedNodeId is { } selectedNodeId &&
            FindNode(selectedNodeId) is { Role: NodeRole.Worker } worker)
        {
            var number = GetWorkerNumber(worker);
            if (number != int.MaxValue)
            {
                WorkerRemoveRequested?.Invoke(number);
                return true;
            }
        }

        return false;
    }
}
