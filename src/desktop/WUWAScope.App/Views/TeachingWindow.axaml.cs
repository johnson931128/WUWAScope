using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using WUWAScope.App.ViewModels;
using WUWAScope.Docker;

namespace WUWAScope.App.Views;

public partial class TeachingWindow : Window
{
    private readonly TeachingRun _run;
    private readonly RunJournal _journal;
    private readonly LiveTeachingViewModel _view;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly HashSet<string> _stopped = [];
    private readonly HashSet<(int Job, int Attempt, string Worker)> _faultChecks = [];
    private CancellationTokenSource? _operation;
    private bool _live, _reading, _closing, _leave, _replay, _opening, _valid, _canDeploy;
    private long _lastContainerAttemptTicks;
    private string? _selectedId;

    public TeachingWindow() : this([1, 2, 3], 650, true) { }

    public TeachingWindow(IReadOnlyList<int> numbers, int duration, bool valid)
    {
        InitializeComponent();
        _run = new TeachingRun(numbers, duration);
        _journal = new(_run.Id, _run.Workers.ToArray(), duration);
        _view = new(_run.Workers);
        _valid = valid;
        _canDeploy = valid;
        Identity.Text = $"Run ID {_run.Id}";
        Design.Text = $"Instances: client, coordinator, {string.Join(", ", _run.Workers)}   ·   T1: {duration} ms";
        State.Text = valid ? "Draft · Deploy to run separate services on this computer."
            : "Reconnect every worker in the draft before deploying.";
        RuntimeBadge.Text = "TEACHING DOCKER · DRAFT";
        Topology.NodeSelected += OnNodeSelected;
        _timer.Tick += OnTick;
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _timer.Stop();
            Topology.NodeSelected -= OnNodeSelected;
            _run.Dispose();
        };
        RefreshView();
        UpdateControls();
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_reading || !_live || _operation != null || _replay) return;
        RefreshView();
        UpdateControls();
        if (_reading || !_live || _operation != null || _replay) return;

        _reading = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var readContainers = _lastContainerAttemptTicks == 0 ||
                Stopwatch.GetElapsedTime(_lastContainerAttemptTicks) >= TimeSpan.FromMilliseconds(900);
            await Observe(timeout.Token, readContainers);
        }
        finally
        {
            _reading = false;
            if (!_replay)
            {
                RefreshView();
                UpdateControls();
            }
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_leave || (!_run.NeedsCleanup && _operation is null && !_reading && !_opening)) return;
        e.Cancel = true;
        _closing = true;
        _timer.Stop();
        if (_operation != null) _operation.Cancel();
        else if (!_reading && !_opening) Dispatcher.UIThread.Post(() => StopRun(null, new RoutedEventArgs()));
    }

    private void OnNodeSelected(string id)
    {
        if (_replay) return;
        _selectedId = id;
        RefreshView();
        UpdateControls();
    }

    private void RefreshView()
    {
        if (_replay) return;
        var now = Stopwatch.GetTimestamp();
        Topology.Nodes = _view.BuildNodes(now);
        Topology.SelectedNodeId = _selectedId;
        UpdateInspector(now);
        if (_live) State.Text = _view.DescribeStatus(now);
    }

    private void UpdateInspector(long now)
    {
        var details = _view.Details(_selectedId, now);
        if (details is null)
        {
            InspectorEmpty.IsVisible = true;
            InspectorBody.IsVisible = false;
            return;
        }

        InspectorEmpty.IsVisible = false;
        InspectorBody.IsVisible = true;
        InspectorTitle.Text = details.Title;
        InspectorSubtitle.Text = details.Subtitle;
        ContainerValue.Text = details.ContainerValue;
        ContainerValue.Foreground = LiveBrushes.For(details.ContainerTone);
        ContainerDetail.Text = details.ContainerDetail;
        ContainerDetail.Foreground = DetailBrush(details.ContainerTone);
        CoordinatorLabel.Text = details.SecondLabel;
        CoordinatorValue.Text = details.SecondValue;
        CoordinatorValue.Foreground = LiveBrushes.For(details.SecondTone);
        CoordinatorDetail.Text = details.SecondDetail;
        CoordinatorDetail.Foreground = DetailBrush(details.SecondTone);
        WorkRow.IsVisible = details.ThirdLabel is not null;
        if (details.ThirdLabel is not null)
        {
            WorkLabel.Text = details.ThirdLabel;
            WorkValue.Text = details.ThirdValue ?? "";
            WorkValue.Foreground = LiveBrushes.For(details.ThirdTone);
            WorkDetail.Text = details.ThirdDetail;
            WorkDetail.Foreground = DetailBrush(details.ThirdTone);
        }

        WorkerActions.IsVisible = details.IsWorker;
        ActionHint.Text = details.Hint;
    }

    private static IBrush DetailBrush(LiveTone tone) =>
        tone is LiveTone.Warning or LiveTone.Failure ? LiveBrushes.For(tone) : LiveBrushes.NeutralBrush;

    private void UpdateControls()
    {
        var now = Stopwatch.GetTimestamp();
        var free = _operation is null && !_opening;
        var live = _live && !_replay;
        var details = _view.Details(_selectedId, now);

        Deploy.IsEnabled = free && !_replay && !_live && _canDeploy && !_run.NeedsCleanup && _valid;
        Submit.IsEnabled = free && live && _view.CanSubmit(now);
        Crash.IsEnabled = Delay.IsEnabled = free && live && _stopped.Count == 0 && _view.CanAutomateCrash(now);
        var selectedWorker = live && free && details is { IsWorker: true };
        CrashSelected.IsEnabled = selectedWorker && details is { CanCrash: true };
        RestartSelected.IsEnabled = selectedWorker && details is { CanRestart: true };
        Review.IsEnabled = free && !_live && !_run.NeedsCleanup;
        Clean.IsEnabled = free && !_replay && _run.NeedsCleanup;
        Leave.IsEnabled = free && !_replay;

        if (details is { IsWorker: true })
        {
            ActionHint.Text = !_live ? "No live run is deployed. Worker actions are unavailable."
                : _operation != null || _opening ? "Another action is in progress."
                : details.Hint;
        }
        else if (details is not null)
        {
            ActionHint.Text = details.Hint;
        }

        if (_closing && free && !_reading)
        {
            if (_run.NeedsCleanup) StopRun(null, new RoutedEventArgs());
            else Close();
        }
    }

    private void Save()
    {
        History.Text = _journal.Describe();
        try { _journal.Save(); }
        catch (Exception ex) { Foot.Text = $"Recording not saved: {ex.Message}"; }
    }

    private void Log(string message)
    {
        Notice.Text = message;
        _journal.Actions.Add($"{DateTime.UtcNow:HH:mm:ss.fff}   {message}");
        Save();
    }

    private async Task Observe(CancellationToken token, bool readContainers)
    {
        var coordinator = ReadCoordinatorAsync(token);
        var containers = readContainers ? ReadContainersAsync(token) : Task.CompletedTask;
        await Task.WhenAll(coordinator, containers);
        if (_replay) return;
        RefreshView();
        UpdateControls();
    }

    private async Task ReadCoordinatorAsync(CancellationToken token)
    {
        try
        {
            var state = await _run.ReadAsync(token);
            var ticks = Stopwatch.GetTimestamp();
            var at = DateTimeOffset.UtcNow;
            _view.ApplyCoordinator(state, ticks, at);

            var before = _journal.Events.Count;
            var gapBefore = _journal.Gap;
            _journal.Observe(state);
            var added = _journal.Events.Skip(before).ToArray();
            var saved = false;
            var timedOut = added
                .Where(e => e.Kind == "lost" && e.Worker is not null && _stopped.Contains(e.Worker))
                .Select(e => e.Worker!)
                .Distinct()
                .ToArray();
            foreach (var worker in timedOut)
            {
                Log($"Coordinator timed out {worker} and requeued the task. Restart the worker when ready.");
                saved = true;
            }

            foreach (var id in _stopped.ToArray())
            {
                if (!added.Any(e => e.Message == $"{id} registered.")) continue;
                _stopped.Remove(id);
                if (_operation is null)
                {
                    Log($"{id} registered with the coordinator again after the restart wait ended.");
                    saved = true;
                }
            }

            foreach (var check in _faultChecks.ToArray())
            {
                if (!added.Any(e => e.Kind == "accept" && e.Job == check.Job && e.Attempt == check.Attempt))
                    continue;
                _faultChecks.Remove(check);
                Log($"Fault missed: J{check.Job} / A{check.Attempt} was accepted before {check.Worker} stopped reporting. Restart {check.Worker} when ready.");
                saved = true;
            }

            if (!saved && (added.Length > 0 || _journal.Gap != gapBefore)) Save();
        }
        catch (Exception ex)
        {
            _view.MarkCoordinatorFailed(ex is OperationCanceledException
                ? "Coordinator observation timed out."
                : ex.Message);
            if (_live && !_journal.Gap)
            {
                _journal.Gap = true;
                Save();
            }
        }
    }

    private void WatchFault(string worker, int job, int attempt)
    {
        if (_journal.Events.Any(x => x.Kind == "accept" && x.Job == job && x.Attempt == attempt))
        {
            Log($"Fault missed: J{job} / A{attempt} was already accepted before {worker} could be stopped. Restart {worker} when ready.");
            return;
        }

        _faultChecks.Add((job, attempt, worker));
    }

    private async Task ReadContainersAsync(CancellationToken token)
    {
        _lastContainerAttemptTicks = Stopwatch.GetTimestamp();
        try
        {
            var states = await _run.ReadContainerStatesAsync(token);
            _view.ApplyContainers(states, Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _view.MarkContainersFailed(ex is OperationCanceledException
                ? "Docker observation timed out."
                : ex.Message);
        }
        finally
        {
            _lastContainerAttemptTicks = Stopwatch.GetTimestamp();
        }
    }

    private async Task Execute(Func<CancellationToken, Task> action, int seconds = 20)
    {
        if (_operation != null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        _operation = timeout;
        UpdateControls();
        try
        {
            while (_reading) await Task.Delay(40, timeout.Token);
            await action(timeout.Token);
        }
        catch (Exception ex)
        {
            if (_live) _journal.Gap = true;
            if (!_live)
                State.Text = _run.NeedsCleanup
                    ? "Run incomplete · Clean up before closing."
                    : "Check Docker Desktop and Linux containers.";
            Log(ex is OperationCanceledException ? "Operation cancelled or timed out." : ex.Message);
        }
        finally
        {
            _operation = null;
            if (!_replay)
            {
                RefreshView();
                UpdateControls();
            }
        }
    }

    private async void Start(object? sender, RoutedEventArgs e)
    {
        if (!_valid || _live || _replay || _opening || _operation != null || _run.NeedsCleanup) return;
        _canDeploy = false;
        UpdateControls();
        var succeeded = false;
        await Execute(async token =>
        {
            Log("Deployment requested.");
            await _run.DeployAsync(new Progress<string>(text => State.Text = text), token);
            _live = true;
            succeeded = true;
            _timer.Start();
            RuntimeBadge.Text = "LIVE · TEACHING";
            Log("All workers registered.");
            await Observe(token, readContainers: true);
        }, 600);
        if (!succeeded && !_run.NeedsCleanup)
        {
            _canDeploy = _valid;
            RuntimeBadge.Text = "TEACHING DOCKER · DRAFT";
        }
        else if (!succeeded)
        {
            RuntimeBadge.Text = "CLEANUP NEEDED · TEACHING";
        }
        UpdateControls();
    }

    private async void Send(object? sender, RoutedEventArgs e)
    {
        if (_replay || _opening || _operation != null) return;
        var isDelay = sender == Delay;
        var isCrash = sender == Crash;
        await Execute(async token =>
        {
            Log(isDelay ? "Hold A1 until a retry succeeds." : isCrash ? "Submit & crash requested." : "Submit requested.");
            await _run.SubmitAsync(token, isDelay);
            await Observe(token, readContainers: false);
            if (!isCrash) return;

            while (_view.FreshSnapshot(Stopwatch.GetTimestamp()) is { Status: "Queued" or "Assigned" })
            {
                await Task.Delay(45, token);
                await Observe(token, readContainers: false);
            }

            var snapshot = _view.FreshSnapshot(Stopwatch.GetTimestamp());
            if (snapshot is not { Status: "Running", Owner: { } id } target)
            {
                Log(snapshot is null
                    ? "Fault missed: coordinator observation was unavailable."
                    : "Fault missed: no running attempt observed.");
                return;
            }

            if (!_run.Workers.Contains(id))
            {
                Log($"Fault missed: coordinator reported unknown worker {id}.");
                return;
            }

            Log($"Crash requested for {id} during J{target.Job} / A{target.Attempt}.");
            await _run.ChangeWorkerAsync(id, true, token);
            _stopped.Add(id);
            Log($"Docker stopped the container for {id}.");
            WatchFault(id, target.Job, target.Attempt);
            await Observe(token, readContainers: true);
        });
    }

    private async void CrashSelectedWorker(object? sender, RoutedEventArgs e)
    {
        if (_replay || _opening || _operation != null || _selectedId is not { } id || !_run.Workers.Contains(id)) return;
        var details = _view.Details(id, Stopwatch.GetTimestamp());
        if (details is not { IsWorker: true, CanCrash: true }) return;
        await Execute(async token =>
        {
            var snapshot = _view.FreshSnapshot(Stopwatch.GetTimestamp());
            var busy = snapshot is { Owner: { } owner } && owner == id &&
                       (snapshot.Status is "Running" or "Assigned");
            var context = busy
                ? snapshot!.Status == "Running"
                    ? $" during J{snapshot!.Job} / A{snapshot.Attempt} (running)"
                    : $" while J{snapshot!.Job} / A{snapshot.Attempt} was assigned"
                : "";
            Log($"Crash requested for {id}{context}.");
            await _run.ChangeWorkerAsync(id, true, token);
            _stopped.Add(id);
            Log($"Docker stopped the container for {id}. Waiting for the coordinator.");
            if (busy) WatchFault(id, snapshot!.Job, snapshot.Attempt);
            await Observe(token, readContainers: true);
        }, 30);
    }

    private async void RestartSelectedWorker(object? sender, RoutedEventArgs e)
    {
        if (_replay || _opening || _operation != null || _selectedId is not { } id || !_run.Workers.Contains(id)) return;
        var details = _view.Details(id, Stopwatch.GetTimestamp());
        if (details is not { IsWorker: true, CanRestart: true }) return;
        await Execute(async token =>
        {
            var before = _journal.Events.Count;
            Log($"Restart requested for {id}.");
            await _run.ChangeWorkerAsync(id, false, token);
            Log($"Docker started the container for {id}. Waiting for coordinator registration.");
            await Observe(token, readContainers: true);
            while (!_journal.Events.Skip(before).Any(x => x.Message == $"{id} registered."))
            {
                await Task.Delay(300, token);
                await Observe(token, readContainers: false);
            }

            _stopped.Remove(id);
            Log($"{id} registered again.");
            await Observe(token, readContainers: true);
        }, 25);
    }

    private void LeaveRun(object? sender, RoutedEventArgs e)
    {
        if (_replay || _opening || _operation != null) return;
        _leave = true;
        Log($"Cleanup incomplete. Left project {_run.Id} for manual cleanup.");
        Close();
    }

    private async void StopRun(object? sender, RoutedEventArgs e)
    {
        if (_replay || _opening || _operation != null) return;
        _closing = false;
        _timer.Stop();
        _live = false;
        RuntimeBadge.Text = "STOPPING · TEACHING";
        _view.StopObserving("Observation stopped for cleanup.");
        State.Text = "Stopping this run and removing its containers…";
        if (!_replay)
        {
            RefreshView();
            UpdateControls();
        }

        await Execute(async token =>
        {
            _view.StopObserving("Observation stopped for cleanup.");
            RefreshView();
            Log("Removing this run's containers, network and image…");
            try { await _run.CleanupAsync(token); }
            catch
            {
                Leave.IsVisible = true;
                Foot.Text = $"Cleanup incomplete. Retry Stop & clean up for {_run.Id}.";
                throw;
            }

            _view.Clear();
            _stopped.Clear();
            _faultChecks.Clear();
            _lastContainerAttemptTicks = 0;
            Log("Cleanup completed.");
            Leave.IsVisible = false;
            Foot.Text = "Recording saved locally.";
            State.Text = "Stopped · Recording available for review.";
            RuntimeBadge.Text = "STOPPED · TEACHING";
        }, 90);
        if (_run.NeedsCleanup) RuntimeBadge.Text = "CLEANUP NEEDED · TEACHING";
        if (!_replay) RefreshView();
        UpdateControls();
        if (sender is null && !_run.NeedsCleanup) Close();
    }

    private async void OpenRecording(object? sender, RoutedEventArgs e)
    {
        if (_live || _opening || _operation != null || _run.NeedsCleanup) return;
        _opening = true;
        UpdateControls();
        try
        {
            Directory.CreateDirectory(RunJournal.Folder);
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open a teaching run",
                SuggestedStartLocation =
                    await StorageProvider.TryGetFolderFromPathAsync(new Uri(RunJournal.Folder))
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            var journal = await JsonSerializer.DeserializeAsync<RunJournal>(stream) ?? throw new InvalidDataException();
            if (journal.Template != "task-scheduling/teaching-v1" || journal.Events is null || journal.Actions is null ||
                journal.Workers is not { Length: >= 1 and <= 6 } || string.IsNullOrWhiteSpace(journal.Id))
                throw new InvalidDataException("Choose a Task Scheduling recording.");

            _replay = true;
            _timer.Stop();
            _view.Clear();
            _stopped.Clear();
            _faultChecks.Clear();
            _selectedId = null;
            Identity.Text = $"Recording {journal.Id} · {journal.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC";
            Design.Text = $"Instances: client, coordinator, {string.Join(", ", journal.Workers)}   ·   T1: {journal.DurationMs} ms";
            RuntimeBadge.Text = "REPLAY · TEACHING";
            DiagramCaption.Text = "Replay shows the recorded instances only. Container and coordinator observations are not replayed.";
            Topology.Nodes = LiveTeachingViewModel.ReplayNodes(journal.Workers);
            Topology.SelectedNodeId = null;
            Topology.IsHitTestVisible = false;
            Topology.Focusable = false;
            InspectorPanel.IsVisible = false;
            ReplayPanel.IsVisible = true;
            Actions.IsVisible = false;
            Clean.IsVisible = false;
            Leave.IsVisible = false;
            History.Text = journal.Describe();
            State.Text = "Replay · Teaching Docker · Read-only event history";
            Notice.Text = journal.Gap ? "Observation gap recorded." : "";
            Foot.Text = "Close to return to the design.";
        }
        catch (Exception ex)
        {
            Notice.Text = $"Cannot open recording: {ex.Message}";
        }
        finally
        {
            _opening = false;
            UpdateControls();
        }
    }
}
