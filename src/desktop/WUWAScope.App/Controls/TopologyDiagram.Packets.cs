using Avalonia;
using Avalonia.Media;
using WUWAScope.App.ViewModels;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Controls;

public sealed partial class TopologyDiagram
{
    private readonly List<Rect> _packetLabels = [];
    private static readonly IBrush ReplyBrush = new SolidColorBrush(Color.Parse("#08765F"));
    private static readonly IBrush ReplicationBrush = new SolidColorBrush(Color.Parse("#7041B5"));
    private static readonly Pen PacketBorder = new(WhiteBrush, 1);

    private static bool OnLink(MessageState message, LinkState link) =>
        (message.SourceNodeId == link.SourceNodeId && message.TargetNodeId == link.TargetNodeId) ||
        (message.SourceNodeId == link.TargetNodeId && message.TargetNodeId == link.SourceNodeId);

    private static IBrush PacketBrush(MessageState message) => message.IsDelayed ? WarningBrush : message.Kind switch
    {
        MessageKind.Heartbeat => MutedInkBrush,
        MessageKind.TaskResult or MessageKind.ClientResponse or MessageKind.VoteGranted or
            MessageKind.ZabAck or MessageKind.ChordReply or MessageKind.TwoPcVoteYes or MessageKind.TwoPcAck => ReplyBrush,
        MessageKind.ZabProposal or MessageKind.ZabCommit or MessageKind.AppendEntries or
            MessageKind.KafkaIsrSync or MessageKind.TwoPcCommit or MessageKind.SnapshotMarker => ReplicationBrush,
        MessageKind.VoteDenied or MessageKind.TwoPcVoteNo or MessageKind.TwoPcAbort or MessageKind.TamperedBlock => FailureBrush,
        _ => SelectionBrush
    };

    private void DrawPackets(DrawingContext ctx, IReadOnlyList<MessageState> messages,
        LinkState link, IReadOnlyList<Point> route, double renderTimeMs)
    {
        if (messages.Count == 0) return;
        var traffic = messages.Where(m => OnLink(m, link))
            .GroupBy(m => (m.SourceNodeId, m.Kind, m.IsDelayed));
        foreach (var group in traffic)
        {
            var first = group.First();
            var forward = first.SourceNodeId == link.SourceNodeId;
            var brush = PacketBrush(first);
            var text = group.Count() > 1 ? $"{first.Kind.DisplayName()} ×{group.Count()}" : first.PillLabel;
            if (string.IsNullOrWhiteSpace(text)) text = first.Kind.DisplayName();
            if (first.Kind == MessageKind.ChordLookup && link.Id.StartsWith("finger-", StringComparison.Ordinal))
                text = $"Finger · {text}";
            if (first.IsDelayed && !text.Contains("delay", StringComparison.OrdinalIgnoreCase)) text += " · delayed";
            DrawPacketLabel(ctx, route, text, brush, forward);
            DrawArrowHead(ctx, forward ? route[^1] : route[0], forward ? route[^2] : route[1], brush);

            // Only the caption is grouped. Each packet keeps its own simulated clock.
            foreach (var message in group)
            {
                var duration = Math.Max(1, message.DeliverAtMs - message.SentAtMs);
                var progress = Math.Clamp((renderTimeMs - message.SentAtMs) / duration, 0, 1);
                var travelled = RouteLength(route) * progress;
                var point = PointAlongRoute(route, forward ? progress : 1 - progress);
                var radius = message.Kind == MessageKind.Heartbeat ? 3.5 : 5;
                DrawTaperedTrail(ctx, route, travelled,
                    Math.Min(58 / Math.Max(.25, _zoom), RouteLength(route)), forward, brush);
                ctx.DrawEllipse(brush, PacketBorder, point, radius, radius);
            }
        }
    }

    private static double RouteLength(IReadOnlyList<Point> route)
    {
        var length = 0.0;
        for (var i = 1; i < route.Count; i++)
            length += Distance(route[i - 1], route[i]);
        return length;
    }

    private static Point PointAtDistance(IReadOnlyList<Point> route, double distance)
    {
        var remaining = Math.Clamp(distance, 0, RouteLength(route));
        for (var i = 1; i < route.Count; i++)
        {
            var segment = Distance(route[i - 1], route[i]);
            if (remaining <= segment && segment > 0)
            {
                var t = remaining / segment;
                return route[i - 1] + (route[i] - route[i - 1]) * t;
            }
            remaining -= segment;
        }
        return route[^1];
    }

