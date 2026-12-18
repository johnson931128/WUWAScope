using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using WUWAScope.App.ViewModels;

namespace WUWAScope.App.Views;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _playbackTimer;
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private double _lastFrameSeconds;
    private MainWindowViewModel? _attachedViewModel;
    private string? _lastScenarioId;
    private bool _changingResponsiveSidebar;
    private bool _leftSidebarCollapsedForInspector;

    /// <summary>Set by the launcher to return to the lab chooser. Null keeps the window standalone.</summary>
    public Action? BackToLabsRequested { get; init; }

    private void OnBackToLabsClicked(object? sender, RoutedEventArgs e)
    {
        PauseIfPlaying();
        BackToLabsRequested?.Invoke();
    }

    private void PauseIfPlaying()
    {
        if (DataContext is MainWindowViewModel { IsPlaying: true } vm)
        {
            vm.PauseSimulation();
        }
    }

    private async void OpenTeachingRun(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { CanEditDesign: true } vm) return;
        vm.PauseSimulation();
        await new TeachingWindow(vm.DraftWorkerNumbers, vm.DraftDurationMs, vm.CanApplyDesign).ShowDialog(this);
    }

    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += (_, _) => AdjustSidebarForAvailableWidth();

        TopologyCanvas.NodeSelected += nodeId =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.SelectNodeCommand.Execute(nodeId);
            }
        };

        TopologyCanvas.NodeDoubleClicked += nodeId =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.OpenNodeCommand.Execute(nodeId);
            }
        };

        TopologyCanvas.ModuleSelected += moduleId =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.SelectModuleCommand.Execute(moduleId);
            }
        };

        TopologyCanvas.WorkerDropRequested += (x, y) =>
            DataContext is MainWindowViewModel vm ? vm.AddWorkerAt(x, y) : null;
        TopologyCanvas.FixedNodeMoved += (id, center) =>
        {
            if (DataContext is MainWindowViewModel vm) vm.MoveFixedNode(id, center);
        };

        TopologyCanvas.WorkerLinkRequested += (number, connected) =>
        {
            if (DataContext is MainWindowViewModel vm) vm.SetWorkerLink(number, connected);
        };
        TopologyCanvas.PlacementError += message =>
        {
            if (DataContext is MainWindowViewModel vm) vm.DesignMessage = message;
        };

        TopologyCanvas.WorkerRemoveRequested += workerNumber =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.RemoveWorkerByNumber(workerNumber);
            }
        };

        TopologyCanvas.WorkerMoveRequested += (workerNumber, x, y) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.MoveWorker(workerNumber, x, y);
            }
        };

        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                AttachViewModel(vm);
            }
        };

        // 60 FPS UI clock strictly driving visual interpolation & calling engine.Step() at exact simulated timestamps
        _playbackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _playbackTimer.Tick += OnPlaybackTick;
        _playbackTimer.Start();

        Closed += (_, _) =>
        {
            _playbackTimer.Stop();
            DetachViewModel();
        };
    }

    private void OnLayoutResetRequested() => TopologyCanvas.ResetCustomLayout();

    private void AttachViewModel(MainWindowViewModel vm)
    {
        if (ReferenceEquals(_attachedViewModel, vm))
        {
            return;
        }

        DetachViewModel();

        _attachedViewModel = vm;
        _lastScenarioId = vm.CurrentState.ScenarioId;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.LayoutResetRequested += OnLayoutResetRequested;
    }

    private void DetachViewModel()
    {
        if (_attachedViewModel is null)
        {
            return;
        }

        _attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _attachedViewModel.LayoutResetRequested -= OnLayoutResetRequested;
        _attachedViewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainWindowViewModel vm) return;
        if (e.PropertyName == nameof(MainWindowViewModel.IsRightInspectorOpen))
        {
            AdjustSidebarForAvailableWidth();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsLeftSidebarOpen) &&
                 !_changingResponsiveSidebar)
        {
            // An explicit Explorer toggle takes precedence over responsive behavior.
            _leftSidebarCollapsedForInspector = false;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.IsComponentsTabSelected)
            or nameof(MainWindowViewModel.LibrarySearchText))
        {
            LibraryScroll.ScrollToHome();
        }
        if (e.PropertyName != nameof(MainWindowViewModel.CurrentState))
        {
            return;
        }

        var scenarioId = vm.CurrentState.ScenarioId;
        if (string.Equals(scenarioId, _lastScenarioId, StringComparison.Ordinal))
        {
            return;
        }

        // A new template starts from its own layout. Applying a draft in the same template
        // keeps the stored worker positions so surviving nodes stay where the user put them.
        _lastScenarioId = scenarioId;
        LibraryScroll.ScrollToHome();
        OutlineScroll.ScrollToHome();
        TopologyCanvas.ResetCustomLayout();
        vm.ClearWorkerPositions();
    }

    private void SizeOutline(object? sender, SizeChangedEventArgs e)
    {
        var height = LibraryArea.Bounds.Height;
        LibraryScroll.MaxHeight = Math.Min(360, height * .48);
    }

    private void AdjustSidebarForAvailableWidth()
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (Bounds.Width < 1100 && vm.IsRightInspectorOpen && vm.IsLeftSidebarOpen)
        {
            _leftSidebarCollapsedForInspector = true;
            _changingResponsiveSidebar = true;
            vm.IsLeftSidebarOpen = false;
            _changingResponsiveSidebar = false;
        }
        else if (Bounds.Width >= 1100 && _leftSidebarCollapsedForInspector)
        {
            RestoreResponsiveSidebar(vm);
        }
        else if (!vm.IsRightInspectorOpen && _leftSidebarCollapsedForInspector)
        {
            RestoreResponsiveSidebar(vm);
        }
    }

    private void RestoreResponsiveSidebar(MainWindowViewModel vm)
    {
        _leftSidebarCollapsedForInspector = false;
        _changingResponsiveSidebar = true;
        vm.IsLeftSidebarOpen = true;
        _changingResponsiveSidebar = false;
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        var nowSec = _frameClock.Elapsed.TotalSeconds;
        var dt = Math.Max(0, nowSec - _lastFrameSeconds);
        _lastFrameSeconds = nowSec;

        if (DataContext is MainWindowViewModel vm && vm.IsPlaying)
        {
            vm.AdvancePlaybackFrame(dt);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        // Ignore single-key shortcuts while typing in a TextBox
        if (FocusManager?.GetFocusedElement() is TextBox)
        {
            return;
        }

        if (e.Key == Key.Delete && TopologyCanvas.TryRemoveSelectedWorker())
        {
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.CanGoBack)
        {
            vm.GoBackCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && vm.CanRunLivePlayback)
        {
            vm.TogglePlayPauseCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.N && e.KeyModifiers == KeyModifiers.None && vm.CanRunLivePlayback)
        {
            vm.StepSimulationCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.R && e.KeyModifiers == KeyModifiers.None)
        {
            vm.ResetSimulationCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnZoomInClicked(object? sender, RoutedEventArgs e) => TopologyCanvas.ZoomIn();

    private void OnZoomOutClicked(object? sender, RoutedEventArgs e) => TopologyCanvas.ZoomOut();

    private void OnFitViewClicked(object? sender, RoutedEventArgs e) => TopologyCanvas.FitToView();

    private void OnResetLayoutClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.ClearWorkerPositions();
        }
        TopologyCanvas.ResetCustomLayout();
    }

    private async void OnSaveDesignClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Task Scheduling design",
                SuggestedFileName = "task-scheduling-design.json",
                DefaultExtension = "json",
                ShowOverwritePrompt = true,
                FileTypeChoices =
                [
                    new FilePickerFileType("WUWAScope design (JSON)")
                    {
                        Patterns = ["*.json"]
                    }
                ]
            });

            if (file is null)
            {
                return;
            }

            using (file)
            await using (var stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek) stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(vm.ExportDesign());
            }
            vm.DesignMessage = "Design saved.";
        }
        catch (Exception ex)
        {
            vm.DesignMessage = $"⚠ Could not save the design: {ex.Message}";
        }
    }

    private async void OnOpenDesignClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open Task Scheduling design",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("WUWAScope design (JSON)")
                    {
                        Patterns = ["*.json"]
                    }
                ]
            });

            if (files.Count == 0)
            {
                return;
            }

            using var file = files[0];
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            var json = await reader.ReadToEndAsync();
            vm.ImportDesign(json);
        }
        catch (FormatException ex)
        {
            vm.DesignMessage = $"⚠ That file is not a valid design: {ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            vm.DesignMessage = $"⚠ {ex.Message}";
        }
        catch (Exception ex)
        {
            vm.DesignMessage = $"⚠ Could not open the design: {ex.Message}";
        }
    }
}
