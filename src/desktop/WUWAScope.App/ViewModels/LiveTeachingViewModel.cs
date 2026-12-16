using System.Diagnostics;
using System.Globalization;
using Avalonia.Media;
using WUWAScope.Docker;

namespace WUWAScope.App.ViewModels;

public enum LiveTone
{
    Neutral,
    Active,
    Warning,
    Failure
}

public static class LiveBrushes
{
    public static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#1A1A1A"));
    public static readonly IBrush NeutralBrush = new SolidColorBrush(Color.Parse("#5F6368"));
    public static readonly IBrush ActiveBrush = new SolidColorBrush(Color.Parse("#2563EB"));
    public static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#9A5B13"));
    public static readonly IBrush FailureBrush = new SolidColorBrush(Color.Parse("#B42318"));

    public static IBrush For(LiveTone tone) => tone switch
    {
        LiveTone.Active => ActiveBrush,
        LiveTone.Warning => WarningBrush,
        LiveTone.Failure => FailureBrush,
        _ => NeutralBrush
    };
}

public sealed record LiveNodeView(
    string Id,
    string Title,
    bool IsWorker,
    string ContainerLine,
    LiveTone ContainerTone,
    string SecondLine,
    LiveTone SecondTone,
    string ThirdLine,
    LiveTone ThirdTone);

public sealed record LiveNodeDetails(
    string Id,
    string Title,
    string Subtitle,
    string ContainerValue,
    LiveTone ContainerTone,
    string ContainerDetail,
    string SecondLabel,
    string SecondValue,
    LiveTone SecondTone,
    string SecondDetail,
    string? ThirdLabel,
    string? ThirdValue,
    LiveTone ThirdTone,
    string ThirdDetail,
    bool IsWorker,
    bool CanCrash,
    bool CanRestart,
    string Hint);

/// <summary>
/// Keeps the last Docker and coordinator observations separate. An observation
/// stays visible when a refresh fails, but is marked stale instead of turning
/// missing data into a claim that a node is offline.
/// </summary>
public sealed class LiveTeachingViewModel
{
    public static readonly TimeSpan CoordinatorStaleAfter = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ContainerStaleAfter = TimeSpan.FromSeconds(4);

    private const string ContainerSourceName = "Docker container state";
    private const string CoordinatorSourceName = "Coordinator via client /state";

    private readonly string[] _workers;
    private LiveSnapshot? _snapshot;
    private long _snapshotTicks;
    private DateTimeOffset _snapshotAt;
    private bool _snapshotFailed;
    private string? _snapshotError;
    private IReadOnlyDictionary<string, string>? _containers;
    private long _containerTicks;
    private DateTimeOffset _containerAt;
    private bool _containerFailed;
    private string? _containerError;

    public LiveTeachingViewModel(IReadOnlyList<string> workers) => _workers = workers.ToArray();

    public void ApplyCoordinator(LiveSnapshot snapshot, long ticks, DateTimeOffset at)
    {
        _snapshot = snapshot;
        _snapshotTicks = ticks;
        _snapshotAt = at;
        _snapshotFailed = false;
        _snapshotError = null;
    }

    public void MarkCoordinatorFailed(string error)
    {
        _snapshotFailed = true;
        _snapshotError = CleanError(error);
    }

    public void ApplyContainers(IReadOnlyDictionary<string, string> states, long ticks, DateTimeOffset at)
    {
        _containers = states;
        _containerTicks = ticks;
        _containerAt = at;
        _containerFailed = false;
        _containerError = null;
    }

    public void MarkContainersFailed(string error)
    {
        _containerFailed = true;
        _containerError = CleanError(error);
    }

    public void StopObserving(string reason)
    {
        if (_snapshot is not null)
        {
            _snapshotFailed = true;
            _snapshotError = reason;
        }

        if (_containers is not null)
        {
            _containerFailed = true;
            _containerError = reason;
        }
    }

