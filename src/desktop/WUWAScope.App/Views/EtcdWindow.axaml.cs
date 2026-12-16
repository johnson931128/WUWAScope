using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using WUWAScope.App.ViewModels;
using WUWAScope.Docker;

namespace WUWAScope.App.Views;

public partial class EtcdWindow : Window
{
    private const int DefaultTimeoutSeconds = 30;
    private static readonly IBrush NeutralNoticeBrush = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly IBrush WarningNoticeBrush = new SolidColorBrush(Color.Parse("#9A5B13"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly IBrush FaintBorderBrush = new SolidColorBrush(Color.Parse("#E2E8F0"));

    private readonly EtcdRun _run;
    private readonly EtcdExperimentViewModel _vm;
    private readonly Dictionary<string, MemberCard> _cards = new(StringComparer.Ordinal);
    private readonly List<StepRow> _stepRows = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _operation;
    private bool _live, _observing, _closing, _cleaningUp, _allowClose, _cleaned, _leaveVisible;
    private string _logText = "";
    private EventHandler<RoutedEventArgs>? _currentGuidedHandler;

    public EtcdWindow()
    {
        InitializeComponent();
        _run = new EtcdRun();
        _vm = new EtcdExperimentViewModel(_run.Id, _run.Key, EtcdExperimentViewModel.DefaultEvidenceFolder);
        Identity.Text = $"Run ID {_run.Id}   ·   key {_run.Key}   ·   3 voting members   ·   etcd v3.6.18   ·   observation deadline {EtcdExperimentViewModel.ObservationDeadlineSeconds} s";
        KeyText.Text = _run.Key;
        BuildMemberCards();
        BuildSteps();
        _timer.Tick += OnTick;
        Closing += OnClosing;
        Closed += OnClosed;
        SetNotice("Deploy the three etcd members to begin. No Docker command has been sent yet.");
        RefreshView();
    }

    // Card and step construction -----------------------------------------

    private void BuildMemberCards()
    {
        var column = 0;
        foreach (var service in EtcdExperimentViewModel.Services)
        {
            var role = new TextBlock
            {
                Text = "UNKNOWN",
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                Foreground = LiveBrushes.WarningBrush
            };
            var badge = new Border
            {
                BorderBrush = LiveBrushes.WarningBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = role
            };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(new TextBlock
            {
                Text = service,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(badge, 1);
            header.Children.Add(badge);

            var container = new TextBlock { FontSize = 11, Foreground = LiveBrushes.NeutralBrush, TextWrapping = TextWrapping.Wrap };
            var status = new TextBlock { FontSize = 11, Foreground = LiveBrushes.NeutralBrush, TextWrapping = TextWrapping.Wrap };
            var cluster = new TextBlock { FontSize = 10.5, Foreground = LiveBrushes.NeutralBrush, TextWrapping = TextWrapping.Wrap };
            var member = new TextBlock { FontSize = 10.5, Foreground = LiveBrushes.NeutralBrush, TextWrapping = TextWrapping.Wrap };
            var revision = new TextBlock { FontSize = 11, Foreground = LiveBrushes.NeutralBrush, TextWrapping = TextWrapping.Wrap };
            var age = new TextBlock { FontSize = 10, Foreground = LiveBrushes.NeutralBrush, TextWrapping = TextWrapping.Wrap };
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(header);
            stack.Children.Add(container);
            stack.Children.Add(status);
            stack.Children.Add(cluster);
            stack.Children.Add(member);
            stack.Children.Add(revision);
            stack.Children.Add(age);

            var button = new Button { Content = stack };
            button.Classes.Add("member");
            var captured = service;
            button.Click += (_, _) =>
            {
                _vm.Select(captured);
                RefreshView();
            };
            AutomationProperties.SetName(button, $"Select member {service}");
            ToolTip.SetTip(button, $"Select {service} to inspect it, or to stop it when all members report it as leader");
            Grid.SetColumn(button, column++);
            MemberCards.Children.Add(button);
            _cards[service] = new MemberCard(service, button, badge, role, container, status, cluster, member, revision, age);
        }
    }

    private void BuildSteps()
    {
        AddStep(1, "Deploy locally", OnDeploy);
        AddStep(2, "Write & read baseline", OnBaseline);
        AddStep(3, "Stop selected leader", OnStop);
        AddStep(4, null, null);
        AddStep(5, "Verify after failover", OnVerify);
        AddStep(6, "Restart stopped member", OnRestart);
        AddStep(7, null, null);
    }

    private void AddStep(int number, string? actionText, EventHandler<RoutedEventArgs>? handler)
    {
        var title = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var description = new TextBlock { FontSize = 10.5, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { FontSize = 10.5, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var detail = new TextBlock { FontSize = 10.5, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap };

        Button? action = null;
        if (handler is not null)
        {
            action = new Button { Content = actionText, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            action.Classes.Add("pill");
            action.Click += handler;
        }

        var textStack = new StackPanel { Spacing = 2 };
        textStack.Children.Add(title);
        textStack.Children.Add(description);
        textStack.Children.Add(status);
        textStack.Children.Add(detail);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var numberText = new TextBlock
        {
            Text = $"{number}.",
            Width = 20,
            FontSize = 11.5,
            FontWeight = FontWeight.Bold,
            Foreground = MutedBrush
        };
        grid.Children.Add(numberText);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);
        if (action is not null)
        {
            Grid.SetColumn(action, 2);
            grid.Children.Add(action);
        }

        var border = new Border
        {
            BorderBrush = FaintBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Child = grid
        };
        StepsPanel.Children.Add(border);
        _stepRows.Add(new StepRow(number, title, description, status, detail, action, handler));
    }

    // Refresh ------------------------------------------------------------

    private void RefreshView()
    {
        var now = DateTimeOffset.UtcNow;
        _vm.EvaluateTime(now);
        var members = _vm.BuildMembers(now);
        foreach (var card in _cards.Values)
        {
            UpdateCard(card, members.First(member => string.Equals(member.Service, card.Service, StringComparison.Ordinal)));
        }

        MembersCaption.Text = _vm.DescribeObservation(now);
        UpdateInspector(members);
        UpdateChecks();
        UpdateSteps(now);
        UpdateLog();
        UpdateLastRequest();
        UpdateControls();
    }

    private void UpdateCard(MemberCard card, EtcdMemberView member)
    {
        card.Role.Text = member.RoleText.ToUpperInvariant();
        var roleTone = LiveBrushes.For(member.RoleTone);
        card.Role.Foreground = roleTone;
        card.Badge.BorderBrush = roleTone;
        card.Container.Text = $"Container: {member.ContainerState}";
        card.Status.Text = $"Status: {member.StatusText}";
        card.Status.Foreground = LiveBrushes.For(member.StatusTone);
        card.Cluster.Text = $"Cluster: {member.ClusterId}";
        card.Member.Text = $"Member: {member.MemberId}";
        card.Revision.Text = $"Revision: {member.Revision}";
        card.Age.Text = member.AgeText;
        card.Age.Foreground = LiveBrushes.For(member.AgeTone);

        var selected = string.Equals(_vm.SelectedService, card.Service, StringComparison.Ordinal);
        if (selected)
        {
            if (!card.Button.Classes.Contains("selected")) card.Button.Classes.Add("selected");
        }
        else
        {
            card.Button.Classes.Remove("selected");
        }

        AutomationProperties.SetName(card.Button,
            $"Select member {card.Service}: {member.RoleText}, container {member.ContainerState}, status {member.StatusText}, revision {member.Revision}");
    }

    private void UpdateInspector(IReadOnlyList<EtcdMemberView> members)
    {
        var selected = members.FirstOrDefault(member => string.Equals(member.Service, _vm.SelectedService, StringComparison.Ordinal));
        if (selected is null)
        {
            InspectorEmpty.IsVisible = true;
            InspectorBody.IsVisible = false;
            return;
        }

        InspectorEmpty.IsVisible = false;
        InspectorBody.IsVisible = true;
        InspectorTitle.Text = selected.Service;
        InspectorRole.Text = $"Reported role: {selected.RoleText}";
        InspectorRole.Foreground = LiveBrushes.For(selected.RoleTone);
        InspectorContainer.Text = selected.ContainerState;
        InspectorStatus.Text = selected.StatusText;
        InspectorStatus.Foreground = LiveBrushes.For(selected.StatusTone);
        InspectorCluster.Text = selected.ClusterId;
        InspectorMember.Text = selected.MemberId;
        InspectorLeader.Text = selected.LeaderId;
        InspectorRevision.Text = selected.Revision;
        InspectorVoting.Text = selected.Voting;
        InspectorObserved.Text = selected.AgeText;
        InspectorObserved.Foreground = LiveBrushes.For(selected.AgeTone);
        InspectorDetail.Text = selected.Detail;
        InspectorError.Text = selected.ErrorText;
        InspectorError.IsVisible = !string.IsNullOrWhiteSpace(selected.ErrorText);
    }

    private void UpdateChecks()
    {
        ChecksPanel.Children.Clear();
        foreach (var check in _vm.BuildChecks())
        {
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(new TextBlock
            {
                Text = check.Name,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            var verdict = new TextBlock
            {
                Text = check.VerdictText,
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                Foreground = LiveBrushes.For(check.Tone),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(verdict, 1);
            header.Children.Add(verdict);
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(header);
            stack.Children.Add(new TextBlock
            {
                Text = check.Reason,
                FontSize = 10.5,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap
            });
            stack.Children.Add(new TextBlock
            {
                Text = check.ReferencesText,
                FontSize = 10,
                Foreground = LiveBrushes.NeutralBrush,
                TextWrapping = TextWrapping.Wrap
            });
            ChecksPanel.Children.Add(new Border
            {
                BorderBrush = FaintBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6),
                Child = stack
            });
        }
    }

    private void UpdateSteps(DateTimeOffset now)
    {
        var busy = _operation is not null || _closing || _observing;
        var steps = _vm.BuildSteps(now, busy);
        EtcdStepView? currentAction = null;
        foreach (var row in _stepRows)
        {
            var step = steps.First(item => item.Number == row.Number);
            row.Title.Text = step.Title;
            row.Description.Text = step.Description;
            row.Status.Text = step.Status;
            row.Status.Foreground = LiveBrushes.For(step.StatusTone);
            row.Detail.Text = step.Detail;
            row.Detail.IsVisible = !string.IsNullOrWhiteSpace(step.Detail);
            if (row.Action is not null)
            {
                row.Action.Content = step.ActionText;
                var enabled = step.ActionEnabled;
                if (step.Action == EtcdStepAction.Deploy && (_run.NeedsCleanup || _cleaned)) enabled = false;
                row.Action.IsEnabled = enabled;
                AutomationProperties.SetName(row.Action, $"Step {step.Number}: {step.ActionText}");
                if (enabled && currentAction is null) currentAction = step;
            }
        }

        var currentRow = currentAction is null
            ? null
            : _stepRows.First(row => row.Number == currentAction.Number);
        _currentGuidedHandler = currentRow?.Handler;
        CurrentGuidedAction.IsVisible = currentAction is not null;
        CurrentGuidedAction.IsEnabled = currentAction is not null && _currentGuidedHandler is not null;
        if (currentAction is not null)
        {
            CurrentGuidedAction.Content = currentAction.ActionText;
            AutomationProperties.SetName(CurrentGuidedAction, $"Current guided action: {currentAction.ActionText}");
        }
    }

    private void OnCurrentGuidedAction(object? sender, RoutedEventArgs e) =>
        _currentGuidedHandler?.Invoke(sender, e);

    private void UpdateLog()
    {
        var text = _vm.DescribeEvidence();
        if (string.Equals(text, _logText, StringComparison.Ordinal)) return;
        _logText = text;
        EvidenceLog.Text = text;
        LogScroll.ScrollToEnd();
    }

    private void UpdateLastRequest()
    {
        var parts = new List<string>();
        if (_vm.LastWrite is { } write)
        {
            var at = _vm.LastWriteAt is { } written ? $" ({written.UtcDateTime:HH:mm:ss} UTC)" : "";
            parts.Add($"Last write: \"{write.Value}\" at revision {write.Revision}{at}");
        }

        if (_vm.LastRead is { } read)
        {
            var at = _vm.LastReadAt is { } readAt ? $" ({readAt.UtcDateTime:HH:mm:ss} UTC)" : "";
            parts.Add($"Last read: \"{read.Value}\" at revision {read.Revision}{at}");
        }

        if (_vm.LastRequestFailure is { } failure)
        {
            parts.Add($"Last request failed: {failure}");
        }

        LastRequest.Text = parts.Count == 0 ? "No client request yet." : string.Join("   ·   ", parts);
        LastRequest.Foreground = _vm.LastRequestFailure is null ? NeutralNoticeBrush : WarningNoticeBrush;
    }

    private void UpdateControls()
    {
        var free = _operation is null && !_closing && !_observing;
        WriteValue.IsEnabled = ReadValue.IsEnabled = ValueText.IsEnabled = free && _live && !_cleaned;
        CancelOperation.IsVisible = _operation is not null && !_closing;
        CancelOperation.IsEnabled = _operation is not null;
        Cleanup.IsEnabled = _operation is null && !_observing && !_closing && _run.NeedsCleanup && !_cleaned;
        Leave.IsVisible = _leaveVisible;
        Leave.IsEnabled = _operation is null && !_closing;
        SaveEvidence.IsEnabled = free;
        RuntimeBadge.Text = _closing ? "STOPPING · NATIVE"
            : _cleaned ? "STOPPED · NATIVE"
            : _live ? "LIVE · NATIVE"
            : _vm.DeployInProgress ? "DEPLOYING · NATIVE"
            : _run.NeedsCleanup ? "CLEANUP NEEDED · NATIVE"
            : "NATIVE DOCKER · NOT DEPLOYED";
        Foot.Text = $"{_vm.EvidenceDescription}   ·   Closing this window stops this run and removes its Docker resources. Saved evidence is kept.";
    }

    private void SetNotice(string text, bool error = false)
    {
        Notice.Text = text;
        Notice.Foreground = error ? WarningNoticeBrush : NeutralNoticeBrush;
    }

    // Observation loop ---------------------------------------------------

    private async void OnTick(object? sender, EventArgs e)
    {
        if (!_live || _closing) return;
        RefreshView();
        if (_observing || _operation is not null || _closing || !_live) return;
        await ObserveOnceAsync();
    }

    private async Task ObserveOnceAsync()
    {
        if (_observing || !_live || _cleaned || _closing) return;
        _observing = true;
        RefreshView();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var nodes = await _run.ObserveAsync(timeout.Token);
            _vm.ApplyObservation(nodes, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException)
        {
            _vm.MarkObservationFailed("etcd observation timed out after 6 seconds.", DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _vm.MarkObservationFailed(Describe(ex), DateTimeOffset.UtcNow);
        }
        finally
        {
            _observing = false;
            if (!_closing) RefreshView();
            else TryStartClosingCleanup();
        }
    }

    // Operation runner ---------------------------------------------------

    private async Task RunOperation(string name, int timeoutSeconds, Func<CancellationToken, Task> action)
    {
        if (_operation is not null || _closing) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        _operation = timeout;
        RefreshView();
        try
        {
            await action(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            SetNotice($"{name} cancelled or timed out.", error: true);
        }
        catch (Exception ex)
        {
            SetNotice($"{name} failed: {Describe(ex)}", error: true);
        }
        finally
        {
            _operation = null;
            if (!_closing) RefreshView();
            if (_closing) TryStartClosingCleanup();
        }
    }

    // Guided actions -----------------------------------------------------

    private async void OnDeploy(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _closing || _vm.DeployCompleted || _run.NeedsCleanup || _cleaned) return;
        await RunOperation("Deploy", 600, async token =>
        {
            _vm.BeginDeploy();
            SetNotice("Deploying three etcd members on this computer…");
            RefreshView();
            try
            {
                var progress = new Progress<string>(text => Dispatcher.UIThread.Post(() => SetNotice(text)));
                await _run.DeployAsync(progress, token);
                _vm.CompleteDeploy();
                _live = true;
                _timer.Start();
                SetNotice("Deployment completed. Observing the three etcd members…");
                RefreshView();
                await ObserveOnceAsync();
            }
            catch (OperationCanceledException)
            {
                _vm.FailDeploy("Deployment cancelled or timed out.", cancelled: true);
                throw;
            }
            catch (Exception ex)
            {
                _vm.FailDeploy(Describe(ex), cancelled: false);
                throw;
            }
        });
    }

    private async void OnBaseline(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _closing || !_vm.CanStartBaseline) return;
        var value = ValueText.Text ?? "";
        if (string.IsNullOrWhiteSpace(value))
        {
            SetNotice("Enter a value before writing the baseline.", error: true);
            return;
        }

        await RunOperation("Baseline", DefaultTimeoutSeconds, async token =>
        {
            _vm.BeginBaseline(value);
            SetNotice($"Writing \"{value}\" and reading it back…");
            RefreshView();
            try
            {
                var write = await _run.PutAsync(value, token);
                var read = await _run.ReadAsync(token);
                _vm.CompleteBaseline(write, read);
                SetNotice(_vm.BaselineVerdict == EtcdVerdict.Passed
                    ? "Baseline write and read completed."
                    : "Baseline did not pass; see the guided step for the reason.", _vm.BaselineVerdict != EtcdVerdict.Passed);
                RefreshView();
                await ObserveOnceAsync();
            }
            catch (OperationCanceledException)
            {
                _vm.FailBaseline("Baseline request cancelled or timed out.", cancelled: true);
                throw;
            }
            catch (Exception ex)
            {
                _vm.FailBaseline(Describe(ex), cancelled: false);
                throw;
            }
        });
    }

    private async void OnStop(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _closing || !_live) return;
        var target = _vm.GetStopTarget(DateTimeOffset.UtcNow);
        if (target is null)
        {
            SetNotice("The selected member is not the unanimously reported leader in fresh observations yet.", error: true);
            RefreshView();
            return;
        }
        await RunOperation("Stop leader", 45, async token =>
        {
            _vm.BeginStop(target);
            SetNotice($"Checking the leader report and stopping {target.Service}…");
            RefreshView();
            try
            {
                await _run.StopLeaderAsync(target.Service, token);
                _vm.CompleteStop(DateTimeOffset.UtcNow);
                SetNotice($"Docker stopped {target.Service}. See Leadership change in Checks for the result.");
                RefreshView();
                await ObserveOnceAsync();
            }
            catch (OperationCanceledException)
            {
                await FailStopAfterObservationAsync("Stop request cancelled or timed out.", cancelled: true);
                throw;
            }
            catch (Exception ex)
            {
                await FailStopAfterObservationAsync(Describe(ex), cancelled: false);
                throw;
            }
        });
    }

    private async Task FailStopAfterObservationAsync(string message, bool cancelled)
    {
        // The adapter rechecks the leader before stopping. If the request fails or its
        // outcome is uncertain, take a fresh observation so evidence records what members report now.
        if (_live)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var nodes = await _run.ObserveAsync(timeout.Token);
                _vm.ApplyObservation(nodes, DateTimeOffset.UtcNow);
            }
            catch
            {
                // Keep the stop failure as the reason; no observation is better than a guessed one.
            }
        }

        _vm.FailStop(message, cancelled, DateTimeOffset.UtcNow);
    }

    private async void OnVerify(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _closing || !_vm.CanVerifyFailover) return;
        var value = ValueText.Text ?? "";
        if (!_vm.SecondValueDiffers(value))
        {
            SetNotice($"Enter a non-empty value different from the baseline \"{_vm.BaselineValue}\" before verifying.", error: true);
            return;
        }

        await RunOperation("After-failover verification", 40, async token =>
        {
            _vm.BeginClientVerification(value);
            SetNotice("Reading the original value, then writing and reading the second value…");
            RefreshView();
            try
            {
                var original = await _run.ReadAsync(token);
                if (_vm.CompleteOriginalRead(original))
                {
                    var written = await _run.PutAsync(value, token);
                    if (_vm.CompleteSecondWrite(written))
                    {
                        var second = await _run.ReadAsync(token);
                        _vm.CompleteSecondRead(second);
                    }
                }

                SetNotice(
                    _vm.ClientVerdict == EtcdVerdict.Passed
                        ? "Post-failover client verification passed."
                        : "Post-failover client verification did not pass; see the Client operations check.",
                    _vm.ClientVerdict != EtcdVerdict.Passed);
            }
            catch (OperationCanceledException)
            {
                _vm.FailClient("Post-failover verification", "cancelled or timed out", cancelled: true);
                throw;
            }
            catch (Exception ex)
            {
                _vm.FailClient("Post-failover verification", Describe(ex), cancelled: false);
                throw;
            }
            finally
            {
                if (!_closing) RefreshView();
                if (!_closing) await ObserveOnceAsync();
            }
        });
    }

    private async void OnRestart(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _closing || !_vm.CanRestart || _vm.StoppedService is not { } service) return;
        await RunOperation("Restart", 45, async token =>
        {
            _vm.BeginRestart();
            SetNotice($"Restarting {service}…");
            RefreshView();
            try
            {
                await _run.RestartAsync(service, token);
                _vm.CompleteRestart(DateTimeOffset.UtcNow);
                SetNotice($"Docker restarted {service}. See Rejoin and catch-up in Checks for the result.");
                RefreshView();
                await ObserveOnceAsync();
            }
            catch (OperationCanceledException)
            {
                _vm.FailRestart("Restart cancelled or timed out.", cancelled: true);
                throw;
            }
            catch (Exception ex)
            {
                _vm.FailRestart(Describe(ex), cancelled: false);
                throw;
            }
        });
    }

    // Free read and write ------------------------------------------------

    private async void OnWriteValue(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _closing || !_live) return;
        var value = ValueText.Text ?? "";
        if (string.IsNullOrWhiteSpace(value))
        {
            SetNotice("Enter a value to write.", error: true);
            return;
        }

        await RunOperation("Write", 20, async token =>
        {
            var requestRef = _vm.BeginFreeWrite(value);
            SetNotice($"Writing \"{value}\"…");
            RefreshView();
            try
            {
                var result = await _run.PutAsync(value, token);
                _vm.CompleteFreeWrite(requestRef, result);
                SetNotice($"Write returned verified value \"{result.Value}\" at revision {result.Revision}.");
            }
            catch (OperationCanceledException)
            {
                _vm.FailFreeWrite(requestRef, "cancelled or timed out", cancelled: true);
                throw;
            }
            catch (Exception ex)
            {
                _vm.FailFreeWrite(requestRef, Describe(ex), cancelled: false);
                throw;
            }
            finally
            {
                if (!_closing)
                {
                    RefreshView();
                    await ObserveOnceAsync();
                }
            }
        });
    }

    private async void OnReadValue(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _closing || !_live) return;
        await RunOperation("Read", 20, async token =>
        {
            var requestRef = _vm.BeginFreeRead();
            SetNotice("Reading the run key…");
            RefreshView();
            try
            {
                var result = await _run.ReadAsync(token);
                _vm.CompleteFreeRead(requestRef, result);
                SetNotice($"Read returned \"{result.Value}\" at revision {result.Revision}.");
            }
            catch (OperationCanceledException)
            {
                _vm.FailFreeRead(requestRef, "cancelled or timed out", cancelled: true);
                throw;
            }
            catch (Exception ex)
            {
                _vm.FailFreeRead(requestRef, Describe(ex), cancelled: false);
                throw;
            }
            finally
            {
                if (!_closing)
                {
                    RefreshView();
                    await ObserveOnceAsync();
                }
            }
        });
    }

    // Cancel, evidence, cleanup and close --------------------------------

    private void OnCancelOperation(object? sender, RoutedEventArgs e)
    {
        if (_operation is null || _closing) return;
        _operation.Cancel();
        SetNotice("Cancelling the current operation…");
    }

    private void OnSaveEvidence(object? sender, RoutedEventArgs e)
    {
        _vm.SaveEvidence();
        SetNotice(_vm.EvidenceError is null ? _vm.EvidenceDescription : $"Evidence could not be saved: {_vm.EvidenceError}", _vm.EvidenceError is not null);
        RefreshView();
    }

    private async void OnCleanup(object? sender, RoutedEventArgs e) => await CleanupAsync(fromClosing: false);

    private void OnLeave(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null || _observing || _cleaningUp) return;
        _vm.RecordLeave();
        _allowClose = true;
        Close();
    }

