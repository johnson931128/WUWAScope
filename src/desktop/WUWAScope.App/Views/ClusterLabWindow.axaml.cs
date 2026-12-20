using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using WUWAScope.App.ViewModels;
using WUWAScope.Docker;

namespace WUWAScope.App.Views;

public partial class ClusterLabWindow : Window
{
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(45);
    private readonly IClusterLab _lab;
    private readonly ClusterLabPresentation _presentation;
    private readonly ClusterLabSession _session;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly SemaphoreSlim _pendingManualActions = new(1, 1);
    private readonly Dictionary<string, Button> _buttons = new(StringComparer.Ordinal);
    private string? _selected;
    private CancellationTokenSource? _operationCancellation;
    private Task<bool>? _activeTask;
    private bool _busy;
    private bool _polling;
    private bool _pollSuperseded;
    private bool _closeRequested, _closeAllowed, _disposed;
    private bool _userCancelled;

    public ClusterLabWindow(IClusterLab lab, string templateId)
        : this(lab, templateId, ClusterLabPresentation.Redis) { }

    internal ClusterLabWindow(IClusterLab lab, string templateId, ClusterLabPresentation presentation)
    {
        _lab = lab;
        _presentation = presentation;
        var validatedTemplateId = string.IsNullOrWhiteSpace(templateId)
            ? throw new ArgumentException("A template ID is required.", nameof(templateId))
            : templateId;
        if (lab.Services.Count < 2 || lab.Services.Count > 6)
            throw new ArgumentException("The shared cluster topology supports two to six nodes.", nameof(lab));

        _session = new ClusterLabSession(
            lab.Id,
            validatedTemplateId,
            lab.Image,
            presentation.EvidenceFolder,
            presentation.RecoveryTarget,
            presentation.EvidenceLimit,
            presentation.RestartOutcome,
            presentation.ManualReadOutcome,
            presentation.PeerTopology,
            presentation.HasRecoveryCheck);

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
            if (_session.Deployed && !_busy)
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
            _session.RecordDeployed();
            RefreshLog();
            await ObserveCoreAsync("After deploy", token);
            SetNotice("Deployment ready.");
        });

    private async void OnWrite(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.WriteLabel, _presentation.OperationTimeout, async token =>
        {
            var value = Value.Text ?? "";
            _session.ValidateWrite(value);
            var outcome = await _lab.WriteAsync(value, token);
            _session.RecordWrite(value, outcome);
            SyncVerdictAndLog();
            await ObserveCoreAsync("After write", token);
            SetNotice($"Wrote value: {value}");
        }, actionKind: ClusterLabAction.Write);

    private async void OnRead(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.ReadLabel, _presentation.OperationTimeout, async token =>
        {
            var service = RequireSelection();
            var value = await _lab.ReadAsync(service, token);
            _session.RecordManualRead(service, value);
            RefreshLog();
            SetNotice($"Read via {service}: {value}");
        });

    private async void OnStop(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.StopLabel, _presentation.OperationTimeout, async token =>
        {
            var service = RequireSelection();
            _session.ValidateStop(service, _lab.CanStop(service));
            _session.BeginStopAttempt();
            await _lab.StopAsync(service, token);
            _session.RecordStopCompleted(service);
            SyncVerdictAndLog();
            await ObserveCoreAsync("After stop", token);
        }, actionKind: ClusterLabAction.Stop);

    private async void OnRestart(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.RestartLabel, _presentation.OperationTimeout, async token =>
        {
            var service = RequireSelection();
            _session.ValidateRestart(service);
            await _lab.RestartAsync(service, token);
            await WaitForContainerStateAsync(service, "running", token);
            _session.RecordRestartCompleted(service);
            SyncVerdictAndLog();
            await ObserveCoreAsync("After restart", token);
        }, actionKind: ClusterLabAction.Restart);

    private async void OnVerify(object? sender, RoutedEventArgs e) =>
        await RunOperationAsync(_presentation.VerifyLabel, _presentation.OperationTimeout, async token =>
        {
            var stopped = _session.ValidateVerify();
            _selected = stopped;
            var actual = await _lab.ReadAsync(stopped, token);
            _session.RecordVerifyResult(stopped, actual);
            SyncVerdictAndLog();
            SetNotice($"Verification read via {stopped}: {actual}");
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
            var path = _session.SaveEvidenceTo(_session.BuildDefaultEvidencePath());
            RefreshLog();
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
            if (action is not null)
            {
                _session.RecordActionIncomplete(label, isFailure: false);
                Verdict.Text = _session.VerdictText;
            }
            return false;
        }
        catch (Exception ex)
        {
            if (label.Contains("observation", StringComparison.OrdinalIgnoreCase) ||
                label.StartsWith("Poll", StringComparison.OrdinalIgnoreCase))
            {
                _session.RecordObservationFailure();
                Render();
            }
            SetEvent("Failure", label, ex.Message);
            SetNotice($"{label} failed: {ex.Message}");
            if (action is not null)
            {
                _session.RecordActionIncomplete(label, isFailure: true);
                Verdict.Text = _session.VerdictText;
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
            var nodes = await _lab.ObserveAsync(token);
            _session.RecordObservation(nodes);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _session.RecordObservationFailure();
            Render();
            throw;
        }
        RefreshLog();
        Render();
    }

    private async Task WaitForContainerStateAsync(string service, string expected, CancellationToken token)
    {
        while (true)
        {
            await ObserveCoreAsync("Wait for container state", token);
            if (string.Equals(_session.GetNode(service)?.Container, expected, StringComparison.OrdinalIgnoreCase)) return;
            await Task.Delay(300, token);
        }
    }

    private string RequireSelection() => _selected ?? throw new InvalidOperationException("Select a node first.");

    private void SyncVerdictAndLog()
    {
        if (_presentation.HasRecoveryCheck)
        {
            Verdict.Text = _session.VerdictText;
        }
        RefreshLog();
    }

    private int SetEvent(string kind, string source, string detail)
    {
        var reference = _session.RecordEvent(kind, source, detail);
        RefreshLog();
        return reference;
    }

    private void RefreshLog()
    {
        var recent = _session.Events.TakeLast(100).Select(entry =>
            $"#{entry.Reference} {entry.AtUtc:HH:mm:ss.fff} {entry.Kind} · {entry.Source} · {entry.Detail}");
        Log.Text = string.Join(Environment.NewLine, recent);
        LogScroll.ScrollToEnd();
    }

    private void SetNotice(string value) => Notice.Text = value;

    private void Render()
    {
        var controlsBusy = _busy && !_polling;
        foreach (var pair in _buttons)
        {
            var node = _session.GetNode(pair.Key);
            var role = node?.Role ?? "unknown";
            var container = node?.Container ?? "unknown";
            var stale = _session.IsNodeStale(node);
            var detail = (node?.Detail ?? "service detail: unknown").Replace("; ", "\n", StringComparison.Ordinal);
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock { Text = pair.Key, FontWeight = FontWeight.SemiBold, FontSize = 12 });
            stack.Children.Add(new TextBlock { Text = $"Container · {container}     State · {role}{(stale ? " · stale/unknown" : "")}", FontSize = 10.5, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock { Text = detail, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#475569")), TextWrapping = TextWrapping.Wrap });
            pair.Value.Content = stack;
            pair.Value.Classes.Set("selected", pair.Key == _selected);
            pair.Value.IsEnabled = !controlsBusy && !_closeRequested;
        }

        var selected = _selected is null ? null : _session.GetNode(_selected);
        var age = _session.ObservationAge();
        Detail.Text = selected is null
            ? "Select a node. Docker container state and service-reported state are shown independently."
            : $"Service: {selected.Service}\nDocker container: {selected.Container}\nService-reported state: {selected.Role ?? "unknown"}\nService detail: {selected.Detail ?? "unknown"}\nObservation: {(_session.IsNodeStale(selected) ? "stale/unknown" : "current")} · {(age is null ? "age unknown" : $"{age.Value.TotalSeconds:F1} s old")}{(selected.Error is null ? "" : $"\nError: {selected.Error}")}";
        Deploy.IsEnabled = !controlsBusy && !_session.Deployed && !_closeRequested;
        Write.IsEnabled = _session.CanEnableWrite(controlsBusy, _closeRequested);
        Read.IsEnabled = !controlsBusy && _session.Deployed && _selected is not null && !_closeRequested;
        Stop.IsEnabled = _session.CanEnableStop(controlsBusy, _closeRequested, _selected, _selected is not null && _lab.CanStop(_selected));
        Restart.IsEnabled = _session.CanEnableRestart(controlsBusy, _closeRequested, _selected);
        Verify.IsEnabled = _session.CanEnableVerify(controlsBusy, _closeRequested);
        Refresh.IsEnabled = !controlsBusy && _session.Deployed && !_closeRequested;
        Save.IsEnabled = !controlsBusy && !_closeRequested;
        Cleanup.IsEnabled = !controlsBusy && _lab.NeedsCleanup && !_closeRequested;
        CancelOperation.IsVisible = _busy && !_polling;
        CancelOperation.IsEnabled = _busy && !_polling;
    }
}
