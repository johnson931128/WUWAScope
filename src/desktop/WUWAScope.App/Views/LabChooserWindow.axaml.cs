using Avalonia.Controls;
using Avalonia.Interactivity;

namespace WUWAScope.App.Views;

public partial class LabChooserWindow : Window
{
    public LabChooserWindow()
    {
        InitializeComponent();
    }

    public event EventHandler? AlgorithmLabRequested;

    public event EventHandler? DockerLabRequested;

    private void OnAlgorithmLab(object? sender, RoutedEventArgs e) =>
        AlgorithmLabRequested?.Invoke(this, EventArgs.Empty);

    private void OnDockerLab(object? sender, RoutedEventArgs e) =>
        DockerLabRequested?.Invoke(this, EventArgs.Empty);
}
