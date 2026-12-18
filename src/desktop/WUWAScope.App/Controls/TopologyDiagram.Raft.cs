using Avalonia;
using Avalonia.Media;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Controls;

public sealed partial class TopologyDiagram
{
    private static readonly IBrush RaftBlue = new SolidColorBrush(Color.Parse("#126BFF"));
    private static readonly IBrush RaftAmber = new SolidColorBrush(Color.Parse("#B7791F"));
    private static readonly IBrush RaftGreen = new SolidColorBrush(Color.Parse("#31805B"));
    private static readonly IBrush RaftRed = new SolidColorBrush(Color.Parse("#B94B4B"));
    private static readonly IBrush RaftLine = new SolidColorBrush(Color.Parse("#D7DFE8"));
    private static readonly IBrush RaftText = new SolidColorBrush(Color.Parse("#263445"));
    private static readonly IBrush RaftMuted = new SolidColorBrush(Color.Parse("#657386"));
    private static readonly IBrush RaftCardWhite = Brushes.White;
    private static readonly IPen RaftCardPen = new Pen(RaftLine, 1.15, lineJoin: PenLineJoin.Round);
    private static readonly IPen RaftSelectedPen = new Pen(RaftBlue, 1.8, lineJoin: PenLineJoin.Round);
    private static readonly IPen RaftCandidatePen = new Pen(RaftAmber, 1.5, lineJoin: PenLineJoin.Round);
    private static readonly IPen RaftLeaderPen = new Pen(RaftGreen, 1.6, lineJoin: PenLineJoin.Round);

    private Dictionary<string, Rect> BuildRaftLayout(IReadOnlyList<NodeState> nodes)
    {
        var layout = new Dictionary<string, Rect>();
        var peers = nodes.OrderBy(n => GetTrailingNumber(n.Id)).ToArray();
        var compact = Bounds.Width < 700;
        var cardWidth = compact ? 124 : 176;
        var radius = compact
            ? Bounds.Width < 540 ? 136.0 : 164.0
            : 224.0;
        if (peers.Any(n => _openObjects.Contains(n.Id)))
            radius += compact ? 14 : 30;
        for (var i = 0; i < peers.Length; i++)
        {
            var angle = Math.Tau * i / Math.Max(1, peers.Length) - Math.PI / 2;
            var center = new Point(radius * Math.Cos(angle), radius * Math.Sin(angle));
            var headerHeight = compact ? 86 : 106;
            var height = headerHeight + (_openObjects.Contains(peers[i].Id) ? DetailHeight(peers[i]) : 0);
            layout[peers[i].Id] = new Rect(center.X - cardWidth / 2, center.Y - headerHeight / 2,
                cardWidth, height);
        }
        if (peers.Any(n => _openObjects.Contains(n.Id)))
        {
            var separated = SeparateBoxes(peers.Select(n => layout[n.Id]).ToArray(), 18, 24);
            for (var i = 0; i < peers.Length; i++)
                layout[peers[i].Id] = separated[i];
        }
        return layout;
    }

    private void RenderRaftView(DrawingContext ctx, SimulationState state)
    {
        _packetLabels.Clear();
        var nodes = state.Nodes.OrderBy(n => GetTrailingNumber(n.Id)).ToArray();
        var routes = new List<(LinkState Link, IReadOnlyList<Point> Route)>();

        foreach (var link in state.Links)
        {
            if (!_nodeRects.ContainsKey(link.SourceNodeId) || !_nodeRects.ContainsKey(link.TargetNodeId))
                continue;
            var route = BuildRaftRoute(GetNodeRect(link.SourceNodeId), GetNodeRect(link.TargetNodeId));
            routes.Add((link, route));
            var focused = IsHighlightedLink(link) || link.SourceNodeId == SelectedNodeId ||
                          link.TargetNodeId == SelectedNodeId || link.SourceNodeId == _hoveredId ||
                          link.TargetNodeId == _hoveredId;
            var traffic = state.InFlightMessages.Any(m => OnLink(m, link));
            var pen = focused
                ? new Pen(new SolidColorBrush(Color.Parse("#171B22")), 1.65, lineCap: PenLineCap.Round)
                : traffic
                    ? new Pen(new SolidColorBrush(Color.Parse("#343B45")), 1.25, lineCap: PenLineCap.Round)
                    : new Pen(new SolidColorBrush(Color.Parse("#171B22")), 1.05, lineCap: PenLineCap.Round);
            DrawRaftCurve(ctx, route, pen);
            if (traffic)
            {
                foreach (var direction in state.InFlightMessages.Where(m => OnLink(m, link))
                             .Select(m => m.SourceNodeId == link.SourceNodeId).Distinct())
                {
                    var message = state.InFlightMessages.First(m => OnLink(m, link) &&
                        (m.SourceNodeId == link.SourceNodeId) == direction);
                    DrawArrowHead(ctx, direction ? route[^1] : route[0],
                        direction ? route[^2] : route[1], RaftMessageBrush(message));
                }
            }
        }

        foreach (var node in nodes)
            DrawRaftNode(ctx, node, GetNodeRect(node.Id), state);

        var renderTime = VisualTimeMs > 0 ? VisualTimeMs : state.SimulatedTimeMs;
        foreach (var (link, route) in routes)
        {
            foreach (var message in state.InFlightMessages.Where(m => OnLink(m, link)))
            {
                var duration = Math.Max(1, message.DeliverAtMs - message.SentAtMs);
                var progress = Math.Clamp((renderTime - message.SentAtMs) / duration, 0, 1);
                var forward = message.SourceNodeId == link.SourceNodeId;
                var distance = RouteLength(route);
                var travelled = distance * progress;
                var point = PointAlongRoute(route, forward ? progress : 1 - progress);
                var color = RaftMessageBrush(message);
                DrawTaperedTrail(ctx, route, travelled, Math.Min(58 / Math.Max(.25, _zoom), distance), forward, color);
                ctx.DrawEllipse(color, new Pen(Brushes.White, .9), point, 4, 4);
            }
        }
    }

