using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Controls;

public sealed partial class TopologyDiagram
{
    private readonly HashSet<string> _openObjects = [];
    private const double DetailRow = 20;
    private static double DetailHeight(NodeState node) => (node.Modules.Count + 2) * DetailRow + 10;
    private HitTarget? _linkSource;
    private Point _linkEnd;
    private static readonly Pen Divider = new(Brushes.LightGray);

    public static readonly StyledProperty<IReadOnlyList<int>> DisconnectedWorkersProperty =
        AvaloniaProperty.Register<TopologyDiagram, IReadOnlyList<int>>(nameof(DisconnectedWorkers), Array.Empty<int>());

    public IReadOnlyList<int> DisconnectedWorkers
    {
        get => GetValue(DisconnectedWorkersProperty);
        set => SetValue(DisconnectedWorkersProperty, value);
    }

    public event Action<int, bool>? WorkerLinkRequested;
    public event Action<string>? PlacementError;

    private void ExpandObjects(SimulationState state)
    {
        if (_openObjects.Count == 0 || state.ScenarioId is ZooKeeperScenarioId or ChordScenarioId or RaftScenarioId) return;
        var nodes = state.Nodes;
        var boxes = nodes.Select(n =>
        {
            var box = _nodeRects[n.Id];
            if (!_openObjects.Contains(n.Id)) return box;
            const double width = 216;
            return new Rect(box.Center.X - width / 2, box.Top, width, box.Height + DetailHeight(n));
        }).ToList();
        if (state.ScenarioId == TaskSchedulingScenarioId)
        {
            var rows = nodes.Zip(boxes).ToList();
            var client = rows.Single(x => x.First.Role == NodeRole.Client);
            var coordinator = rows.Single(x => x.First.Role == NodeRole.Coordinator);
            var workers = rows.Where(x => x.First.Role == NodeRole.Worker).ToList();
            var middle = coordinator.Second.WithY(client.Second.Bottom + 40);
            _nodeRects[client.First.Id] = client.Second;
            _nodeRects[coordinator.First.Id] = middle;
            var left = -(workers.Sum(x => x.Second.Width) + 32 * (workers.Count - 1)) / 2;
            foreach (var (node, box) in workers)
            {
                _nodeRects[node.Id] = new Rect(left, middle.Bottom + 64, box.Width, box.Height);
                left += box.Width + 32;
            }
            return;
        }
        var arranged = SeparateBoxes(boxes, 18, 38);
        for (var i = 0; i < nodes.Count; i++) _nodeRects[nodes[i].Id] = arranged[i];
    }

    private static Rect ExpandButton(Rect box) => new(box.Right - 22, box.Top + 2, 20, 20);

