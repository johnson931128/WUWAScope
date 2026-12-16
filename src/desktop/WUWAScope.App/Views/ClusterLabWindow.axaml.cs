using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using WUWAScope.Docker;

namespace WUWAScope.App.Views;

public partial class ClusterLabWindow : Window
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DeployTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(45);
    private readonly IClusterLab _lab;
    private readonly string _templateId;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly List<EvidenceEvent> _events = [];
    private readonly Dictionary<string, Button> _buttons = new(StringComparer.Ordinal);
    private LabNode[] _nodes = [];
    private string? _selected, _written, _valueBeforeStop, _writtenWhileStopped, _stopped;
    private DateTimeOffset? _observedAt;
    private CancellationTokenSource? _operationCancellation;
    private Task<bool>? _activeTask;
    private int? _stopRef, _stoppedWriteRef, _restartRef, _getRef;
    private bool _deployed, _busy, _stopAttempted, _restarted, _verified;
    private bool _observationFailed, _checkInvalidated;
    private bool _closeRequested, _closeAllowed, _disposed;
    private bool _userCancelled;
    private int _sequence;

    public ClusterLabWindow(IClusterLab lab, string templateId)
    {
        _lab = lab;
        _templateId = string.IsNullOrWhiteSpace(templateId)
            ? throw new ArgumentException("A template ID is required.", nameof(templateId))
            : templateId;
        if (lab.Services.Count < 2 || lab.Services.Count > 6)
            throw new ArgumentException("The shared primary/replica topology supports two to six nodes.", nameof(lab));

        InitializeComponent();
        Heading.Text = lab.Title;
        Title = $"{lab.Title} · Native Docker";
        Identity.Text = $"Run {_lab.Id} · {_lab.Image}";
        Instructions.Text = "Write an initial value to the primary. Stop a replica, write a DIFFERENT value while it is stopped, restart that same replica, then verify by reading from it.";
        BuildTopology();
        _selected = lab.Services[0];
        Closed += OnClosed;
        Closing += OnClosing;
        _timer.Tick += OnTimerTick;
        SetEvent("Action", _lab.Title, "Window opened; no deployment command sent.");
        Render();
        _timer.Start();
    }

    public ClusterLabWindow() : this(new RedisLab(), "redis-primary-replicas-v1") { }

    private void BuildTopology()
    {
        var replicaCount = _lab.Services.Count - 1;
        for (var index = 0; index < replicaCount; index++)
            Topology.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        var links = new Canvas { IsHitTestVisible = false };
        Grid.SetRowSpan(links, 3);
        Topology.Children.Add(links);
        Topology.SizeChanged += (_, _) => DrawBranches(links, replicaCount);

        AddNode(_lab.Services[0], 0, 0, replicaCount, primary: true);
        for (var replica = 0; replica < replicaCount; replica++)
            AddNode(_lab.Services[replica + 1], 2, replica, 1, primary: false);
    }

    private void AddNode(string service, int row, int column, int columnSpan, bool primary)
    {
        var button = new Button
        {
            Classes = { "node" },
            MinWidth = 150,
            MinHeight = 78,
            MaxWidth = primary ? 360 : 280,
            HorizontalAlignment = primary ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch
        };
        _buttons.Add(service, button);
        button.Click += (_, _) =>
        {
            if (_busy) return;
            _selected = service;
            Render();
        };
        AutomationProperties.SetName(button, $"Select {service}");
        ToolTip.SetTip(button, $"Select {service} for details and supported operations");
        Grid.SetRow(button, row);
        Grid.SetColumn(button, column);
        Grid.SetColumnSpan(button, columnSpan);
        Topology.Children.Add(button);
    }

    private void DrawBranches(Canvas links, int replicaCount)
    {
        links.Children.Clear();
        var width = Topology.Bounds.Width;
        var height = Topology.Bounds.Height;
        if (width <= 0 || height <= 0) return;
        var stroke = new SolidColorBrush(Color.Parse("#475569"));
        var centerX = width / 2;
        var topY = Topology.RowDefinitions[0].ActualHeight;
        var branchY = topY + Topology.RowDefinitions[1].ActualHeight / 2;
        var bottomY = topY + Topology.RowDefinitions[1].ActualHeight;
        AddLine(links, centerX, topY, centerX, branchY, stroke);
        var firstX = width / (replicaCount * 2);
        var lastX = width - firstX;
        if (replicaCount > 1) AddLine(links, firstX, branchY, lastX, branchY, stroke);
        for (var index = 0; index < replicaCount; index++)
        {
            var x = width * (index + 0.5) / replicaCount;
            AddLine(links, x, branchY, x, bottomY, stroke);
        }
    }

    private static void AddLine(Canvas links, double x1, double y1, double x2, double y2, IBrush stroke) =>
        links.Children.Add(new Avalonia.Controls.Shapes.Line
        {
            StartPoint = new Point(x1, y1),
            EndPoint = new Point(x2, y2),
            Stroke = stroke,
            StrokeThickness = 1
        });

    private async void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_deployed || _busy) return;
        await RunOperationAsync("Poll observations", OperationTimeout, token => ObserveCoreAsync("Periodic observation", token), showProgress: false);
    }

    private async void OnDeploy(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Deploy", DeployTimeout, async token =>
        {
            var progress = new Progress<string>(SetNotice);
            await _lab.DeployAsync(progress, token);
            _deployed = true;
            SetEvent("Action", "Deploy", "Adapter reported deployment ready.");
            await ObserveCoreAsync("After deploy", token);
            SetNotice("Deployment ready.");
        });

    private async void OnWrite(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Write to primary", OperationTimeout, async token =>
        {
            if (_restarted && !_verified)
                throw new InvalidOperationException("Verify the restarted replica before writing again.");
            if (_stopped is not null && !_restarted && !IsObservedExited(_stopped))
                throw new InvalidOperationException("Wait for a fresh exited-container observation before writing while the replica is stopped.");
            var value = Value.Text ?? "";
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Enter a value first.");
            if (_stopped is not null && !_restarted && _valueBeforeStop is not null && value == _valueBeforeStop)
                throw new InvalidOperationException("Use a different value from the one written before stopping the replica.");
            var outcome = await _lab.WriteAsync(value, token);
            _written = value;
            if (_stopped is not null && !_restarted)
            {
                _writtenWhileStopped = value;
                _stoppedWriteRef = SetEvent("Write", _stopped, $"Primary write while selected replica was exited: {JsonSerializer.Serialize(value)}. {outcome}");
            }
            else
            {
                SetEvent("Write", "primary", $"Successful primary write: {JsonSerializer.Serialize(value)}. {outcome}");
            }
            if (_restarted && _verified)
            {
                _checkInvalidated = true;
                _writtenWhileStopped = null;
                Verdict.Text = "Inconclusive — a later primary write invalidated the recovery check.";
            }
            _verified = false;
            Verdict.Text = _stopped is null
                ? "Not started — stop a replica, write a new value while it is exited, restart it, then verify."
                : _restarted ? "Inconclusive — writing after restart invalidates this check."
                : "Inconclusive — latest stopped-period write recorded; restart and verify.";
            await ObserveCoreAsync("After write", token);
            SetNotice($"Wrote value to primary: {value}");
        });

    private async void OnRead(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Read selected", OperationTimeout, async token =>
        {
            var service = RequireSelection();
            var value = await _lab.ReadAsync(service, token);
            SetEvent("GET", service, $"Returned exact value {JsonSerializer.Serialize(value)}.");
            SetNotice($"Read from {service}: {value}");
        });

    private async void OnStop(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Stop selected replica", OperationTimeout, async token =>
        {
            var service = RequireSelection();
            if (_stopAttempted) throw new InvalidOperationException("Only one stop attempt is allowed in this run.");
            if (!_lab.CanStop(service)) throw new InvalidOperationException("Select a replica that can be stopped.");
            if (!IsObservedRunning(service)) throw new InvalidOperationException("The selected replica must have a fresh running-container observation.");
            _valueBeforeStop = _written;
            _stopAttempted = true;
            await _lab.StopAsync(service, token);
            _stopped = service;
            _restarted = false;
            _verified = false;
            _writtenWhileStopped = null;
            _stoppedWriteRef = _restartRef = _getRef = null;
            _stopRef = SetEvent("Stop", service, "Adapter completed selected-replica stop request.");
            Verdict.Text = "Inconclusive — waiting for Docker to report exited, then a new write, restart and read.";
            await ObserveCoreAsync("After stop", token);
        });

    private async void OnRestart(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Restart selected replica", OperationTimeout, async token =>
        {
            var service = RequireSelection();
            if (_stopped is null || service != _stopped)
                throw new InvalidOperationException("Select the stopped replica; the primary and other replica cannot be restarted for this check.");
            if (!IsObservedExited(service))
                throw new InvalidOperationException("Restart is available only after Docker reports the selected replica exited.");
            await _lab.RestartAsync(service, token);
            await WaitForContainerStateAsync(service, "running", token);
            _restarted = true;
            _restartRef = SetEvent("Restart", service, "Adapter restart completed and Docker reported running.");
            Verdict.Text = "Inconclusive — replica is running; read it to verify the stopped-period value.";
            await ObserveCoreAsync("After restart", token);
        });

    private async void OnVerify(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Verify recovered replica", OperationTimeout, async token =>
        {
            if (_stopped is null || _writtenWhileStopped is null || !_restarted)
                throw new InvalidOperationException("Stop a replica, write while Docker reports it exited, and restart that same replica first.");
            _selected = _stopped;
            if (!IsObservedRunning(_stopped))
                throw new InvalidOperationException("Wait for a fresh running-container observation before verification.");
            var actual = await _lab.ReadAsync(_stopped, token);
            _getRef = SetEvent("GET", _stopped, $"Recovered-replica read: {JsonSerializer.Serialize(actual)}.");
            _verified = true;
            var references = $"Refs: #{_stopRef}, #{_stoppedWriteRef}, #{_restartRef}, #{_getRef}.";
            Verdict.Text = actual == _writtenWhileStopped
                ? $"Passed — read matches the latest value written while {_stopped} was stopped. {references} One read is not a durability guarantee."
                : $"Failed — recovered replica read did not match the latest value written while stopped. {references}";
            SetNotice($"Verification read from {_stopped}: {actual}");
        });

    private async void OnRefresh(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Refresh observations", OperationTimeout, token => ObserveCoreAsync("Manual observation", token));

    private void OnCancelOperation(object? sender, RoutedEventArgs e)
    {
        _userCancelled = true;
        _operationCancellation?.Cancel();
    }

    private async void OnCleanup(object? sender, RoutedEventArgs e)
    {
        _timer.Stop();
        var cleaned = await RunOperationAsync("Cleanup", CleanupTimeout, async token =>
        {
            await _lab.CleanupAsync(token);
            SetEvent("Cleanup", _lab.Id, "Run-scoped cleanup completed.");
        });
        if (!cleaned) { _timer.Start(); return; }
        _closeAllowed = true;
        Close();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeAllowed) return;
        e.Cancel = true;
        if (_closeRequested) return;
        _closeRequested = true;
        _timer.Stop();
        _operationCancellation?.Cancel();
        if (_activeTask is { } active)
        {
            try { await active; }
            catch { /* Operation wrapper records failures. */ }
        }

        if (_lab.NeedsCleanup)
        {
        var cleaned = await RunOperationAsync("Cleanup on close", CleanupTimeout, async token =>
        {
            await _lab.CleanupAsync(token);
            SetEvent("Cleanup", _lab.Id, "Run-scoped cleanup completed on close.");
        }, allowClosing: true);
            if (!cleaned)
            {
                _closeRequested = false;
                Render();
                _timer.Start();
                return;
            }
        }

        _closeAllowed = true;
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _operationCancellation?.Cancel();
        DisposeOnce();
    }

    private void DisposeOnce()
    {
        if (_disposed) return;
        _disposed = true;
        _lab.Dispose();
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WUWAScope", "redis-evidence");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_lab.Id}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                runId = _lab.Id,
                templateId = _templateId,
                image = _lab.Image,
                savedAtUtc = DateTimeOffset.UtcNow,
                events = _events,
                verdict = Verdict.Text,
                evidenceReferences = new { stop = _stopRef, stoppedWrite = _stoppedWriteRef, restart = _restartRef, get = _getRef }
            }, new JsonSerializerOptions { WriteIndented = true }));
            SetNotice($"Evidence saved to {path}");
            SetEvent("Save evidence", path, "Evidence record saved separately.");
        }
        catch (Exception ex) { SetNotice($"Evidence save failed: {ex.Message}"); }
    }

    private async Task<bool> RunOperationAsync(
        string label,
        TimeSpan timeout,
        Func<CancellationToken, Task> action,
        bool allowClosing = false,
        bool showProgress = true)
    {
        if (_busy || (_closeRequested && !allowClosing) || _disposed) return false;
        _busy = true;
        _userCancelled = false;
        _operationCancellation = new CancellationTokenSource(timeout);
        if (showProgress) SetNotice($"{label}…");
        Render();
        var task = ExecuteOperationAsync(label, action, _operationCancellation.Token);
        _activeTask = task;
        return await task;
    }

    private async Task<bool> ExecuteOperationAsync(string label, Func<CancellationToken, Task> action, CancellationToken token)
    {
        await Task.Yield(); // Let RunOperationAsync publish the active task before close can observe it.
        try
        {
            await action(token);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var timedOut = !_closeRequested && !_userCancelled;
            SetEvent(timedOut ? "Timeout" : "Cancel", label, timedOut ? $"{label} timed out." : $"{label} was cancelled.");
            SetNotice(timedOut ? $"{label} timed out. Retry or clean up." : $"{label} cancelled.");
            if (label == "Verify recovered replica") Verdict.Text = $"Inconclusive — verification did not complete. Refs: #{_sequence}.";
            return false;
        }
        catch (Exception ex)
        {
            if (label.Contains("observation", StringComparison.OrdinalIgnoreCase) ||
                label.StartsWith("Poll", StringComparison.OrdinalIgnoreCase))
            {
                _observationFailed = true;
                Render();
            }
            SetEvent("Failure", label, ex.Message);
            SetNotice($"{label} failed: {ex.Message}");
            if (label is "Write to primary" or "Stop selected replica" or "Restart selected replica" or "Verify recovered replica")
            {
                _verified = false;
                Verdict.Text = $"Inconclusive — {label} did not complete successfully. Refs: #{_sequence}.";
            }
            return false;
        }
        finally
        {
            _busy = false;
            _operationCancellation?.Dispose();
            _operationCancellation = null;
            _activeTask = null;
            Render();
        }
    }

    private async Task ObserveCoreAsync(string reason, CancellationToken token)
    {
        try
        {
            _nodes = await _lab.ObserveAsync(token);
            _observationFailed = false;
        }
        catch
        {
            _observationFailed = true;
            Render();
            throw;
        }
        _observedAt = DateTimeOffset.UtcNow;
        foreach (var node in _nodes)
            SetEvent("Observation", node.Service,
                $"container={node.Container}; role={node.Role ?? "unknown"}; detail={node.Detail ?? "unknown"}; {node.Error ?? "report received"}");
        Render();
    }

    private async Task WaitForContainerStateAsync(string service, string expected, CancellationToken token)
    {
        while (true)
        {
            await ObserveCoreAsync("Wait for container state", token);
            if (string.Equals(GetNode(service)?.Container, expected, StringComparison.OrdinalIgnoreCase)) return;
            await Task.Delay(300, token);
        }
    }

    private LabNode? GetNode(string service) => _nodes.FirstOrDefault(node => node.Service == service);
    private bool IsObservedExited(string service) => FreshObservation() &&
        string.Equals(GetNode(service)?.Container, "exited", StringComparison.OrdinalIgnoreCase);
    private bool IsObservedRunning(string service) => FreshObservation() &&
        string.Equals(GetNode(service)?.Container, "running", StringComparison.OrdinalIgnoreCase);
    private bool FreshObservation() => _observedAt is { } at &&
        DateTimeOffset.UtcNow - at <= TimeSpan.FromSeconds(5);
    private string RequireSelection() => _selected ?? throw new InvalidOperationException("Select a node first.");

    private int SetEvent(string kind, string source, string detail)
    {
        var item = new EvidenceEvent(++_sequence, DateTimeOffset.UtcNow, kind, source, detail);
        _events.Add(item);
        var recent = _events.TakeLast(100).Select(entry =>
            $"#{entry.Reference} {entry.AtUtc:HH:mm:ss.fff} {entry.Kind} · {entry.Source} · {entry.Detail}");
        Log.Text = string.Join(Environment.NewLine, recent);
        LogScroll.ScrollToEnd();
        return item.Reference;
    }

    private void SetNotice(string value) => Notice.Text = value;

    private void Render()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _buttons)
        {
            var node = GetNode(pair.Key);
            var role = node?.Role ?? "unknown";
            var container = node?.Container ?? "unknown";
            var stale = node is null || node.Error is not null || _observationFailed || !FreshObservation();
            var detail = (node?.Detail ?? "link/offset: unknown").Replace("; ", "\n", StringComparison.Ordinal);
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock { Text = pair.Key, FontWeight = FontWeight.SemiBold, FontSize = 12 });
            stack.Children.Add(new TextBlock { Text = $"Container · {container}     Role · {role}{(stale ? " · stale/unknown" : "")}", FontSize = 10.5, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock { Text = detail, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#475569")), TextWrapping = TextWrapping.Wrap });
            pair.Value.Content = stack;
            pair.Value.Classes.Set("selected", pair.Key == _selected);
            pair.Value.IsEnabled = !_busy && !_closeRequested;
        }

        var selected = _selected is null ? null : GetNode(_selected);
        var age = _observedAt is { } observed ? now - observed : (TimeSpan?)null;
        Detail.Text = selected is null
            ? "Select a node. Docker container state and service-reported role are shown independently."
            : $"Service: {selected.Service}\nDocker container: {selected.Container}\nService-reported role: {selected.Role ?? "unknown"}\nReplication detail: {selected.Detail ?? "unknown"}\nObservation: {(selected.Error is not null || _observationFailed || age is null || age > TimeSpan.FromSeconds(5) ? "stale/unknown" : "current")} · {(age is null ? "age unknown" : $"{age.Value.TotalSeconds:F1} s old")}{(selected.Error is null ? "" : $"\nError: {selected.Error}")}";
        Deploy.IsEnabled = !_busy && !_deployed && !_closeRequested;
        Write.IsEnabled = !_busy && _deployed && !_closeRequested &&
            !(_restarted && !_verified) && (_stopped is null || _restarted || IsObservedExited(_stopped));
        Read.IsEnabled = !_busy && _deployed && _selected is not null && !_closeRequested;
        Stop.IsEnabled = !_busy && _deployed && !_stopAttempted && _stopped is null &&
            _selected is not null && _lab.CanStop(_selected) && IsObservedRunning(_selected) && !_closeRequested;
        Restart.IsEnabled = !_busy && _deployed && _stopped is not null && _selected == _stopped &&
            !_restarted && IsObservedExited(_stopped) && !_closeRequested;
        Verify.IsEnabled = !_busy && _deployed && _stopped is not null && _writtenWhileStopped is not null &&
            _restarted && IsObservedRunning(_stopped) && !_verified && !_checkInvalidated && !_closeRequested;
        Refresh.IsEnabled = !_busy && _deployed && !_closeRequested;
        Save.IsEnabled = !_busy && !_closeRequested;
        Cleanup.IsEnabled = !_busy && _lab.NeedsCleanup && !_closeRequested;
        CancelOperation.IsVisible = _busy;
        CancelOperation.IsEnabled = _busy;
    }

    private sealed record EvidenceEvent(int Reference, DateTimeOffset AtUtc, string Kind, string Source, string Detail);
}
