using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace WUWAScope.App.Views;

public partial class ComponentLibrary : UserControl
{
    public ComponentLibrary()
    {
        InitializeComponent();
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
