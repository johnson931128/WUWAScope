using Avalonia;
using WUWAScope.App.Workspace;
using WUWAScope.Simulation.Contracts;

namespace WUWAScope.App.ViewModels;

public partial class MainWindowViewModel
{
    public IReadOnlyList<int> AppliedWorkerNumbers { get; private set; }
    public IReadOnlyList<int> DraftWorkerNumbers { get; private set; }
    public IReadOnlyDictionary<int, Point> WorkerPositions { get; private set; } = new Dictionary<int, Point>();
    public IReadOnlyDictionary<string, Point> FixedPositions { get; private set; } = new Dictionary<string, Point>();
    private int _appliedDurationMs = new ScenarioConfig().TaskExecutionDurationMs;
    private int _draftDurationMs = new ScenarioConfig().TaskExecutionDurationMs;
    public int DraftDurationMs
    {
        get => _draftDurationMs;
        set
        {
            if (SetProperty(ref _draftDurationMs, Math.Clamp(value,
                    TaskSchedulingDesign.MinDurationMs, TaskSchedulingDesign.MaxDurationMs))) NotifyDesignChanged();
        }
    }
    public IReadOnlyList<int> DisconnectedWorkers { get; private set; } = [];
    public bool CanApplyDesign => CanEditDesign && DisconnectedWorkers.Count == 0;

    public void SetWorkerLink(int number, bool connected)
    {
        if (!CanEditDesign || !DraftWorkerNumbers.Contains(number)) return;
        DisconnectedWorkers = connected
            ? DisconnectedWorkers.Where(n => n != number).ToArray()
            : DisconnectedWorkers.Append(number).Distinct().ToArray();
        DesignMessage = string.Empty;
        NotifyDesignChanged();
    }

    public int? AddWorkerAt(double x, double y) => AppendWorker(new Point(x, y));

    private int? AppendWorker(Point? position)
    {
        if (!CanAddWorker) return null;

        // A removed worker may still be running. Never reuse its ID in the same draft.
        var last = Math.Max(AppliedWorkerNumbers.Max(), DraftWorkerNumbers.Max());
        var number = last < int.MaxValue - 1 ? last + 1 : Enumerable.Range(1, 13)
            .First(n => !AppliedWorkerNumbers.Contains(n) && !DraftWorkerNumbers.Contains(n));
        DraftWorkerNumbers = [.. DraftWorkerNumbers, number];
        if (position is { } center) MoveWorker(number, center.X, center.Y);
        DesignMessage = string.Empty;
        NotifyDesignChanged();
        return number;
    }

    public void RemoveWorkerByNumber(int number)
    {
        if (!CanEditDesign || !DraftWorkerNumbers.Contains(number)) return;
        if (!CanRemoveWorker)
        {
            DesignMessage = "Keep at least one worker.";
            return;
        }

        DraftWorkerNumbers = DraftWorkerNumbers.Where(n => n != number).ToArray();
        DisconnectedWorkers = DisconnectedWorkers.Where(n => n != number).ToArray();
        PrunePositions();
        DesignMessage = string.Empty;
        NotifyDesignChanged();
    }

    public void MoveWorker(int number, double x, double y)
    {
        if (!CanEditDesign || !double.IsFinite(x) || !double.IsFinite(y)) return;
        if (!DraftWorkerNumbers.Contains(number) && !AppliedWorkerNumbers.Contains(number)) return;
        WorkerPositions = new Dictionary<int, Point>(WorkerPositions) { [number] = new(x, y) };
        OnPropertyChanged(nameof(WorkerPositions));
    }

    public void ClearWorkerPositions()
    {
        WorkerPositions = new Dictionary<int, Point>();
        FixedPositions = new Dictionary<string, Point>();
        OnPropertyChanged(nameof(FixedPositions));
        OnPropertyChanged(nameof(WorkerPositions));
    }

    public void MoveFixedNode(string id, Point center)
    {
        if (!CanEditDesign || id is not ("client" or "coordinator")) return;
        FixedPositions = new Dictionary<string, Point>(FixedPositions) { [id] = center };
        OnPropertyChanged(nameof(FixedPositions));
    }

    public string ExportDesign()
    {
        var workers = DraftWorkerNumbers.Select(n => new WorkerDesign(n, !DisconnectedWorkers.Contains(n))).ToList();
        var positions = FixedPositions.ToDictionary(p => p.Key, p => new Placement(p.Value.X, p.Value.Y));
        foreach (var (number, point) in WorkerPositions)
            if (DraftWorkerNumbers.Contains(number)) positions[$"worker-{number}"] = new(point.X, point.Y);
        return new TaskSchedulingDesign(workers, positions, DraftDurationMs).ToJson();
    }

    public void ImportDesign(string json)
    {
        if (!CanEditDesign) throw new InvalidOperationException("Choose Task Scheduling first.");
        var design = TaskSchedulingDesign.FromJson(json);
        DraftWorkerNumbers = design.Workers.Select(w => w.Number).ToArray();
        DisconnectedWorkers = design.Workers.Where(w => w.Connected == false).Select(w => w.Number).ToArray();
        DraftDurationMs = design.WorkDurationMs;
        FixedPositions = design.Positions.Where(p => p.Key is "client" or "coordinator")
            .ToDictionary(p => p.Key, p => new Point(p.Value.X, p.Value.Y));
        WorkerPositions = DraftWorkerNumbers.Where(n => design.Positions.ContainsKey($"worker-{n}"))
            .ToDictionary(n => n, n =>
            {
                var p = design.Positions[$"worker-{n}"];
                return new Point(p.X, p.Y);
            });
        OnPropertyChanged(nameof(FixedPositions));
        OnPropertyChanged(nameof(WorkerPositions));
        NotifyDesignChanged();
        LayoutResetRequested?.Invoke();
        DesignMessage = HasPendingDesignChanges ? "Draft opened." : "Layout opened. Run unchanged.";
    }

    private void RestoreAppliedWorkers()
    {
        DraftWorkerNumbers = AppliedWorkerNumbers;
        DisconnectedWorkers = [];
        DraftDurationMs = _appliedDurationMs;
        DesignMessage = string.Empty;
        PrunePositions();
    }

    private void PrunePositions()
    {
        WorkerPositions = WorkerPositions
            .Where(p => DraftWorkerNumbers.Contains(p.Key) || AppliedWorkerNumbers.Contains(p.Key))
            .ToDictionary();
        OnPropertyChanged(nameof(WorkerPositions));
    }
}