    private static void DrawTaperedTrail(
        DrawingContext ctx,
        IReadOnlyList<Point> route,
        double travelled,
        double desiredLength,
        bool forward,
        IBrush brush)
    {
        var total = RouteLength(route);
        var available = Math.Clamp(travelled, 0, total);
        var length = Math.Min(desiredLength, available);
        if (length <= 0.01) return;

        Point At(double d) => forward
            ? PointAtDistance(route, d)
            : PointAtDistance(route, total - d);

        // A continuous under-stroke prevents gaps at corners; close, overlapping strokes
        // add the smooth color fade toward the moving dot.
        var trailGeometry = new StreamGeometry();
        using (var path = trailGeometry.Open())
        {
            path.BeginFigure(At(available - length), false);
            const int samples = 32;
            for (var i = 1; i <= samples; i++)
                path.LineTo(At(available - length + length * i / samples));
            path.EndFigure(false);
        }
        var sourceColor = brush is SolidColorBrush sourceSolid ? sourceSolid.Color : Colors.SteelBlue;
        var underlay = new SolidColorBrush(Color.FromArgb(88, sourceColor.R, sourceColor.G, sourceColor.B));
        ctx.DrawGeometry(null, new Pen(underlay, 2.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), trailGeometry);

        // Short overlapping round strokes form a continuous tapered fade, not dashes.
        const int segments = 28;
        for (var i = 0; i < segments; i++)
        {
            var from = (double)i / segments;
            var to = (double)(i + 1) / segments;
            var nearDot = (i + 1.0) / segments;
            var aDistance = available - length + length * from;
            var bDistance = available - length + length * to;
            var alpha = (byte)Math.Clamp(15 + nearDot * 220, 0, 235);
            var color = sourceColor;
            var trailBrush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
            var width = 1.7 + nearDot * 1.5;
            ctx.DrawLine(new Pen(trailBrush, width, lineCap: PenLineCap.Round), At(aDistance), At(bDistance));
        }
    }

    private void DrawPacketLabel(DrawingContext ctx, IReadOnlyList<Point> route, string text, IBrush brush, bool forward)
    {
        // Anchor the text beside a segment so it stays readable while the marker moves.
        var arc = SimulationState?.ScenarioId == ChordScenarioId && route.Count > 2;
        var segments = Enumerable.Range(1, route.Count - 1)
            .OrderByDescending(i => arc ? -Math.Abs(i - route.Count / 2) : Distance(route[i - 1], route[i]));
        foreach (var i in segments)
        {
            var a = route[i - 1];
            var b = route[i];
            var horizontal = Math.Abs(b.X - a.X) >= Math.Abs(b.Y - a.Y);
            var arrow = horizontal ? ((b.X > a.X) == forward ? "→" : "←")
                : ((b.Y > a.Y) == forward ? "↓" : "↑");
            var label = CreateText($"{arrow}  {text}", 11, FontWeight.SemiBold, brush, 134);
            var width = label.Width + 14;
            var height = label.Height + 6;
            var mid = (a + b) / 2;
            foreach (var side in new[] { 1, -1 })
            {
                var center = horizontal
                    ? new Point(mid.X, mid.Y - side * (height / 2 + 7))
                    : new Point(mid.X + side * (width / 2 + 7), mid.Y);
                if (arc)
                {
                    // Place labels toward the centre first, clear of the curved packet path.
                    var radial = mid / Distance(default, mid);
                    var clearance = (Math.Abs(radial.X) * width + Math.Abs(radial.Y) * height) / 2 + 12;
                    center = mid - radial * (side * clearance);
                }
                var box = RectFromCenter(center, width, height);
                var bounds = box.Inflate(2);
                if (_hitTargets.Any(h => h.Bounds.Intersects(bounds)) || _packetLabels.Any(r => r.Intersects(bounds))) continue;
                if (!new Rect(ScreenToWorld(default), ScreenToWorld(new Point(Bounds.Width, Bounds.Height))).Contains(bounds)) continue;
                _packetLabels.Add(box);
                ctx.DrawRectangle(WhiteBrush, new Pen(brush, 1), box, 4, 4);
                ctx.DrawText(label, new Point(box.X + 7, box.Y + 3));
                return;
            }
        }
    }
}
