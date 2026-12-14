using Avalonia;

namespace WUWAScope.App.ViewModels;

public partial class MainWindowViewModel
{
    public IReadOnlyList<int> AppliedWorkerNumbers { get; private set; }
    public IReadOnlyList<int> DraftWorkerNumbers { get; private set; }
    public IReadOnlyDictionary<int, Point> WorkerPositions { get; private set; } = new Dictionary<int, Point>();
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
        var number = Math.Max(AppliedWorkerNumbers.Max(), DraftWorkerNumbers.Max()) + 1;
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
        OnPropertyChanged(nameof(WorkerPositions));
    }

    private void RestoreAppliedWorkers()
    {
        DraftWorkerNumbers = AppliedWorkerNumbers;
        DisconnectedWorkers = [];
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