    private async Task CleanupAsync(bool fromClosing)
    {
        if (_operation is not null || _observing || _cleaningUp) return;
        if (!_run.NeedsCleanup)
        {
            if (fromClosing || _closing)
            {
                _allowClose = true;
                Close();
            }
            return;
        }

        _timer.Stop();
        _live = false;
        _cleaningUp = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        _operation = timeout;
        _vm.BeginCleanup();
        SetNotice("Stopping this run and removing its containers, network and image…");
        RefreshView();
        try
        {
            await _run.CleanupAsync(timeout.Token);
            _cleaned = true;
            _leaveVisible = false;
            _vm.CompleteCleanup();
            SetNotice("Cleanup completed. Saved evidence stays on this computer.");
        }
        catch (OperationCanceledException)
        {
            _leaveVisible = true;
            _vm.FailCleanup("Cleanup was cancelled or timed out.", cancelled: true);
            SetNotice("Cleanup incomplete. Some resources may remain. Retry Stop & clean up, or leave resources for Docker Lab interrupted runs.", error: true);
        }
        catch (Exception ex)
        {
            var text = Describe(ex);
            _leaveVisible = true;
            _vm.FailCleanup(text, cancelled: false);
            SetNotice($"Cleanup incomplete: {text} Some resources may remain. Retry Stop & clean up, or leave resources for later cleanup.", error: true);
        }
        finally
        {
            _operation = null;
            _cleaningUp = false;
        }

        if (_closing || fromClosing)
        {
            if (_cleaned)
            {
                _allowClose = true;
                Close();
                return;
            }

            _closing = false;
        }

        RefreshView();
    }

