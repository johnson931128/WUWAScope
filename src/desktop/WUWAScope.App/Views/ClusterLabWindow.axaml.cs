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
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(45);
    private readonly IClusterLab _lab;
    private readonly string _templateId;
    private readonly ClusterLabPresentation _presentation;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly SemaphoreSlim _pendingManualActions = new(1, 1);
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
    private bool _polling;
    private bool _pollSuperseded;
    private bool _closeRequested, _closeAllowed, _disposed;
    private bool _userCancelled;
    private int _sequence;

    public ClusterLabWindow(IClusterLab lab, string templateId)
        : this(lab, templateId, ClusterLabPresentation.Redis) { }

    internal ClusterLabWindow(IClusterLab lab, string templateId, ClusterLabPresentation presentation)
    {
        _lab = lab;
        _presentation = presentation;
        _templateId = string.IsNullOrWhiteSpace(templateId)
            ? throw new ArgumentException("A template ID is required.", nameof(templateId))
            : templateId;
        if (lab.Services.Count < 2 || lab.Services.Count > 6)
            throw new ArgumentException("The shared cluster topology supports two to six nodes.", nameof(lab));

        InitializeComponent();
        Heading.Text = lab.Title;
        Title = $"{lab.Title} · Native Docker";
        Identity.Text = $"Run {_lab.Id} · {_lab.Image}";
        Instructions.Text = _presentation.Instructions;
        Write.Content = _presentation.WriteLabel;
        Read.Content = _presentation.ReadLabel;
        Stop.Content = _presentation.StopLabel;
        Restart.Content = _presentation.RestartLabel;
        Verify.Content = _presentation.VerifyLabel;
        Verify.IsVisible = _presentation.HasRecoveryCheck;
        Verdict.IsVisible = _presentation.HasRecoveryCheck;
        TopologyCaption.Text = _presentation.TopologyCaption;
        Value.Watermark = _presentation.ValueWatermark;
        AutomationProperties.SetName(Write, _presentation.WriteLabel);
        AutomationProperties.SetName(Read, _presentation.ReadLabel);
        AutomationProperties.SetName(Stop, _presentation.StopLabel);
        AutomationProperties.SetName(Restart, _presentation.RestartLabel);
        AutomationProperties.SetName(Verify, _presentation.VerifyLabel);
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
        if (_presentation.PeerTopology)
        {
            Topology.MinHeight = 0;
            Topology.RowDefinitions.Clear();
            Topology.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Topology.ColumnSpacing = 14;
            for (var index = 0; index < _lab.Services.Count; index++)
                Topology.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            for (var index = 0; index < _lab.Services.Count; index++)
                AddNode(_lab.Services[index], 0, index, 1, primary: false);
            return;
        }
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
            MinWidth = _presentation.PeerTopology ? 0 : 150,
            MinHeight = 78,
            MaxWidth = primary ? 360 : 280,
            Margin = _presentation.PeerTopology ? new Thickness(5, 8) : default,
            HorizontalAlignment = primary ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch
        };
        _buttons.Add(service, button);
        button.Click += (_, _) =>
        {
            if (_closeRequested) return;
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
        _timer.Stop();
        try
        {
            if (_deployed && !_busy)
            {
                _polling = true;
                _pollSuperseded = false;
                await RunOperationAsync("Poll observations", _presentation.OperationTimeout,
                    token => ObserveCoreAsync("Periodic observation", token),
                    showProgress: false, preserveControls: true);
                _polling = false;
            }
        }
        finally
        {
            _polling = false;
        }
    }

    private async void OnDeploy(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Deploy", _presentation.DeployTimeout, async token =>
        {
            var progress = new Progress<string>(SetNotice);
            await _lab.DeployAsync(progress, token);
            _deployed = true;
            SetEvent("Action", "Deploy", "Adapter reported deployment ready.");
            await ObserveCoreAsync("After deploy", token);
            SetNotice("Deployment ready.");
        });

    private async void OnWrite(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.WriteLabel, _presentation.OperationTimeout, async token =>
        {
            if (_presentation.HasRecoveryCheck && _restarted && !_verified)
                throw new InvalidOperationException("Verify the recovered node before writing again.");
            if (_presentation.HasRecoveryCheck && _stopped is not null && !_restarted && !IsObservedExited(_stopped))
                throw new InvalidOperationException("Wait for a fresh exited-container observation before writing while the selected node is stopped.");
            var value = Value.Text ?? "";
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Enter a value first.");
            if (_presentation.HasRecoveryCheck && _stopped is not null && !_restarted && _valueBeforeStop is not null && value == _valueBeforeStop)
                throw new InvalidOperationException("Use a different value from the one written before stopping the node.");
            var outcome = await _lab.WriteAsync(value, token);
            _written = value;
            if (_presentation.HasRecoveryCheck && _stopped is not null && !_restarted)
            {
                _writtenWhileStopped = value;
                _stoppedWriteRef = SetEvent("Write", _stopped, $"Value written while this node was stopped: {JsonSerializer.Serialize(value)}. {outcome}");
            }
            else
            {
                SetEvent("Write", "cluster", $"Successful write: {JsonSerializer.Serialize(value)}. {outcome}");
            }
            if (_presentation.HasRecoveryCheck && _restarted && _verified)
            {
                _checkInvalidated = true;
                _writtenWhileStopped = null;
            }
            _verified = false;
            if (_presentation.HasRecoveryCheck)
                Verdict.Text = _stopped is null
                    ? "Not started — stop a node, write a new value while it is stopped, restart it, then verify."
                    : _restarted ? $"Inconclusive — a later write invalidated the recovery check. {_presentation.EvidenceLimit}"
                    : $"Inconclusive — latest value written while the node was stopped is recorded; restart and verify. {_presentation.EvidenceLimit}";
            await ObserveCoreAsync("After write", token);
            SetNotice($"Wrote value: {value}");
        }, actionKind: ClusterLabAction.Write);

    private async void OnRead(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.ReadLabel, _presentation.OperationTimeout, async token =>
        {
            var service = RequireSelection();
            var value = await _lab.ReadAsync(service, token);
            SetEvent("Read", service, $"Returned value {JsonSerializer.Serialize(value)}. {_presentation.ManualReadOutcome}");
            SetNotice($"Read via {service}: {value}");
        });

    private async void OnStop(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.StopLabel, _presentation.OperationTimeout, async token =>
        {
            var service = RequireSelection();
            if (_stopAttempted) throw new InvalidOperationException("Only one stop attempt is allowed in this run.");
            if (!_lab.CanStop(service)) throw new InvalidOperationException("This node cannot be stopped by the selected template.");
            if (!IsObservedRunning(service)) throw new InvalidOperationException("The selected node must have a fresh running-container observation.");
            _valueBeforeStop = _written;
            _stopAttempted = true;
            await _lab.StopAsync(service, token);
            _stopped = service;
            _restarted = false;
            _verified = false;
            _writtenWhileStopped = null;
            _stoppedWriteRef = _restartRef = _getRef = null;
            _stopRef = SetEvent("Stop", service, "Adapter completed the selected-node stop request.");
            Verdict.Text = "Inconclusive — waiting for Docker to report exited, then a new write, restart and read.";
            await ObserveCoreAsync("After stop", token);
        }, actionKind: ClusterLabAction.Stop);

    private async void OnRestart(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.RestartLabel, _presentation.OperationTimeout, async token =>
        {
            var service = RequireSelection();
            if (_presentation.HasRecoveryCheck && (_stopped is null || service != _stopped))
                throw new InvalidOperationException("Select the stopped node to restart it for this check.");
            if (!IsObservedExited(service))
                throw new InvalidOperationException("Restart is available only after Docker reports the selected node exited.");
            await _lab.RestartAsync(service, token);
            await WaitForContainerStateAsync(service, "running", token);
            _restarted = true;
            _restartRef = SetEvent("Restart", service, _presentation.RestartOutcome);
            Verdict.Text = $"Inconclusive — recovery readiness passed; read via {_presentation.RecoveryTarget} to verify the value written while the node was stopped. {_presentation.EvidenceLimit}";
            await ObserveCoreAsync("After restart", token);
        }, actionKind: ClusterLabAction.Restart);

    private async void OnVerify(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.VerifyLabel, _presentation.OperationTimeout, async token =>
        {
            if (_stopped is null || _writtenWhileStopped is null || !_restarted)
                throw new InvalidOperationException("Stop a node, write while Docker reports it exited, and restart that same node first.");
            _selected = _stopped;
            if (!IsObservedRunning(_stopped))
                throw new InvalidOperationException("Wait for a fresh running-container observation before verification.");
            var actual = await _lab.ReadAsync(_stopped, token);
            _getRef = SetEvent("Read", _stopped,
                $"Recovery check read via {_stopped} ({_presentation.RecoveryTarget}): {JsonSerializer.Serialize(actual)}.");
            _verified = true;
            var references = $"Refs: #{_stopRef}, #{_stoppedWriteRef}, #{_restartRef}, #{_getRef}.";
            Verdict.Text = actual == _writtenWhileStopped
                ? $"Passed — {_presentation.RecoveryTarget} returned the latest value written while the node was stopped. {references} {_presentation.EvidenceLimit}"
                : $"Failed — {_presentation.RecoveryTarget} did not return the latest value written while the node was stopped. {references}";
            SetNotice($"Verification read via {_stopped}: {actual}");
        }, actionKind: ClusterLabAction.Verify);

    private async void OnRefresh(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync("Refresh observations", _presentation.OperationTimeout, token => ObserveCoreAsync("Manual observation", token));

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
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WUWAScope", _presentation.EvidenceFolder);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_lab.Id}.json");
            var tempPath = path + ".tmp";
            SetEvent("Save evidence", path, "Saving evidence record separately.");
            var json = JsonSerializer.Serialize(new
            {
                runId = _lab.Id,
                templateId = _templateId,
                image = _lab.Image,
                savedAtUtc = DateTimeOffset.UtcNow,
                events = _events,
                verdict = Verdict.Text,
                evidenceReferences = new { stop = _stopRef, stoppedWrite = _stoppedWriteRef, restart = _restartRef, get = _getRef }
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
            SetNotice($"Evidence saved to {path}");
        }
        catch (Exception ex) { SetNotice($"Evidence save failed: {ex.Message}"); }
    }

    private async Task<bool> RunOperationAsync(
        string label,
        TimeSpan timeout,
        Func<CancellationToken, Task> operation,
        bool allowClosing = false,
        bool showProgress = true,
        bool preserveControls = false,
        ClusterLabAction? actionKind = null)
    {
        if ((_closeRequested && !allowClosing) || _disposed) return false;
        if (_busy)
        {
            if (!_polling) return false;

            // Manual work takes priority over polling. Drain the poll first, then
            // serialize requests that arrived while it was active.
            await _pendingManualActions.WaitAsync();
            try
            {
                while (_busy)
                {
                    if ((_closeRequested && !allowClosing) || _disposed) return false;
                    var active = _activeTask;
                    if (active is null) return false;
                    if (_polling)
                    {
                        _pollSuperseded = true;
                        _operationCancellation?.Cancel();
                    }
                    await active;
                }

                if ((_closeRequested && !allowClosing) || _disposed) return false;
                if (_pollSuperseded) _polling = false;
                return await RunOperationAsync(label, timeout, operation, allowClosing, showProgress,
                    preserveControls, actionKind);
            }
            finally
            {
                _pendingManualActions.Release();
            }
        }

        _timer.Stop();
        _busy = true;
        _userCancelled = false;
        _operationCancellation = new CancellationTokenSource(timeout);
        if (showProgress) SetNotice($"{label}…");
        if (!preserveControls) Render();
        var task = ExecuteOperationAsync(label, operation, _operationCancellation.Token, preserveControls, actionKind);
        _activeTask = task;
        return await task;
    }

    private async Task<bool> ExecuteOperationAsync(
        string label,
        Func<CancellationToken, Task> operation,
        CancellationToken token,
        bool preserveControls,
        ClusterLabAction? action)
    {
        await Task.Yield(); // Let RunOperationAsync publish the active task before close can observe it.
        try
        {
            await operation(token);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (_polling && _pollSuperseded)
            {
                SetEvent("Poll superseded", label, "A manual action cancelled and replaced this periodic observation.");
                return false;
            }
            var timedOut = !_closeRequested && !_userCancelled;
            SetEvent(timedOut ? "Timeout" : "Cancel", label, timedOut ? $"{label} timed out." : $"{label} was cancelled.");
            SetNotice(timedOut ? $"{label} timed out. Retry or clean up." : $"{label} cancelled.");
            if (action is not null && _presentation.HasRecoveryCheck)
                Verdict.Text = $"Inconclusive — {label} did not complete. Refs: #{_sequence}. {_presentation.EvidenceLimit}";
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
            if (action is not null && _presentation.HasRecoveryCheck)
            {
                _verified = false;
                Verdict.Text = $"Inconclusive — {label} did not complete successfully. Refs: #{_sequence}. {_presentation.EvidenceLimit}";
            }
            return false;
        }
        finally
        {
            _busy = false;
            _operationCancellation?.Dispose();
            _operationCancellation = null;
            _activeTask = null;
            if (!preserveControls) Render();
            if (!_disposed && !_closeRequested) _timer.Start();
        }
    }

    private async Task ObserveCoreAsync(string reason, CancellationToken token)
    {
        try
        {
            _nodes = await _lab.ObserveAsync(token);
            _observationFailed = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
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
                $"container={node.Container}; reportedState={node.Role ?? "unknown"}; detail={node.Detail ?? "unknown"}; {node.Error ?? "report received"}");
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
        var controlsBusy = _busy && !_polling;
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _buttons)
        {
            var node = GetNode(pair.Key);
            var role = node?.Role ?? "unknown";
            var container = node?.Container ?? "unknown";
            var stale = node is null || node.Error is not null || _observationFailed || !FreshObservation();
            var detail = (node?.Detail ?? "service detail: unknown").Replace("; ", "\n", StringComparison.Ordinal);
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock { Text = pair.Key, FontWeight = FontWeight.SemiBold, FontSize = 12 });
            stack.Children.Add(new TextBlock { Text = $"Container · {container}     State · {role}{(stale ? " · stale/unknown" : "")}", FontSize = 10.5, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock { Text = detail, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#475569")), TextWrapping = TextWrapping.Wrap });
            pair.Value.Content = stack;
            pair.Value.Classes.Set("selected", pair.Key == _selected);
            pair.Value.IsEnabled = !controlsBusy && !_closeRequested;
        }

        var selected = _selected is null ? null : GetNode(_selected);
        var age = _observedAt is { } observed ? now - observed : (TimeSpan?)null;
        Detail.Text = selected is null
            ? "Select a node. Docker container state and service-reported state are shown independently."
            : $"Service: {selected.Service}\nDocker container: {selected.Container}\nService-reported state: {selected.Role ?? "unknown"}\nService detail: {selected.Detail ?? "unknown"}\nObservation: {(selected.Error is not null || _observationFailed || age is null || age > TimeSpan.FromSeconds(5) ? "stale/unknown" : "current")} · {(age is null ? "age unknown" : $"{age.Value.TotalSeconds:F1} s old")}{(selected.Error is null ? "" : $"\nError: {selected.Error}")}";
        Deploy.IsEnabled = !controlsBusy && !_deployed && !_closeRequested;
        Write.IsEnabled = !controlsBusy && _deployed && !_closeRequested &&
            (!_presentation.HasRecoveryCheck || !(_restarted && !_verified) && (_stopped is null || _restarted || IsObservedExited(_stopped)));
        Read.IsEnabled = !controlsBusy && _deployed && _selected is not null && !_closeRequested;
        Stop.IsEnabled = !controlsBusy && _deployed && !_stopAttempted && (_presentation.PeerTopology || _stopped is null) &&
            _selected is not null && _lab.CanStop(_selected) && IsObservedRunning(_selected) && !_closeRequested;
        Restart.IsEnabled = !controlsBusy && _deployed && (!_presentation.HasRecoveryCheck || _stopped is not null && _selected == _stopped) &&
            (_presentation.PeerTopology || !_restarted) && IsObservedExited(_selected ?? "") && !_closeRequested;
        Verify.IsEnabled = _presentation.HasRecoveryCheck && !controlsBusy && _deployed && _stopped is not null && _writtenWhileStopped is not null &&
            _restarted && IsObservedRunning(_stopped) && !_verified && !_checkInvalidated && !_closeRequested;
        Refresh.IsEnabled = !controlsBusy && _deployed && !_closeRequested;
        Save.IsEnabled = !controlsBusy && !_closeRequested;
        Cleanup.IsEnabled = !controlsBusy && _lab.NeedsCleanup && !_closeRequested;
        CancelOperation.IsVisible = _busy && !_polling;
        CancelOperation.IsEnabled = _busy && !_polling;
    }

    private sealed record EvidenceEvent(int Reference, DateTimeOffset AtUtc, string Kind, string Source, string Detail);
}
