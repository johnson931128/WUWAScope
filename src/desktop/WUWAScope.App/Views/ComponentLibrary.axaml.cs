using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using WUWAScope.App.Controls;
using WUWAScope.App.ViewModels;

namespace WUWAScope.App.Views;

public partial class ComponentLibrary : UserControl
{
    private const double TileDragThresholdPx = 6.0;
    private static readonly TimeSpan ClickSuppressionWindow = TimeSpan.FromMilliseconds(300);

    private Button? _pressedTile;
    private ComponentTileItem? _pressedTileItem;
    private Point _tilePressStart;
    private bool _isTileDragInProgress;
    private DateTime _lastTileDragEndUtc = DateTime.MinValue;

    public ComponentLibrary()
    {
        InitializeComponent();

        // Buttons mark pointer press/release as handled, so listen during the tunnel
        // phase to follow a drag before the tile turns the gesture into a click.
        AddHandler(PointerPressedEvent, OnLibraryPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnLibraryPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnLibraryPointerReleased, RoutingStrategies.Tunnel);
    }

    private void OnTileClicked(object? sender, RoutedEventArgs e)
    {
        // A drag ends with the pointer over the tile; the Button can still raise Click.
        // Ignore that click so dragging never also adds a second worker.
        if (DateTime.UtcNow - _lastTileDragEndUtc < ClickSuppressionWindow)
        {
            return;
        }

        if (sender is Button { DataContext: ComponentTileItem tile } &&
            DataContext is MainWindowViewModel vm)
        {
            vm.ActivateComponent(tile);
        }
    }

    private void OnLibraryPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var button = FindTileButton(e.Source);
        if (button?.DataContext is not ComponentTileItem { IsDraftAdd: true, IsEnabled: true } tile ||
            !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _pressedTile = button;
        _pressedTileItem = tile;
        _tilePressStart = e.GetPosition(this);
        // Button captures the press and must keep it through its own click handler.
    }

    private async void OnLibraryPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isTileDragInProgress ||
            _pressedTile is null ||
            _pressedTileItem is not { IsDraftAdd: true, IsEnabled: true } ||
            !e.GetCurrentPoint(_pressedTile).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var position = e.GetPosition(this);
        var dx = position.X - _tilePressStart.X;
        var dy = position.Y - _tilePressStart.Y;
        if (Math.Sqrt(dx * dx + dy * dy) < TileDragThresholdPx)
        {
            return;
        }

        _isTileDragInProgress = true;
        try
        {
            var data = new DataObject();
            data.Set(TopologyDiagram.WorkerDragFormat, "task-scheduling");
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Worker drag could not start: {ex}");
        }
        finally
        {
            if (_pressedTile is not null)
            {
                e.Pointer.Capture(null);
            }

            _lastTileDragEndUtc = DateTime.UtcNow;
            _isTileDragInProgress = false;
            _pressedTile = null;
            _pressedTileItem = null;
        }
    }

    private void OnLibraryPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isTileDragInProgress)
        {
            return;
        }

        _pressedTile = null;
        _pressedTileItem = null;
    }

    private static Button? FindTileButton(object? source)
    {
        if (source is Button button)
        {
            return button;
        }

        return (source as Visual)?.FindAncestorOfType<Button>();
    }
}

/// <summary>
/// Small flat line drawing for a palette tile, drawn in a 44 x 30 box and scaled to fit.
/// The shape is decoration only: the tile's meaning comes from its record and command,
/// and the accessible name is supplied by <c>AutomationProperties.Name</c>.
/// </summary>
public sealed class ComponentGlyph : Control
{
    public static readonly StyledProperty<string> KindProperty =
        AvaloniaProperty.Register<ComponentGlyph, string>(nameof(Kind), "node");