    public void Clear()
    {
        _snapshot = null;
        _snapshotTicks = 0;
        _snapshotAt = default;
        _snapshotFailed = false;
        _snapshotError = null;
        _containers = null;
        _containerTicks = 0;
        _containerAt = default;
        _containerFailed = false;
        _containerError = null;
    }

    public LiveSnapshot? FreshSnapshot(long now) =>
        _snapshot is not null && !_snapshotFailed && Age(now, _snapshotTicks) <= CoordinatorStaleAfter
            ? _snapshot
            : null;

    public bool CanSubmit(long now) => FreshSnapshot(now) is { Status: "Ready" or "Replied", Online.Length: > 0 };

    public bool CanAutomateCrash(long now) =>
        FreshSnapshot(now) is { Status: "Ready" or "Replied", Online.Length: >= 2 };

    public IReadOnlyList<LiveNodeView> BuildNodes(long now)
    {
        var containers = ContainerSource(now);
        var coordinator = CoordinatorSource(now);
        var snapshot = _snapshot;
        var list = new List<LiveNodeView>(_workers.Length + 2);

        var (clientContainer, clientContainerTone) = ContainerLine("client", containers);
        var clientSecond = "Status: unknown";
        var clientSecondTone = LiveTone.Warning;
        var clientThird = "";
        var clientThirdTone = LiveTone.Neutral;
        if (coordinator.State == SourceState.Fresh && snapshot is not null)
        {
            clientSecond = JobStatus(snapshot);
            clientSecondTone = IsWorking(snapshot.Status) ? LiveTone.Active : LiveTone.Neutral;
            if (snapshot.Attempt > 0)
            {
                clientThird = $"Attempt: {AttemptDescription(snapshot)}";
            }
        }
        else if (coordinator.State == SourceState.Stale)
        {
            clientSecond = "Status: stale";
            clientSecondTone = LiveTone.Warning;
            clientThird = "Attempt: stale";
            clientThirdTone = LiveTone.Warning;
        }

        list.Add(new LiveNodeView("client", "Client", false,
            clientContainer, clientContainerTone,
            clientSecond, clientSecondTone,
            clientThird, clientThirdTone));

        var (coordinatorContainer, coordinatorContainerTone) = ContainerLine("coordinator", containers);
        var coordinatorSecond = "Status: unknown";
        var coordinatorSecondTone = LiveTone.Warning;
        var coordinatorThird = "Registered: unknown";
        var coordinatorThirdTone = LiveTone.Warning;
        if (coordinator.State == SourceState.Fresh && snapshot is not null)
        {
            coordinatorSecond = JobStatus(snapshot);
            coordinatorSecondTone = IsWorking(snapshot.Status) ? LiveTone.Active : LiveTone.Neutral;
            coordinatorThird = $"Registered: {snapshot.Online.Length} / {_workers.Length}";
            coordinatorThirdTone = snapshot.Online.Length >= _workers.Length ? LiveTone.Neutral : LiveTone.Warning;
        }
        else if (coordinator.State == SourceState.Stale)
        {
            coordinatorSecond = "Status: stale";
            coordinatorSecondTone = LiveTone.Warning;
            coordinatorThird = "Registered: stale";
            coordinatorThirdTone = LiveTone.Warning;
        }

        list.Add(new LiveNodeView("coordinator", "Coordinator", false,
            coordinatorContainer, coordinatorContainerTone,
            coordinatorSecond, coordinatorSecondTone,
            coordinatorThird, coordinatorThirdTone));

        foreach (var id in _workers)
        {
            var (workerContainer, workerContainerTone) = ContainerLine(id, containers);
            var second = "Coordinator: unknown";
            var secondTone = LiveTone.Warning;
            var third = "Work: unknown";
            var thirdTone = LiveTone.Warning;
            if (coordinator.State == SourceState.Fresh && snapshot is not null)
            {
                var registered = snapshot.Online.Contains(id);
                second = registered ? "Registered" : "Not registered";
                secondTone = registered ? LiveTone.Neutral : LiveTone.Warning;
                third = WorkValue(snapshot, id);
                thirdTone = WorkTone(snapshot, id);
            }
            else if (coordinator.State == SourceState.Stale)
            {
                second = "Coordinator: stale";
                secondTone = LiveTone.Warning;
                third = "Work: stale";
                thirdTone = LiveTone.Warning;
            }

            list.Add(new LiveNodeView(id, WorkerTitle(id), true,
                workerContainer, workerContainerTone,
                second, secondTone,
                third, thirdTone));
        }

        return list;
    }

