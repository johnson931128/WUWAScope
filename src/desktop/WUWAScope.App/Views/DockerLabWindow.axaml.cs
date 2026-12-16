using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using WUWAScope.App.ViewModels;
using WUWAScope.App.Workspace;

namespace WUWAScope.App.Views;

public partial class DockerLabWindow : Window
{
    private enum DockerTemplate { TaskScheduling, Etcd, Redis, ZooKeeper, Kafka, Hdfs }
    private const int DefaultWorkers = 3;
    private const int DefaultTaskTimeMs = 650;
    private static readonly IBrush NeutralNoticeBrush = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly IBrush ErrorNoticeBrush = new SolidColorBrush(Color.Parse("#9A5B13"));
    private readonly HashSet<int> _disconnected = [];
    private readonly InterruptedRunsViewModel _recovery;
    private bool _syncingRunList;
    private DockerTemplate _selectedTemplate = DockerTemplate.TaskScheduling;

    public DockerLabWindow()
    {
        InitializeComponent();
        _recovery = new InterruptedRunsViewModel();
        _recovery.Changed += OnRecoveryChanged;
        Closed += OnClosed;

        WorkerCount.ValueChanged += (_, _) =>
        {
            RebuildWorkers();
            UpdateSummary();
        };
        TaskTime.ValueChanged += (_, _) => UpdateSummary();
        TaskTemplateChoice.IsCheckedChanged += OnTemplateChanged;
        EtcdTemplateChoice.IsCheckedChanged += OnTemplateChanged;
        RedisTemplateChoice.IsCheckedChanged += OnTemplateChanged;
        ZooKeeperTemplateChoice.IsCheckedChanged += OnTemplateChanged;
        KafkaTemplateChoice.IsCheckedChanged += OnTemplateChanged;
        HdfsTemplateChoice.IsCheckedChanged += OnTemplateChanged;
        RebuildWorkers();
        UpdateTemplateView();
        UpdateSummary();
        _recovery.Refresh();
    }

    public event EventHandler? BackToLabsRequested;

    private int WorkerTotal => (int)Math.Clamp(
        WorkerCount.Value ?? DefaultWorkers,
        TaskSchedulingDesign.MinWorkers,
        TaskSchedulingDesign.MaxWorkers);

    private int DurationMs => (int)Math.Clamp(
        TaskTime.Value ?? DefaultTaskTimeMs,
        TaskSchedulingDesign.MinDurationMs,
        TaskSchedulingDesign.MaxDurationMs);

