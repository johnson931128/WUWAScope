using Avalonia;
using Avalonia.Media;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Controls;

public sealed partial class TopologyDiagram
{
    // Both clients write to storage and maintain sessions with F1. Keep these
    // paths on opposite sides of the clients, even when a module list opens.
    private Dictionary<string, Rect> BuildZooKeeperLayout(IReadOnlyList<NodeState> nodes)
    {
        var layout = new Dictionary<string, Rect>();
        var top = 0.0;
        foreach (string[] row in new[]
                 {
                     new[] { "zk-storage" },
                     new[] { "zk-c1", "zk-c2" },
                     new[] { "zk-f1" },
                     new[] { "zk-leader", "zk-f2" }
                 })
        {
            var bottom = top;
            for (var i = 0; i < row.Length; i++)
            {
                var node = nodes.Single(n => n.Id == row[i]);
                var height = 72 + (_openObjects.Contains(node.Id) ? node.Modules.Count * DetailRow + 6 : 0);
                var x = (i - (row.Length - 1) * .5) * 336;
                layout[node.Id] = new Rect(x - 108, top, 216, height);
                bottom = Math.Max(bottom, top + height);
            }
            top = bottom + 78;
        }
        return layout;
    }

    private bool UseZooKeeperRoute(string source, string target) =>
        SimulationState?.ScenarioId == ZooKeeperScenarioId &&
        !_nodeDragOffsets.ContainsKey(source) && !_nodeDragOffsets.ContainsKey(target);

    private static IReadOnlyList<Point> BuildZooKeeperRoute(Rect source, Rect target)
    {
        if (source.Top == target.Top)
            return [new(source.Right, source.Top + 36), new(target.Left, target.Top + 36)];

        var down = target.Top > source.Top;
        var direction = Math.Sign(target.Center.X - source.Center.X);
        var start = new Point(source.Center.X + (source.Center.X == 0 ? direction * 48 : 0),
            down ? source.Bottom : source.Top);
        var end = new Point(target.Center.X - (target.Center.X == 0 ? direction * 48 : 0),
            down ? target.Top : target.Bottom);
        var bend = (start.Y + end.Y) / 2;
        return [start, new(start.X, bend), new(end.X, bend), end];
    }

    private static void DrawLinkCaption(DrawingContext ctx, string label, IReadOnlyList<Point> route)
    {
        var a = route[route.Count / 2 - 1];
        var b = route[route.Count / 2];
        var text = CreateText(label, 11.5, FontWeight.Normal, MutedInkBrush, Math.Abs(a.X - b.X) - 8);
        ctx.DrawText(text, new Point((a.X + b.X - text.Width) / 2, a.Y - text.Height - 6));
    }
}
