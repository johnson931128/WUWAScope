using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using WUWAScope.Docker;

namespace WUWAScope.App.Views;

public partial class TeachingWindow : Window
{
    private readonly TeachingRun _run;
    private readonly RunJournal _journal;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private LiveSnapshot? _snapshot;
    private CancellationTokenSource? _operation;
    private bool _live, _reading, _closing, _leave;
    private string? _stopped;

    public TeachingWindow() : this([1, 2, 3], 650, true) { }

    public TeachingWindow(IReadOnlyList<int> numbers, int duration, bool valid)
    {
        InitializeComponent();
        _run = new TeachingRun(numbers, duration);
        _journal = new(_run.Id, _run.Workers.ToArray(), duration);
        Identity.Text = _run.Id;
        Design.Text = $"Client → Coordinator → {string.Join(", ", _run.Workers)}   ·   T1: {duration} ms";
        State.Text = valid ? "Draft · Deploy to run separate services on this computer."
            : "Reconnect every worker in the draft before deploying.";
        Deploy.IsEnabled = valid;
        _timer.Tick += async (_, _) =>
        {
            if (_reading || !_live || _operation != null) return;
            _reading = true;
            try { await Observe(default); }
            catch (Exception ex)
            {
                _snapshot = null;
                State.Text = $"Observation unavailable · {ex.Message}";
                if (!_journal.Gap)
                {
                    _journal.Gap = true;
                    Save();
                }
            }
            finally { _reading = false; UpdateControls(); }
        };
        Closing += (_, e) =>
        {
            if (_leave || (!_run.NeedsCleanup && _operation is null && !_reading)) return;
            e.Cancel = true;
            _closing = true;
            _timer.Stop();
            if (_operation != null) _operation.Cancel();
            else if (!_reading) Dispatcher.UIThread.Post(() => StopRun(null, new RoutedEventArgs()));
        };
        Closed += (_, _) => { _timer.Stop(); _run.Dispose(); };
        UpdateControls();
    }