    private static readonly IBrush Paper = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush Fill = new SolidColorBrush(Color.Parse("#EAF1FB"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#C5D9FA"));
    private static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#3E4756"));

    private static readonly IPen Outline = new Pen(new SolidColorBrush(Color.Parse("#3E4756")), 1.2);
    private static readonly IPen Faint = new Pen(new SolidColorBrush(Color.Parse("#A7B0BF")), 1.0);

    public string Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    static ComponentGlyph()
    {
        AffectsRender<ComponentGlyph>(KindProperty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        using var transform = context.PushTransform(Matrix.CreateScale(width / 44.0, height / 30.0));

        void Box(double x, double y, double w, double h, IBrush? brush = null, double radius = 2) =>
            context.DrawRectangle(brush ?? Paper, Outline, new Rect(x, y, w, h), radius, radius);

        void Dot(double x, double y, double radius = 2.5, IBrush? brush = null) =>
            context.DrawEllipse(brush ?? Accent, Outline, new Point(x, y), radius, radius);

        void Line(double x1, double y1, double x2, double y2) =>
            context.DrawLine(Faint, new Point(x1, y1), new Point(x2, y2));

        switch (Kind)
        {
            case "client":
                Box(8, 5, 28, 17, Fill, 3);
                Box(11, 8, 22, 9, Paper, 1);
                Line(22, 22, 22, 25);
                Line(15, 25, 29, 25);
                Dot(33, 10, 1.6, Ink);
                break;

            case "coordinator":
                Line(22, 15, 11, 7);
                Line(22, 15, 11, 23);
                Line(22, 15, 33, 15);
                Dot(11, 7, 3);
                Dot(11, 23, 3);
                Dot(33, 15, 3);
                Dot(22, 15, 4.5, Fill);
                Dot(22, 15, 1.8, Ink);
                break;

            case "worker":
                Box(11, 5, 22, 20, Fill, 2);
                Line(15, 11, 29, 11);
                Line(15, 16, 29, 16);
                Dot(16, 21, 1.4, Ink);
                Line(22, 25, 22, 27);
                Line(17, 27, 27, 27);
                break;

            case "server":
                Box(11, 4, 22, 6.5, Fill, 1.5);
                Box(11, 12, 22, 6.5, Fill, 1.5);
                Box(11, 20, 22, 6.5, Fill, 1.5);
                Dot(15.5, 7.2, 1.1, Ink);
                Dot(15.5, 15.2, 1.1, Ink);
                Dot(15.5, 23.2, 1.1, Ink);
                Line(20, 7.2, 29, 7.2);
                Line(20, 15.2, 29, 15.2);
                Line(20, 23.2, 29, 23.2);
                break;

            case "process":
                context.DrawEllipse(Paper, Outline, new Point(22, 15), 10, 10);
                Line(22, 15, 22, 8);
                Line(22, 15, 28, 18);
                Dot(22, 15, 1.6, Ink);
                Dot(34, 6, 2.2);
                break;

            case "account":
                Box(7, 10, 21, 13, Fill, 2);
                Box(16, 6, 21, 13, Paper, 2);
                Line(20, 11, 33, 11);
                Line(20, 15, 29, 15);
                break;

            case "peer":
                Line(13, 8, 31, 8);
                Line(13, 8, 22, 23);
                Line(31, 8, 22, 23);
                Dot(13, 8, 3.6, Paper);
                Dot(31, 8, 3.6, Paper);
                Dot(22, 23, 3.6, Paper);
                break;

            case "storage":
                context.DrawRectangle(Fill, Outline, new Rect(13, 8, 18, 14));
                context.DrawEllipse(Fill, Outline, new Point(22, 8), 9, 3);
                context.DrawEllipse(Fill, Outline, new Point(22, 22), 9, 3);
                context.DrawEllipse(null, Faint, new Point(22, 15), 9, 3);
                break;

            case "broker":
                Box(9, 15, 26, 9, Fill, 2);
                Line(9, 10, 35, 10);
                Line(14, 10, 14, 15);
                Line(22, 10, 22, 15);
                Line(30, 10, 30, 15);
                context.DrawRectangle(Accent, null, new Rect(13, 17.5, 3.2, 4), 1, 1);
                context.DrawRectangle(Accent, null, new Rect(20.4, 17.5, 3.2, 4), 1, 1);
                context.DrawRectangle(Accent, null, new Rect(27.8, 17.5, 3.2, 4), 1, 1);
                break;

            case "miner":
                Box(13, 11, 18, 13, Fill, 1);
                Line(13, 11, 18, 7);
                Line(31, 11, 36, 7);
                Line(18, 7, 36, 7);
                Line(36, 7, 36, 20);
                Line(31, 24, 36, 20);
                Line(18, 7, 18, 11);
                break;

            case "node":
                Box(7, 7, 15, 11, Fill, 2);
                Box(23, 14, 14, 11, Paper, 2);
                Line(22, 12, 23, 14);
                Dot(14.5, 12.5, 1.4, Ink);
                break;

            case "metadata":
            {
                var geometry = new StreamGeometry();
                using (var path = geometry.Open())
                {
                    path.BeginFigure(new Point(12, 5), true);
                    path.LineTo(new Point(26, 5));
                    path.LineTo(new Point(32, 11));
                    path.LineTo(new Point(32, 26));
                    path.LineTo(new Point(12, 26));
                    path.EndFigure(true);
                }

                context.DrawGeometry(Fill, Outline, geometry);
                Line(26, 5, 26, 11);
                Line(26, 11, 32, 11);
                Line(16, 17, 28, 17);
                Line(16, 21, 25, 21);
                break;
            }

            case "memory":
                Box(10, 6, 10, 8, Fill, 1);
                Box(23, 6, 10, 8, Fill, 1);
                Box(10, 16, 10, 8, Fill, 1);
                Box(23, 16, 10, 8, Fill, 1);
                Line(15, 6, 15, 4);
                Line(28, 6, 28, 4);
                break;

            case "compactor":
                Box(6, 10, 12, 11, Fill, 2);
                Box(26, 10, 12, 11, Fill, 2);
                Line(20, 14, 26, 14);
                Line(23, 10.5, 26, 14);
                Line(23, 17.5, 26, 14);
                Dot(22, 24, 1.8);
                break;

            default:
                Box(10, 9, 24, 13, Fill, 2);
                Dot(22, 15.5, 2.2, Paper);
                break;
        }
    }
}