    private void RebuildWorkers()
    {
        var count = WorkerTotal;
        _disconnected.RemoveWhere(number => number > count);
        WorkerList.Children.Clear();

        for (var number = 1; number <= count; number++)
        {
            var workerNumber = number;
            var check = new CheckBox
            {
                Content = $"Worker {workerNumber} connected to the coordinator",
                IsChecked = !_disconnected.Contains(workerNumber),
                Margin = new Thickness(0, 1)
            };
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true)
                {
                    _disconnected.Remove(workerNumber);
                }
                else
                {
                    _disconnected.Add(workerNumber);
                }

                UpdateSummary();
            };
            WorkerList.Children.Add(check);
        }
    }

    private void OnTemplateChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } choice) return;
        _selectedTemplate = choice.Name switch
        {
            nameof(EtcdTemplateChoice) => DockerTemplate.Etcd,
            nameof(RedisTemplateChoice) => DockerTemplate.Redis,
            nameof(ZooKeeperTemplateChoice) => DockerTemplate.ZooKeeper,
            nameof(KafkaTemplateChoice) => DockerTemplate.Kafka,
            nameof(HdfsTemplateChoice) => DockerTemplate.Hdfs,
            _ => DockerTemplate.TaskScheduling
        };
        Notice.Text = string.Empty;
        UpdateTemplateView();
        UpdateSummary();
    }

    private void UpdateTemplateView()
    {
        TaskTemplatePanel.IsVisible = _selectedTemplate == DockerTemplate.TaskScheduling;
        EtcdTemplatePanel.IsVisible = _selectedTemplate == DockerTemplate.Etcd;
        RedisTemplatePanel.IsVisible = _selectedTemplate == DockerTemplate.Redis;
        ZooKeeperTemplatePanel.IsVisible = _selectedTemplate == DockerTemplate.ZooKeeper;
        KafkaTemplatePanel.IsVisible = _selectedTemplate == DockerTemplate.Kafka;
        HdfsTemplatePanel.IsVisible = _selectedTemplate == DockerTemplate.Hdfs;
        var (previewContent, tip) = _selectedTemplate switch
        {
            DockerTemplate.Etcd => ("Open etcd window…", "Open the Native etcd window with three voting members"),
            DockerTemplate.Redis => ("Open Redis window…", "Open the Native Redis experiment"),
            DockerTemplate.ZooKeeper => ("Open ZooKeeper window…", "Open the Native ZooKeeper experiment"),
            DockerTemplate.Kafka => ("Open Kafka window…", "Open the Native Kafka experiment with three KRaft brokers"),
            DockerTemplate.Hdfs => ("Open HDFS window…", "Open the Native HDFS file replication experiment"),
            _ => ("Open preview…", "Open the Task Scheduling preview with these settings")
        };
        Preview.Content = previewContent;
        ToolTip.SetTip(Preview, tip);
    }

    private void UpdateSummary()
    {
        if (_selectedTemplate != DockerTemplate.TaskScheduling)
        {
            Preview.IsEnabled = true;
            Notice.Text = string.Empty;
            return;
        }

        var connected = _disconnected.Count == 0;
        Preview.IsEnabled = connected;
        Notice.Text = connected
            ? string.Empty
            : $"Connect Worker {_disconnected.Min()} before opening the preview.";
        Summary.Text = connected
            ? $"{DescribeWorkers(WorkerTotal)} connected   ·   T1: {DurationMs} ms"
            : $"{WorkerTotal - _disconnected.Count} of {WorkerTotal} workers connected   ·   T1: {DurationMs} ms";
    }

    private static string DescribeWorkers(int count) => count == 1 ? "1 worker" : $"{count} workers";

    private async void OnOpenPreview(object? sender, RoutedEventArgs e)
    {
        if (_selectedTemplate == DockerTemplate.Etcd)
        {
            await new EtcdWindow().ShowDialog(this);
            return;
        }
        if (_selectedTemplate == DockerTemplate.Redis)
        {
            await new ClusterLabWindow(new WUWAScope.Docker.RedisLab(), "redis-primary-replicas-v1", ClusterLabPresentation.Redis).ShowDialog(this);
            return;
        }
        if (_selectedTemplate == DockerTemplate.ZooKeeper)
        {
            await new ClusterLabWindow(new WUWAScope.Docker.ZooKeeperLab(), "zookeeper-quorum-znode-v1", ClusterLabPresentation.ZooKeeper).ShowDialog(this);
            return;
        }
        if (_selectedTemplate == DockerTemplate.Kafka)
        {
            await new ClusterLabWindow(new WUWAScope.Docker.KafkaLab(), "kafka-kraft-isr-v1", ClusterLabPresentation.Kafka).ShowDialog(this);
            return;
        }
        if (_selectedTemplate == DockerTemplate.Hdfs)
        {
            await new ClusterLabWindow(new WUWAScope.Docker.HdfsLab(), "hdfs-replication-v1", ClusterLabPresentation.Hdfs).ShowDialog(this);
            return;
        }

        if (_disconnected.Count > 0)
        {
            return;
        }

        var workers = Enumerable.Range(1, WorkerTotal).ToArray();
        await new TeachingWindow(workers, DurationMs, valid: true).ShowDialog(this);
    }

    private void OnBackToLabs(object? sender, RoutedEventArgs e) =>
        BackToLabsRequested?.Invoke(this, EventArgs.Empty);

    private void OnRecoveryChanged(object? sender, EventArgs e) => UpdateRecoveryView();

    private void OnClosed(object? sender, EventArgs e)
    {
        _recovery.Changed -= OnRecoveryChanged;
        _recovery.Close();
    }

    private void OnRefreshRuns(object? sender, RoutedEventArgs e) => _recovery.Refresh();

    private async void OnRunSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingRunList) return;
        await _recovery.SelectAsync(RunList.SelectedItem as string);
    }

    private async void OnInspectRun(object? sender, RoutedEventArgs e)
    {
        if (_recovery.SelectedRunId is { } id)
        {
            await _recovery.SelectAsync(id);
        }
    }

    private void OnRequestCleanup(object? sender, RoutedEventArgs e) => _recovery.RequestCleanup();

    private void OnCancelCleanup(object? sender, RoutedEventArgs e) => _recovery.CancelCleanupConfirmation();

    private async void OnConfirmCleanup(object? sender, RoutedEventArgs e) =>
        await _recovery.ConfirmCleanupAsync();

    private void OnCancelOperation(object? sender, RoutedEventArgs e) => _recovery.CancelOperation();

    private void UpdateRecoveryView()
    {
        var recovery = _recovery;
        NoRunsHint.IsVisible = recovery.RunIds.Count == 0;
        RunListBorder.IsVisible = recovery.RunIds.Count > 0;
        RefreshRuns.IsEnabled = !recovery.IsCleaning;
        RunList.IsEnabled = !recovery.IsCleaning;

        _syncingRunList = true;
        try
        {
            RunList.ItemsSource = recovery.RunIds;
            RunList.SelectedItem = recovery.SelectedRunId;
        }
        finally
        {
            _syncingRunList = false;
        }

        var id = recovery.SelectedRunId;
        SelectedRunPanel.IsVisible = id is not null;
        if (id is not null)
        {
            SelectedRunLabel.Text = $"Selected run: {id}";
            InspectRun.Content = recovery.IsInspecting ? "Inspecting…" : "Inspect selected run";
            InspectRun.IsEnabled = !recovery.IsBusy;
            RequestCleanup.IsVisible = !recovery.IsConfirmingCleanup;
            RequestCleanup.IsEnabled = !recovery.IsBusy && !recovery.IsConfirmingCleanup;
            CancelOperation.IsVisible = recovery.IsBusy;
            CancelOperation.IsEnabled = recovery.IsBusy;
            ConfirmCleanupPanel.IsVisible = recovery.IsConfirmingCleanup && !recovery.IsBusy;
            ConfirmCleanupText.Text =
                $"Clean up {id}? This removes only its containers, network and run-scoped volumes. Only a private Teaching Task Scheduling image is removed; shared system images, saved evidence and other runs are untouched.";
            UpdateInspection(id);
        }
        else
        {
            InspectPanel.IsVisible = false;
            ContainerStates.Children.Clear();
            ConfirmCleanupPanel.IsVisible = false;
            RequestCleanup.IsVisible = true;
            InspectRun.Content = "Inspect selected run";
            InspectRun.IsEnabled = false;
            RequestCleanup.IsEnabled = false;
            CancelOperation.IsVisible = false;
            CancelOperation.IsEnabled = false;
        }

        RecoveryNotice.IsVisible = !string.IsNullOrWhiteSpace(recovery.Notice);
        RecoveryNotice.Text = recovery.Notice;
        RecoveryNotice.Foreground = recovery.NoticeIsError ? ErrorNoticeBrush : NeutralNoticeBrush;
    }

    private void UpdateInspection(string id)
    {
        var recovery = _recovery;
        ContainerStates.Children.Clear();
        if (recovery.IsCleaning)
        {
            InspectPanel.IsVisible = true;
            InspectSummary.Text = "Cleaning up this run's Docker resources…";
            return;
        }

        if (recovery.IsInspecting)
        {
            InspectPanel.IsVisible = true;
            InspectSummary.Text = "Checking Docker container states for this run…";
            return;
        }

        if (recovery.InspectedRunId != id || recovery.ContainerStates is not { } states)
        {
            InspectPanel.IsVisible = false;
            return;
        }

        InspectPanel.IsVisible = true;
        var at = recovery.InspectedAt is { } inspected
            ? inspected.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : "--:--:--";
        InspectSummary.Text = states.Count == 0
            ? $"Docker containers for this run · checked {at} UTC · none found"
            : $"Docker containers for this run · checked {at} UTC · {DescribeContainers(states.Count)}";
        if (states.Count == 0)
        {
            ContainerStates.Children.Add(new TextBlock
            {
                Text = "No containers remain for this run.",
                Foreground = NeutralNoticeBrush,
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var row in states)
        {
            ContainerStates.Children.Add(new TextBlock
            {
                Text = $"{row.Service}: {row.State}",
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private static string DescribeContainers(int count) =>
        count == 1 ? "1 container" : $"{count} containers";
}