    public LiveNodeDetails? Details(string? id, long now)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var isWorker = Array.IndexOf(_workers, id) >= 0;
        if (!isWorker && id is not ("client" or "coordinator")) return null;

        var containers = ContainerSource(now);
        var coordinator = CoordinatorSource(now);
        var snapshot = _snapshot;
        var state = ContainerValueFor(id);
        string containerValue, containerDetail;
        LiveTone containerTone;
        switch (containers.State)
        {
            case SourceState.Unknown:
                containerValue = "unknown";
                containerTone = LiveTone.Warning;
                containerDetail = $"Unknown · no {ContainerSourceName} report yet{NoteSuffix(containers.Note)}";
                break;
            case SourceState.Stale:
                containerValue = "stale";
                containerTone = LiveTone.Warning;
                var last = state is null
                    ? $"did not include {id}"
                    : $"showed {id} as {state}";
                containerDetail = $"Stale · last {ContainerSourceName} report {FormatAge(containers.Age)} ago ({FormatAt(containers.At)}) {last}{NoteSuffix(containers.Note)}";
                break;
            default:
                if (state is null)
                {
                    containerValue = "unknown";
                    containerTone = LiveTone.Warning;
                    containerDetail = $"Unknown · fresh {ContainerSourceName} report ({FormatAge(containers.Age)} ago at {FormatAt(containers.At)}) did not include {id}.";
                }
                else
                {
                    containerValue = state;
                    containerTone = ContainerToneFor(state);
                    containerDetail = $"Fresh · {ContainerSourceName} · {FormatAge(containers.Age)} ago ({FormatAt(containers.At)})";
                }
                break;
        }

        if (isWorker)
        {
            string secondValue, secondDetail;
            LiveTone secondTone;
            if (coordinator.State == SourceState.Unknown)
            {
                secondValue = "unknown";
                secondTone = LiveTone.Warning;
                secondDetail = UnknownCoordinatorDetail(coordinator);
            }
            else if (coordinator.State == SourceState.Stale)
            {
                secondValue = "stale";
                secondTone = LiveTone.Warning;
                var verb = snapshot!.Online.Contains(id)
                    ? $"listed {id} as registered"
                    : $"did not list {id} as registered";
                secondDetail = StaleCoordinatorDetail(coordinator, verb);
            }
            else
            {
                var registered = snapshot!.Online.Contains(id);
                secondValue = registered ? "registered" : "not registered";
                secondTone = registered ? LiveTone.Neutral : LiveTone.Warning;
                secondDetail = FreshCoordinatorDetail(coordinator);
            }

            string thirdValue, thirdDetail;
            LiveTone thirdTone;
            if (coordinator.State == SourceState.Unknown)
            {
                thirdValue = "unknown";
                thirdTone = LiveTone.Warning;
                thirdDetail = UnknownCoordinatorDetail(coordinator);
            }
            else if (coordinator.State == SourceState.Stale)
            {
                thirdValue = "stale";
                thirdTone = LiveTone.Warning;
                var work = WorkValue(snapshot!, id);
                var last = work == "No assignment" ? $"listed {id} with no assignment" : $"showed {id} with {work}";
                thirdDetail = StaleCoordinatorDetail(coordinator, last);
            }
            else
            {
                thirdValue = WorkValue(snapshot!, id);
                thirdTone = WorkTone(snapshot!, id);
                thirdDetail = FreshCoordinatorDetail(coordinator);
            }

            var canCrash = false;
            var canRestart = false;
            string hint;
            if (containers.State == SourceState.Unknown)
            {
                hint = "Container state is unknown. Operations wait for a Docker report.";
            }
            else if (containers.State == SourceState.Stale)
            {
                hint = "Container state is stale. Operations wait for a fresh Docker report.";
            }
            else if (state is null)
            {
                hint = "Docker did not report this container. Operations are disabled.";
            }
            else if (state == "running")
            {
                canCrash = true;
                hint = "Crash stops the selected worker container while the coordinator still waits for its heartbeat.";
            }
            else if (state is "exited" or "created" or "dead")
            {
                canRestart = true;
                hint = "Restart starts the selected worker container and waits for coordinator registration.";
            }
            else
            {
                hint = $"No crash or restart action is available while Docker reports the container as {state}.";
            }

            return new LiveNodeDetails(id, WorkerTitle(id), id,
                containerValue, containerTone, containerDetail,
                "Coordinator registration", secondValue, secondTone, secondDetail,
                "Coordinator assignment", thirdValue, thirdTone, thirdDetail,
                true, canCrash, canRestart, hint);
        }