    private void DrawRaftNode(DrawingContext ctx, NodeState node, Rect rect, SimulationState state)
    {
        var selected = node.Id == SelectedNodeId;
        var candidate = node.StatusSummary.StartsWith("Candidate", StringComparison.OrdinalIgnoreCase);
        var leader = node.StatusSummary.StartsWith("LEADER", StringComparison.OrdinalIgnoreCase);
        var failed = node.Health == NodeHealthStatus.Failed;
        var roleBrush = failed ? RaftRed : leader ? RaftGreen : candidate ? RaftAmber : RaftMuted;
        var pen = selected ? RaftSelectedPen : failed ? new Pen(RaftRed, 1.5) :
            leader ? RaftLeaderPen : candidate ? RaftCandidatePen : RaftCardPen;

        ctx.DrawRectangle(RaftCardWhite, pen, rect, 11, 11);
        var compact = rect.Width < 150;
        var iconX = compact ? 18 : 23;
        DrawRaftServerGlyph(ctx, new Point(rect.X + iconX, rect.Y + 25), roleBrush);
        var name = CreateText(node.Name, compact ? 13.5 : 15, FontWeight.SemiBold, RaftText, rect.Width - (compact ? 43 : 58));
        ctx.DrawText(name, new Point(rect.X + (compact ? 33 : 43), rect.Y + 16));

        ctx.DrawEllipse(roleBrush, null, new Point(rect.X + 16, rect.Y + 51), 3.5, 3.5);
        var role = failed ? "Crashed" : leader ? "Leader" : candidate ? "Candidate" : "Follower";
        var roleText = CreateText(role, compact ? 11.5 : 12.5, FontWeight.SemiBold, roleBrush, rect.Width - 34);
        ctx.DrawText(roleText, new Point(rect.X + 27, rect.Y + 45));

        var termText = CreateText($"Term {node.ActiveTaskCount}", compact ? 9.7 : 11.5, FontWeight.Normal, RaftMuted, compact ? 49 : 68);
        ctx.DrawText(termText, new Point(rect.X + (compact ? 7 : 12), rect.Y + (compact ? 58 : 69)));
        var vote = GetRaftVoteText(node, candidate);
        var voteText = CreateText(vote, compact ? 9.3 : 11.5, FontWeight.Normal, RaftMuted, rect.Width - (compact ? 65 : 91));
        ctx.DrawText(voteText, new Point(rect.X + (compact ? 56 : 83), rect.Y + (compact ? 58 : 69)));

        var outgoing = state.InFlightMessages.Where(m => m.SourceNodeId == node.Id)
            .GroupBy(m => m.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToArray();
        if (outgoing.Length > 0)
        {
            var first = outgoing[0];
            var outboundText = outgoing.Length == 1
                ? $"→ {RaftMessageShortName(first.Key)} ×{first.Count()}"
                : $"→ {outgoing.Length} message types ×{state.InFlightMessages.Count(m => m.SourceNodeId == node.Id)}";
            var outbound = CreateText(outboundText, compact ? 8.8 : 9.5, FontWeight.SemiBold,
                RaftMessageBrush(first.First()), rect.Width - 16);
            ctx.DrawText(outbound, new Point(rect.X + 8, rect.Y + (compact ? 72 : 87)));
        }

        if (_openObjects.Contains(node.Id))
        {
            var headerHeight = compact ? 86 : 106;
            var dividerY = rect.Y + headerHeight + 43;
            var messages = state.InFlightMessages;
            var health = CreateText($"Health: {FormatHealth(node.Health)}", 10.5,
                FontWeight.SemiBold, roleBrush, rect.Width - 20);
            var traffic = CreateText(
                $"In {messages.Count(m => m.TargetNodeId == node.Id)} · Out {messages.Count(m => m.SourceNodeId == node.Id)}",
                10.5, FontWeight.Normal, RaftText, rect.Width - 20);
            ctx.DrawText(health, new Point(rect.Left + 10, rect.Y + headerHeight + 4));
            ctx.DrawText(traffic, new Point(rect.Left + 10, rect.Y + headerHeight + 22));
            ctx.DrawLine(new Pen(RaftLine, .8), new Point(rect.Left + 10, dividerY),
                new Point(rect.Right - 10, dividerY));
            for (var i = 0; i < node.Modules.Count; i++)
            {
                var module = node.Modules[i];
                var status = CreateText(FormatModuleStatus(module.Status), 9.5, FontWeight.SemiBold,
                    GetModuleStatusBrush(module.Status), 62);
                var text = CreateText(module.Name, 10.5, FontWeight.Normal, RaftText,
                    rect.Width - status.Width - 28);
                var y = dividerY + 6 + i * 20;
                ctx.DrawText(text, new Point(rect.Left + 10, y));
                ctx.DrawText(status, new Point(rect.Right - status.Width - 10, y));
            }
        }

        var hit = new Rect(rect.Right - 22, rect.Y + 2, 20, 20);
        ctx.DrawEllipse(RaftCardWhite, new Pen(selected ? RaftBlue : RaftLine, 1), hit.Center, 8, 8);
        var plus = CreateText(_openObjects.Contains(node.Id) ? "−" : "+", 13, FontWeight.SemiBold,
            selected ? RaftBlue : RaftMuted, 15);
        ctx.DrawText(plus, new Point(hit.Center.X - plus.Width / 2, hit.Center.Y - plus.Height / 2));
        _hitTargets.Add(new HitTarget(node.Id, IsModule: false, rect));
    }

    private static string GetRaftVoteText(NodeState node, bool candidate)
    {
        if (candidate)
        {
            var open = node.StatusSummary.IndexOf('(');
            var end = node.StatusSummary.IndexOf(')', open + 1);
            if (open >= 0 && end > open)
                return $"Votes {node.StatusSummary[(open + 1)..end]}";
        }

        var state = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-state", StringComparison.Ordinal));
        if (state?.Counters.TryGetValue("Voted For (Durable)", out var voter) == true)
            return voter == "None" ? "Vote · none" : $"Vote · {voter.Replace("Node ", "N", StringComparison.Ordinal)}";
        return "Vote unavailable";
    }

    private static string RaftMessageShortName(MessageKind kind) => kind switch
    {
        MessageKind.RequestVote => "Request vote",
        MessageKind.VoteGranted => "Vote granted",
        MessageKind.VoteDenied => "Vote denied",
        MessageKind.AppendEntries => "Heartbeat",
        _ => kind.ToString()
    };

    private static void DrawRaftServerGlyph(DrawingContext ctx, Point center, IBrush color)
    {
        var pen = new Pen(color, 1.15, lineJoin: PenLineJoin.Round);
        for (var i = -1; i <= 1; i++)
        {
            var y = center.Y + i * 5;
            var r = new Rect(center.X - 7, y - 2, 14, 4);
            ctx.DrawRectangle(null, pen, r, 1.4, 1.4);
            ctx.DrawEllipse(color, null, new Point(center.X + 4, y), 0.8, 0.8);
        }
    }

    private static IBrush RaftMessageBrush(MessageState message) =>
        message.IsDelayed ? RaftAmber : message.Kind switch
        {
            MessageKind.RequestVote => RaftBlue,
            MessageKind.VoteGranted => RaftGreen,
            MessageKind.VoteDenied => RaftRed,
            MessageKind.AppendEntries => RaftBlue,
            _ => RaftMuted
        };

    private IReadOnlyList<Point> BuildRaftRoute(Rect source, Rect target)
    {
        var delta = target.Center - source.Center;
        var distance = Math.Max(1, Distance(source.Center, target.Center));
        var unit = delta / distance;
        var sourceRadius = 1 / Math.Max(Math.Abs(unit.X) / (source.Width / 2), Math.Abs(unit.Y) / (source.Height / 2));
        var targetRadius = 1 / Math.Max(Math.Abs(unit.X) / (target.Width / 2), Math.Abs(unit.Y) / (target.Height / 2));
        var start = source.Center + unit * sourceRadius;
        var end = target.Center - unit * targetRadius;
        // A stable gentle bow separates crossing peer links without suggesting extra topology.
        var normal = new Vector(-unit.Y, unit.X);
        var sign = source.Center.X + source.Center.Y < target.Center.X + target.Center.Y ? 1 : -1;
        var control = (start + end) / 2 + normal * (sign * 22);
        const int samples = 12;
        var points = new Point[samples + 1];
        for (var i = 0; i <= samples; i++)
        {
            var t = (double)i / samples;
            var oneMinus = 1 - t;
            points[i] = start * (oneMinus * oneMinus) +
                        control * (2 * oneMinus * t) +
                        end * (t * t);
        }
        return points;
    }

    private static void DrawRaftCurve(DrawingContext ctx, IReadOnlyList<Point> route, IPen pen)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(route[0], false);
            for (var i = 1; i < route.Count; i++)
                path.LineTo(route[i]);
            path.EndFigure(false);
        }
        ctx.DrawGeometry(null, pen, geometry);
    }

}
