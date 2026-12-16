using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using WUWAScope.App.Workspace;

namespace WUWAScope.App.Views;

public partial class DockerLabWindow : Window
{
    private const int DefaultWorkers = 3;
    private const int DefaultTaskTimeMs = 650;
    private readonly HashSet<int> _disconnected = [];

    public DockerLabWindow()
    {
        InitializeComponent();
        WorkerCount.ValueChanged += (_, _) =>
        {
            RebuildWorkers();
            UpdateSummary();
        };
        TaskTime.ValueChanged += (_, _) => UpdateSummary();
        RebuildWorkers();
        UpdateSummary();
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

    private void UpdateSummary()
    {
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
        if (_disconnected.Count > 0)
        {
            return;
        }

        var workers = Enumerable.Range(1, WorkerTotal).ToArray();
        await new TeachingWindow(workers, DurationMs, valid: true).ShowDialog(this);
    }

    private void OnBackToLabs(object? sender, RoutedEventArgs e) =>
        BackToLabsRequested?.Invoke(this, EventArgs.Empty);
}