        if (id == "client")
        {
            string secondValue, secondDetail, thirdValue, thirdDetail;
            LiveTone secondTone, thirdTone;
            if (coordinator.State == SourceState.Unknown)
            {
                secondValue = thirdValue = "unknown";
                secondTone = thirdTone = LiveTone.Warning;
                secondDetail = thirdDetail = UnknownCoordinatorDetail(coordinator);
            }
            else if (coordinator.State == SourceState.Stale)
            {
                secondValue = thirdValue = "stale";
                secondTone = thirdTone = LiveTone.Warning;
                secondDetail = StaleCoordinatorDetail(coordinator, $"showed {JobStatus(snapshot!)}");
                var attempt = snapshot!.Attempt > 0 ? $"showed {AttemptDescription(snapshot)}" : "showed no attempt yet";
                thirdDetail = StaleCoordinatorDetail(coordinator, attempt);
            }
            else
            {
                secondValue = JobStatus(snapshot!);
                secondTone = IsWorking(snapshot!.Status) ? LiveTone.Active : LiveTone.Neutral;
                secondDetail = FreshCoordinatorDetail(coordinator);
                thirdValue = snapshot.Attempt > 0 ? AttemptDescription(snapshot) : "none";
                thirdTone = LiveTone.Neutral;
                thirdDetail = FreshCoordinatorDetail(coordinator);
            }

            return new LiveNodeDetails(id, "Client", "client",
                containerValue, containerTone, containerDetail,
                "Coordinator job status", secondValue, secondTone, secondDetail,
                "Latest attempt", thirdValue, thirdTone, thirdDetail,
                false, false, false, "Select a worker to crash or restart it.");
        }

        string jobValue, jobDetail;
        LiveTone jobTone;
        string registeredValue, registeredDetail;
        LiveTone registeredTone;
        if (coordinator.State == SourceState.Unknown)
        {
            jobValue = registeredValue = "unknown";
            jobTone = registeredTone = LiveTone.Warning;
            jobDetail = registeredDetail = UnknownCoordinatorDetail(coordinator);
        }
        else if (coordinator.State == SourceState.Stale)
        {
            jobValue = registeredValue = "stale";
            jobTone = registeredTone = LiveTone.Warning;
            jobDetail = StaleCoordinatorDetail(coordinator, $"showed {JobStatus(snapshot!)}");
            var last = snapshot!.Online.Length == 0
                ? "listed no registered workers"
                : $"listed {snapshot.Online.Length} of {_workers.Length} registered: {string.Join(", ", snapshot.Online)}";
            registeredDetail = StaleCoordinatorDetail(coordinator, last);
        }
        else
        {
            jobValue = JobStatus(snapshot!);
            jobTone = IsWorking(snapshot!.Status) ? LiveTone.Active : LiveTone.Neutral;
            jobDetail = FreshCoordinatorDetail(coordinator);
            registeredValue = $"{snapshot.Online.Length} of {_workers.Length} registered";
            registeredTone = snapshot.Online.Length >= _workers.Length ? LiveTone.Neutral : LiveTone.Warning;
            var listed = snapshot.Online.Length == 0 ? "none listed" : string.Join(", ", snapshot.Online);
            registeredDetail = $"{FreshCoordinatorDetail(coordinator)} · {listed}";
        }