    private void DrawObject(DrawingContext ctx, NodeState node, Rect box, double titleSize)
    {
        var open = _openObjects.Contains(node.Id);
        var headerHeight = open ? box.Height - DetailHeight(node) : box.Height;
        var header = new Rect(box.X, box.Y, box.Width, headerHeight);
        var summary = GetNodeStatus(node);
        if (SimulationState is { ScenarioId: TaskSchedulingScenarioId } state)
        {
            summary = node.Role switch
            {
                NodeRole.Client => state.Jobs.LastOrDefault() is { } job ? $"{job.Id} · {job.Status}" : "Ready",
                NodeRole.Coordinator => $"{state.Metrics.QueueDepth} queued  ·  {state.Metrics.RunningTasks} running",
                NodeRole.Worker when node.ActiveTaskCount > 0 => node.StatusSummary,
                NodeRole.Worker when node.Health == NodeHealthStatus.Healthy => "Idle",
                _ => summary
            };
        }

        var name = CreateText(node.Name, titleSize, FontWeight.SemiBold, InkBrush, header.Width - 42);
        ctx.DrawText(name, new Point(header.Center.X - name.Width / 2, header.Top + header.Height * .25 - name.Height / 2));
        ctx.DrawLine(Divider, new Point(header.Left, header.Center.Y), new Point(header.Right, header.Center.Y));
        var status = CreateText(summary, 11.5, FontWeight.Normal, GetNodeStatusBrush(node), box.Width - 10);
        ctx.DrawText(status, new Point(header.Center.X - status.Width / 2, header.Center.Y + header.Height * .25 - status.Height / 2));
        if (node.Modules.Count == 0) return;
        var anchor = ExpandButton(header).Center;
        ctx.DrawLine(LinkPen, anchor + new Point(-4, 0), anchor + new Point(4, 0));
        if (!open) ctx.DrawLine(LinkPen, anchor + new Point(0, -4), anchor + new Point(0, 4));
        if (!open) return;

        ctx.DrawLine(Divider, header.BottomLeft, header.BottomRight);
        var messages = SimulationState!.InFlightMessages;
        var incoming = messages.Count(m => m.TargetNodeId == node.Id);
        var outgoing = messages.Count(m => m.SourceNodeId == node.Id);
        var health = CreateText($"Health: {FormatHealth(node.Health)}", 11, FontWeight.SemiBold,
            GetNodeStatusBrush(node), box.Width - 20);
        var traffic = CreateText($"In transit:   {incoming} in   ·   {outgoing} out", 11, FontWeight.Normal,
            InkBrush, box.Width - 20);
        ctx.DrawText(health, new Point(box.Left + 10, header.Bottom + 5));
        ctx.DrawText(traffic, new Point(box.Left + 10, header.Bottom + 5 + DetailRow));
        var moduleTop = header.Bottom + 2 * DetailRow + 4;
        ctx.DrawLine(Divider, new Point(box.Left, moduleTop), new Point(box.Right, moduleTop));
        for (var i = 0; i < node.Modules.Count; i++)
        {
            var module = node.Modules[i];
            var y = moduleTop + i * DetailRow + 6;
            var value = CreateText(FormatModuleStatus(module.Status), 10.5, FontWeight.SemiBold,
                GetModuleStatusBrush(module.Status), 75);
            var label = CreateText(module.Name, 11, FontWeight.Normal, InkBrush, box.Width - value.Width - 30);
            ctx.DrawText(label, new Point(box.Left + 10, y));
            ctx.DrawText(value, new Point(box.Right - 10 - value.Width, y));
        }
    }

    private bool IsPort(HitTarget hit) => ActiveNode is null && SimulationState?.ScenarioId == TaskSchedulingScenarioId &&
        (hit.Id == "coordinator" || hit.WorkerNumber is int n && EffectiveDraftWorkerNumbers().Contains(n));

    private static Point Port(HitTarget hit) => new(hit.Bounds.Center.X,
        hit.Id == "coordinator" ? hit.Bounds.Bottom : hit.Bounds.Top);

    private void DrawPorts(DrawingContext ctx)
    {
        if (_linkSource is { } source) ctx.DrawLine(DraftWorkerSelectedPen, Port(source), _linkEnd);
        foreach (var hit in _hitTargets.Where(IsPort))
        {
            var detached = hit.WorkerNumber is int n && DisconnectedWorkers.Contains(n);
            ctx.DrawEllipse(WhiteBrush, detached ? FailedPen : SelectedPen, Port(hit), 4, 4);
        }
    }

    private bool BeginObjectGesture(PointerPressedEventArgs e, Point world)
    {
        if (ActiveNode is not null) return false;
        _linkSource = _hitTargets.FirstOrDefault(h => IsPort(h) && Distance(Port(h), world) <= 9);
        if (_linkSource is not null)
        {
            _linkEnd = world;
            e.Pointer.Capture(this);
            return true;
        }

        var hit = HitTest(world);
        if (hit is null || !ExpandButton(hit.Bounds).Contains(world) || FindNode(hit.Id)?.Modules.Count is not > 0)
            return false;
        if (!_openObjects.Add(hit.Id)) _openObjects.Remove(hit.Id);
        _layoutSignature = null;
        FitToView();
        return true;
    }

    private void FinishLink(PointerReleasedEventArgs e, HitTarget source)
    {
        _linkSource = null;
        e.Pointer.Capture(null);
        var point = ScreenToWorld(e.GetPosition(this));
        var target = _hitTargets.FirstOrDefault(h => IsPort(h) &&
            (h.Bounds.Contains(point) || Distance(Port(h), point) <= 9));
        if (target is not null && (source.Id == "coordinator") != (target.Id == "coordinator")
            && (source.WorkerNumber ?? target.WorkerNumber) is int number)
            WorkerLinkRequested?.Invoke(number, true);
        else
            PlacementError?.Invoke("Connect a worker to the coordinator.");
        InvalidateVisual();
    }
}