    private void UpdateControls()
    {
        var free = _operation is null;
        var ready = free && _live && _snapshot is { Status: "Ready" or "Replied", Online.Length: > 0 };
        Submit.IsEnabled = ready;
        Crash.IsEnabled = Delay.IsEnabled = ready && _snapshot!.Online.Length >= 2 && _stopped is null;
        Recover.IsEnabled = free && _live && _stopped != null;
        Clean.IsEnabled = free && _run.NeedsCleanup;
        Leave.IsEnabled = free;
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

    private async Task Observe(CancellationToken token)
    {
        var state = await _run.ReadAsync(token);
        _snapshot = state;
        var count = _journal.Events.Count;
        _journal.Observe(state);
        State.Text = $"Live · Teaching   |   {state.Status}   { (state.Job > 0 ? $"J{state.Job} / T1 / A{state.Attempt}   {state.Owner}" : "") }\n" +
                     $"Coordinator sees: {string.Join(", ", state.Online)}";
        if (_journal.Events.Count != count)
        {
            if (_stopped is not null && _journal.Events.Skip(count).Any(e => e.Kind == "lost" && e.Worker == _stopped))
                Log($"Coordinator timed out {_stopped} and requeued the task. Restart the worker when ready.");
            else Save();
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
            if (!_live) State.Text = _run.NeedsCleanup ? "Run incomplete · Clean up before closing." : "Check Docker Desktop and Linux containers.";
            Log(ex is OperationCanceledException ? "Operation cancelled or timed out." : ex.Message);
        }
        finally { _operation = null; UpdateControls(); }
    }

    private async void Start(object? sender, RoutedEventArgs e)
    {
        Deploy.IsEnabled = Review.IsEnabled = false;
        await Execute(async token =>
        {
            Log("Deployment requested.");
            await _run.DeployAsync(new Progress<string>(text => State.Text = text), token);
            _live = true;
            _timer.Start();
            Log("All workers registered.");
            await Observe(token);
        }, 600);
        Deploy.IsEnabled = Review.IsEnabled = !_run.NeedsCleanup;
    }

    private async void Send(object? sender, RoutedEventArgs e)
    {
        await Execute(async token =>
        {
            Log(sender == Delay ? "Hold A1 until a retry succeeds." : sender == Crash ? "Crash requested after start." : "Submit requested.");
            await _run.SubmitAsync(token, sender == Delay);
            await Observe(token);
            if (sender != Crash) return;
            while (_snapshot?.Status is "Queued" or "Assigned")
            {
                await Task.Delay(45, token);
                await Observe(token);
            }
            if (_snapshot is not { Status: "Running", Owner: { } id } target)
            {
                Log("Fault missed: no running attempt observed.");
                return;
            }
            Log($"Killing {id} during J{target.Job} / A{target.Attempt}.");
            await _run.ChangeWorkerAsync(id, true, token);
            _stopped = id;
            Log($"Docker killed {id}. Waiting for the coordinator timeout.");
            await Observe(token);
            if (_journal.Events.Any(x => x.Job == target.Job && x.Attempt == target.Attempt && x.Kind == "accept"))
                Log($"Fault missed: result already accepted. Restart {id}.");
        });
    }

    private async void Restart(object? sender, RoutedEventArgs e)
    {
        if (_stopped is not { } id) return;
        await Execute(async token =>
        {
            var before = _journal.Events.Count;
            await _run.ChangeWorkerAsync(id, false, token);
            Log($"Docker started {id}. Waiting for registration.");
            do
            {
                await Task.Delay(300, token);
                await Observe(token);
            } while (!_journal.Events.Skip(before).Any(x => x.Message == $"{id} registered."));
            _stopped = null;
            Log($"{id} registered again.");
        });
    }

    private void LeaveRun(object? sender, RoutedEventArgs e)
    {
        _leave = true;
        Log($"Cleanup incomplete. Left project {_run.Id} for manual cleanup.");
        Close();
    }

    private async void StopRun(object? sender, RoutedEventArgs e)
    {
        _closing = false;
        _timer.Stop();
        _live = false;
        await Execute(async token =>
        {
            Log("Removing this run’s containers, network and image…");
            try { await _run.CleanupAsync(token); }
            catch
            {
                Leave.IsVisible = true;
                Foot.Text = $"Cleanup incomplete. Retry Stop & clean up for {_run.Id}.";
                throw;
            }
            Log("Cleanup completed.");
            Leave.IsVisible = false;
            Foot.Text = "Recording saved locally.";
            State.Text = "Stopped · Recording available for review.";
            Review.IsEnabled = true;
        }, 90);
        if (sender is null && !_run.NeedsCleanup) Close();
    }

    private async void OpenRecording(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(RunJournal.Folder);
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open a teaching run", SuggestedStartLocation =
                    await StorageProvider.TryGetFolderFromPathAsync(new Uri(RunJournal.Folder))
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            var journal = await JsonSerializer.DeserializeAsync<RunJournal>(stream) ?? throw new InvalidDataException();
            if (journal.Template != "task-scheduling/teaching-v1" || journal.Events is null || journal.Actions is null ||
                journal.Workers is not { Length: >= 1 and <= 6 } || string.IsNullOrWhiteSpace(journal.Id))
                throw new InvalidDataException("Choose a Task Scheduling recording.");
            var text = journal.Describe();
            Design.Text = $"{string.Join(", ", journal.Workers)}   ·   T1: {journal.DurationMs} ms";
            Identity.Text = journal.Id;
            History.Text = text;
            State.Text = "Replay · Teaching Docker · Read-only event history";
            Notice.Text = journal.Gap ? "Observation gap recorded." : "";
            Actions.IsVisible = Clean.IsVisible = false;
            Foot.Text = "Close to return to the design.";
        }
        catch (Exception ex) { Notice.Text = $"Cannot open recording: {ex.Message}"; }
    }
}