        return new LiveNodeDetails(id, "Coordinator", "coordinator",
            containerValue, containerTone, containerDetail,
            "Coordinator status", jobValue, jobTone, jobDetail,
            "Registered workers", registeredValue, registeredTone, registeredDetail,
            false, false, false, "Select a worker to crash or restart it.");
    }

    public string DescribeStatus(long now)
    {
        var coordinator = CoordinatorSource(now);
        var containers = ContainerSource(now);
        var snapshot = _snapshot;
        var lines = new List<string>();
        if (snapshot is null)
        {
            lines.Add("Live · Teaching   |   Coordinator observation unknown.");
        }
        else
        {
            var status = coordinator.State == SourceState.Fresh ? snapshot.Status : $"{snapshot.Status} (stale)";
            var job = snapshot.Job > 0 ? $"   |   J{snapshot.Job} / T1 / A{snapshot.Attempt}   {snapshot.Owner}" : "";
            lines.Add($"Live · Teaching   |   {status}{job}");
            var online = snapshot.Online.Length == 0 ? "none" : string.Join(", ", snapshot.Online);
            lines.Add(coordinator.State == SourceState.Fresh
                ? $"Coordinator sees registered: {online}"
                : $"Coordinator sees (last report, {FormatAge(coordinator.Age)} ago): {online}");
        }

        var warnings = new List<string>();
        if (coordinator.State == SourceState.Unknown) warnings.Add("coordinator state unknown");
        else if (coordinator.State == SourceState.Stale) warnings.Add($"coordinator state stale ({FormatAge(coordinator.Age)} ago)");
        if (containers.State == SourceState.Unknown) warnings.Add("container states unknown");
        else if (containers.State == SourceState.Stale) warnings.Add($"container states stale ({FormatAge(containers.Age)} ago)");
        if (warnings.Count > 0) lines.Add($"Observation: {string.Join("; ", warnings)}.");
        return string.Join("\n", lines);
    }

    public static IReadOnlyList<LiveNodeView> ReplayNodes(IReadOnlyList<string> workers)
    {
        var list = new List<LiveNodeView>(workers.Count + 2)
        {
            new("client", "Client", false, "Docker: not recorded", LiveTone.Neutral,
                "Status: not recorded", LiveTone.Neutral, "", LiveTone.Neutral),
            new("coordinator", "Coordinator", false, "Docker: not recorded", LiveTone.Neutral,
                "Status: not recorded", LiveTone.Neutral, "Registered: not recorded", LiveTone.Neutral)
        };
        foreach (var id in workers)
        {
            list.Add(new LiveNodeView(id, WorkerTitle(id), true,
                "Docker: not recorded", LiveTone.Neutral,
                "Coordinator: not recorded", LiveTone.Neutral,
                "Work: not recorded", LiveTone.Neutral));
        }

        return list;
    }

    private enum SourceState { Unknown, Fresh, Stale }

    private sealed record SourceInfo(SourceState State, TimeSpan Age, DateTimeOffset At, string? Note);

    private SourceInfo CoordinatorSource(long now)
    {
        if (_snapshot is null) return new(SourceState.Unknown, default, default, _snapshotError);
        var age = Age(now, _snapshotTicks);
        var tooOld = age > CoordinatorStaleAfter;
        if (_snapshotFailed || tooOld)
            return new(SourceState.Stale, age, _snapshotAt,
                _snapshotError ?? $"No new report for {CoordinatorStaleAfter.TotalSeconds:0} s.");
        return new(SourceState.Fresh, age, _snapshotAt, null);
    }

    private SourceInfo ContainerSource(long now)
    {
        if (_containers is null) return new(SourceState.Unknown, default, default, _containerError);
        var age = Age(now, _containerTicks);
        var tooOld = age > ContainerStaleAfter;
        if (_containerFailed || tooOld)
            return new(SourceState.Stale, age, _containerAt,
                _containerError ?? $"No new report for {ContainerStaleAfter.TotalSeconds:0} s.");
        return new(SourceState.Fresh, age, _containerAt, null);
    }

    private string? ContainerValueFor(string id) =>
        _containers is not null && _containers.TryGetValue(id, out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? raw.Trim().ToLowerInvariant()
            : null;

    private (string Text, LiveTone Tone) ContainerLine(string id, SourceInfo source)
    {
        if (source.State == SourceState.Unknown) return ("Docker: unknown", LiveTone.Warning);
        if (source.State == SourceState.Stale) return ("Docker: stale", LiveTone.Warning);
        var state = ContainerValueFor(id);
        return state is null
            ? ("Docker: unknown", LiveTone.Warning)
            : ($"Docker: {state}", ContainerToneFor(state));
    }

    private static LiveTone ContainerToneFor(string state) => state switch
    {
        "running" => LiveTone.Neutral,
        "exited" or "dead" => LiveTone.Failure,
        _ => LiveTone.Warning
    };

    private static bool IsWorking(string status) => status is "Assigned" or "Running";

    private static string JobStatus(LiveSnapshot snapshot) =>
        snapshot.Job > 0 ? $"J{snapshot.Job} / T1 / {snapshot.Status}" : snapshot.Status;

    private static string AttemptDescription(LiveSnapshot snapshot) =>
        snapshot.Owner is { } owner ? $"A{snapshot.Attempt} · {owner}" : $"A{snapshot.Attempt}";

    private static string WorkValue(LiveSnapshot snapshot, string id)
    {
        if (snapshot.Owner != id) return "No assignment";
        var status = snapshot.Status switch
        {
            "Assigned" => "assigned",
            "Running" => "running",
            "Accepted" or "AwaitingLateReply" => "accepted",
            _ => snapshot.Status.ToLowerInvariant()
        };
        return $"J{snapshot.Job} / A{snapshot.Attempt} {status}";
    }

    private static LiveTone WorkTone(LiveSnapshot snapshot, string id) =>
        snapshot.Owner == id && IsWorking(snapshot.Status) ? LiveTone.Active : LiveTone.Neutral;

    private static string FreshCoordinatorDetail(SourceInfo source) =>
        $"Fresh · {CoordinatorSourceName} · {FormatAge(source.Age)} ago ({FormatAt(source.At)})";

    private static string UnknownCoordinatorDetail(SourceInfo source) =>
        $"Unknown · no {CoordinatorSourceName} report yet{NoteSuffix(source.Note)}";

    private static string StaleCoordinatorDetail(SourceInfo source, string last) =>
        $"Stale · last coordinator report {FormatAge(source.Age)} ago ({FormatAt(source.At)}) {last}{NoteSuffix(source.Note)}";

    private static string NoteSuffix(string? note) => string.IsNullOrWhiteSpace(note) ? "" : $" · {note}";

    private static TimeSpan Age(long now, long ticks)
    {
        if (ticks == 0) return TimeSpan.Zero;
        var age = Stopwatch.GetElapsedTime(ticks, now);
        return age > TimeSpan.Zero ? age : TimeSpan.Zero;
    }

    private static string FormatAge(TimeSpan age) =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.0} s", Math.Max(0, age.TotalSeconds));

    private static string FormatAt(DateTimeOffset at) =>
        at.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " UTC";

    private static string CleanError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "Observation failed.";
        var text = error.Trim().ReplaceLineEndings(" ");
        return text.Length <= 150 ? text : text[..147] + "…";
    }

    private static string WorkerTitle(string id)
    {
        var dash = id.LastIndexOf('-');
        return dash >= 0 && int.TryParse(id[(dash + 1)..], out var number) ? $"Worker {number}" : id;
    }
}
