using Avalonia;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Controls;

public sealed partial class TopologyDiagram
{
    private const string ChordScenarioId = "p2p-chord-gossip";

    private Dictionary<string, Rect> BuildChordLayout(IReadOnlyList<NodeState> nodes)
    {
        // Equal slots show successor order, not the size of the key intervals.
        var peers = nodes.OrderBy(n => GetTrailingNumber(n.Id)).ToArray();
        var layout = new Dictionary<string, Rect>();
        var radius = 246 + peers.Where(n => _openObjects.Contains(n.Id))
            .Select(n => DetailHeight(n) / 2).DefaultIfEmpty().Max();
        for (var i = 0; i < peers.Length; i++)
        {
            var node = peers[i];
            var open = _openObjects.Contains(node.Id);
            var angle = Math.Tau * i / peers.Length - Math.PI / 2;
            var center = new Point(radius * Math.Cos(angle), radius * Math.Sin(angle));
            layout[node.Id] = RectFromCenter(center, open ? 216 : 174, 70 + (open ? DetailHeight(node) : 0));
        }
        return layout;
    }

    private IReadOnlyList<Point> BuildChordRoute(LinkState link, bool ring)
    {
        var from = GetNodeRect(link.SourceNodeId);
        var to = GetNodeRect(link.TargetNodeId);
        var arc = ring && !_nodeDragOffsets.ContainsKey(link.SourceNodeId) &&
                  !_nodeDragOffsets.ContainsKey(link.TargetNodeId);
        var start = Math.Atan2(from.Center.Y, from.Center.X);
        var sweep = (Math.Atan2(to.Center.Y, to.Center.X) - start + Math.Tau) % Math.Tau;
        var radius = Distance(default, from.Center);

        Point At(double t)
        {
            if (!arc) return from.Center + (to.Center - from.Center) * t;
            var angle = start + sweep * t;
            return new Point(radius * Math.Cos(angle), radius * Math.Sin(angle));
        }

        // Clip the same path used for arrows and packet motion to the two boxes.
        double Edge(Rect rect, double inside, double outside)
        {
            for (var i = 0; i < 14; i++)
            {
                var mid = (inside + outside) / 2;
                if (rect.Contains(At(mid))) inside = mid;
                else outside = mid;
            }
            return outside;
        }

        var first = Edge(from, 0, 1);
        var last = Edge(to, 1, 0);
        if (last <= first) return [];
        var steps = arc ? 24 : 1;
        var route = new Point[steps + 1];
        for (var i = 0; i <= steps; i++) route[i] = At(first + (last - first) * i / steps);
        return route;
    }
}