    private void TryStartClosingCleanup()
    {
        if (!_closing || _allowClose || _cleaningUp || _operation is not null || _observing) return;
        Dispatcher.UIThread.Post(async () => await CleanupAsync(fromClosing: true));
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        if (!_run.NeedsCleanup && _operation is null && !_observing && !_cleaningUp)
        {
            return;
        }

        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        if (_operation is not null && !_cleaningUp) _operation.Cancel();
        if (_operation is null) TryStartClosingCleanup();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
        _vm.RecordWindowClosed();
        _run.Dispose();
    }

    private static string Describe(Exception ex)
    {
        var message = ex.Message.Trim().ReplaceLineEndings(" ");
        if (message.Length == 0) message = ex.GetType().Name;
        return message.Length <= 240 ? message : message[..237] + "…";
    }

    private sealed record MemberCard(
        string Service,
        Button Button,
        Border Badge,
        TextBlock Role,
        TextBlock Container,
        TextBlock Status,
        TextBlock Cluster,
        TextBlock Member,
        TextBlock Revision,
        TextBlock Age);

    private sealed record StepRow(
        int Number,
        TextBlock Title,
        TextBlock Description,
        TextBlock Status,
        TextBlock Detail,
        Button? Action,
        EventHandler<RoutedEventArgs>? Handler);
}
