using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using WUWAScope.App.ViewModels;
using WUWAScope.App.Views;
using WUWAScope.Simulation.Engine;

namespace WUWAScope.App;

/// <summary>
/// Opens the lab chooser or one of the two labs. Windows are swapped before the old one closes
/// so the application never shuts down or leaves a hidden window behind while navigating.
/// </summary>
public sealed class LabLauncher
{
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private MainWindowViewModel? _algorithmViewModel;

    public LabLauncher(IClassicDesktopStyleApplicationLifetime desktop) => _desktop = desktop;

    public void Start(IReadOnlyList<string>? args)
    {
        var plan = LabLaunchPlan.Parse(args);
        switch (plan.Start)
        {
            case LabStart.Docker:
                ShowDockerLab();
                break;
            case LabStart.Algorithm:
                ShowAlgorithmLab(plan.Arguments);
                break;
            default:
                ShowChooser();
                break;
        }
    }

    public void ShowChooser()
    {
        var chooser = new LabChooserWindow();
        chooser.AlgorithmLabRequested += (_, _) => ShowAlgorithmLab([]);
        chooser.DockerLabRequested += (_, _) => ShowDockerLab();
        Present(chooser);
    }

    public void ShowAlgorithmLab(IReadOnlyList<string>? args)
    {
        // Create the simulation only when Algorithm Lab is actually opened. Returning to it
        // from the chooser reuses the same engine and view model so draft edits, navigation,
        // selection and the current run stay intact.
        if (_algorithmViewModel is null)
        {
            _algorithmViewModel = new MainWindowViewModel(new DiscreteEventSimulationEngine());
            ApplySimulationArguments(_algorithmViewModel, args);
        }

        Present(new MainWindow
        {
            DataContext = _algorithmViewModel,
            BackToLabsRequested = ShowChooser
        });
    }

    public void ShowDockerLab()
    {
        var window = new DockerLabWindow();
        window.BackToLabsRequested += (_, _) => ShowChooser();
        Present(window);
    }

    private static void ApplySimulationArguments(MainWindowViewModel viewModel, IReadOnlyList<string>? args)
    {
        if (args is null)
        {
            return;
        }

        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--scenario", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                viewModel.SelectScenarioCommand.Execute(args[i + 1]);
            }
            else if (string.Equals(args[i], "--open-node", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                viewModel.OpenNodeCommand.Execute(args[i + 1]);
            }
            else if (string.Equals(args[i], "--autoplay", StringComparison.OrdinalIgnoreCase))
            {
                viewModel.PlaySimulationCommand.Execute(null);
            }
            else if (string.Equals(args[i], "--tab", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                if (string.Equals(args[i + 1], "info", StringComparison.OrdinalIgnoreCase))
                {
                    viewModel.IsRightInspectorOpen = true;
                    viewModel.ShowExplainTabCommand.Execute(null);
                }
            }
        }
    }

    private void Present(Window window)
    {
        var previous = _desktop.MainWindow;
        _desktop.MainWindow = window;

        // The lifetime shows the first main window itself after startup finishes.
        if (previous is null)
        {
            return;
        }

        window.Show();
        if (!ReferenceEquals(previous, window))
        {
            previous.Close();
        }
    }
}
