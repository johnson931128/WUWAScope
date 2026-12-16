using WUWAScope.Docker;

namespace WUWAScope.App.ViewModels;

public sealed partial class EtcdExperimentViewModel
{
    // Observations -------------------------------------------------------

    public EtcdNode[]? FreshNodes(DateTimeOffset now)
    {
        if (_lastNodes is null || _observationFailed || _lastObservedAt is not { } at) return null;
        return now - at > ObserveStaleAfter ? null : _lastNodes;
    }

    public void ApplyObservation(EtcdNode[] nodes, DateTimeOffset at)
    {
        var normalized = Normalize(nodes);
        _lastNodes = normalized;
        _lastObservedAt = at;
        _observationFailed = false;
        _observationError = null;
        foreach (var node in normalized)
        {
            if (node.Error is null && node.Revision is { } revision && revision > _highestRevision)
            {
                _highestRevision = revision;
            }
        }

        if (_deployCompleted && _clusterBaselineRef is null &&
            TryDescribeReadyCluster(normalized, out var description, out var clusterId, out var leaderId, out var leaderService))
        {
            _clusterId = clusterId;
            _clusterLeaderId = leaderId;
            _clusterLeaderService = leaderService;
            _clusterBaselineRef = Log("observation", description);
        }

        EvaluateWindows(normalized, at);
    }

    public void MarkObservationFailed(string message, DateTimeOffset at)
    {
        _observationFailed = true;
        _observationError = Clean(message);
        if (_stopCompleted && _leadershipVerdict == EtcdVerdict.Pending && !_newLeaderObserved)
        {
            NoteLeadershipGap(_observationError, at);
        }

        if (_restartCompleted && _rejoinVerdict == EtcdVerdict.Pending)
        {
            NoteRejoinGap(_observationError, at);
        }
    }

    public void EvaluateTime(DateTimeOffset now)
    {
        if (_stopCompleted && _leadershipVerdict == EtcdVerdict.Pending && !_newLeaderObserved &&
            _stopCompletedAt is { } stopAt && now >= stopAt + ObservationDeadline)
        {
            if (FreshNodes(now) is null)
            {
                NoteLeadershipGap("No fresh observation covered the end of the leadership window.", now);
            }

            ResolveLeadershipDeadline(now, _lastNodes);
        }

        if (_restartCompleted && _rejoinVerdict == EtcdVerdict.Pending &&
            _restartCompletedAt is { } restartAt && now >= restartAt + ObservationDeadline)
        {
            if (FreshNodes(now) is null)
            {
                NoteRejoinGap("No fresh observation covered the end of the rejoin window.", now);
            }

            ResolveRejoinDeadline(now, _lastNodes);
        }
    }

    public bool TryUnanimousLeader(
        DateTimeOffset now,
        out string leaderId,
        out string leaderService,
        out IReadOnlyDictionary<string, string> memberIds)
    {
        leaderId = "";
        leaderService = "";
        memberIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var nodes = FreshNodes(now);
        if (nodes is null || nodes.Length != MemberNames.Length) return false;
        if (nodes.Any(node => node.Error is not null || node.MemberId is null ||
                              node.LeaderId is null || node.Voting != true))
        {
            return false;
        }

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!ids.TryAdd(node.Service, node.MemberId!)) return false;
        }

        if (ids.Values.Distinct(StringComparer.Ordinal).Count() != MemberNames.Length) return false;
        var leader = nodes[0].LeaderId!;
        if (nodes.Any(node => !string.Equals(node.LeaderId, leader, StringComparison.Ordinal))) return false;
        var leaderNode = nodes.FirstOrDefault(node => string.Equals(node.MemberId, leader, StringComparison.Ordinal));
        if (leaderNode is null) return false;
        leaderId = leader;
        leaderService = leaderNode.Service;
        memberIds = ids;
        return true;
    }

    private static EtcdNode[] Normalize(EtcdNode[]? nodes)
    {
        var map = new Dictionary<string, EtcdNode>(StringComparer.Ordinal);
        if (nodes is not null)
        {
            foreach (var node in nodes)
            {
                if (!string.IsNullOrWhiteSpace(node.Service)) map[node.Service] = node;
            }
        }

        return MemberNames.Select(service =>
            map.TryGetValue(service, out var node)
                ? node
                : new EtcdNode(service, "unknown", null, null, null, null, null, "No observation returned for this member.")).ToArray();
    }

    private static bool TryDescribeReadyCluster(
        EtcdNode[] nodes,
        out string description,
        out string clusterId,
        out string leaderId,
        out string leaderService)
    {
        description = "";
        clusterId = "";
        leaderId = "";
        leaderService = "";
        if (nodes.Length != MemberNames.Length) return false;
        if (nodes.Any(node => node.Error is not null || node.ClusterId is null || node.MemberId is null ||
                              node.LeaderId is null || node.Voting != true))
        {
            return false;
        }

        if (nodes.Select(node => node.ClusterId).Distinct(StringComparer.Ordinal).Count() != 1) return false;
        if (nodes.Select(node => node.MemberId).Distinct(StringComparer.Ordinal).Count() != MemberNames.Length) return false;
        var leader = nodes[0].LeaderId!;
        if (nodes.Any(node => !string.Equals(node.LeaderId, leader, StringComparison.Ordinal))) return false;
        var leaderNode = nodes.FirstOrDefault(node => string.Equals(node.MemberId, leader, StringComparison.Ordinal));
        if (leaderNode is null) return false;
        clusterId = nodes[0].ClusterId!;
        leaderId = leader;
        leaderService = leaderNode.Service;
        var members = string.Join(", ", nodes.Select(node => $"{node.Service} member {node.MemberId}"));
        description =
            $"Three voting members report cluster {clusterId}: {members}. Current leader: {leaderService} (member {leaderId}).";
        return true;
    }

    private void EvaluateWindows(EtcdNode[] nodes, DateTimeOffset at)
    {
        if (_stopCompleted && !_newLeaderObserved && _leadershipVerdict == EtcdVerdict.Pending)
        {
            if (_stopCompletedAt is { } stopAt && at >= stopAt + ObservationDeadline)
            {
                ResolveLeadershipDeadline(at, nodes);
            }
            else
            {
                EvaluateLeadershipObservation(nodes, at);
            }
        }

        if (_restartCompleted && _rejoinVerdict == EtcdVerdict.Pending)
        {
            if (_restartCompletedAt is { } restartAt && at >= restartAt + ObservationDeadline)
            {
                ResolveRejoinDeadline(at, nodes);
            }
            else
            {
                EvaluateRejoinObservation(nodes, at);
            }
        }
    }

    private void EvaluateLeadershipObservation(EtcdNode[] nodes, DateTimeOffset at)
    {
        // Only the two surviving members are observed for the new leader. The stopped member is
        // expected to fail its status call; that is the requested fault, not an observation gap.
        var remaining = MemberNames.Where(service => !string.Equals(service, _stoppedService, StringComparison.Ordinal)).ToArray();
        var reports = remaining.Select(service => nodes.FirstOrDefault(node => string.Equals(node.Service, service, StringComparison.Ordinal))).ToArray();
        var incomplete = new List<string>();
        for (var i = 0; i < remaining.Length; i++)
        {
            var report = reports[i];
            if (report is null || report.Error is not null || report.MemberId is null || report.Voting is null)
            {
                var reason = report?.Error ?? "no member ID reported";
                incomplete.Add($"{remaining[i]}: {Clean(reason)}");
            }
        }

        if (incomplete.Count > 0)
        {
            NoteLeadershipGap(string.Join("; ", incomplete), at);
            return;
        }

        _leadershipGapOpen = false;
        if (reports.Any(report => report!.Voting != true)) return;
        if (reports.Any(report => report!.LeaderId is null))
        {
            NoteLeadershipGap("a surviving member did not report a leader ID", at);
            return;
        }
        var leaders = reports.Select(report => report!.LeaderId!).Distinct(StringComparer.Ordinal).ToArray();
        if (leaders.Length != 1) return;
        var newLeaderId = leaders[0];
        if (string.Equals(newLeaderId, _stoppedMemberId, StringComparison.Ordinal)) return;
        var leaderReport = reports.FirstOrDefault(report => string.Equals(report!.MemberId, newLeaderId, StringComparison.Ordinal));
        if (leaderReport is null) return;

        _newLeaderObserved = true;
        _newLeaderId = newLeaderId;
        _newLeaderService = leaderReport!.Service;
        _newLeaderObservedAt = at;
        var observationRef = Log("observation",
            $"After the stop, {string.Join(" and ", remaining)} both report leader {newLeaderId} ({leaderReport.Service}). " +
            $"Reports: {string.Join("; ", reports.Select(report => $"{report!.Service} member {report.MemberId}, revision {report.Revision?.ToString() ?? "unknown"}, container {report.Container}"))}.");
        _newLeaderObservationRef = observationRef;
        var elapsed = at - (_stopCompletedAt ?? at);
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var references = new List<int>();
        references.AddRange(StopRefs());
        references.AddRange(_leadershipGapRefs);
        references.Add(observationRef);
        if (_leadershipGapSeen)
        {
            ResolveLeadership(EtcdVerdict.Inconclusive,
                $"Both remaining members reported {leaderReport.Service} as leader {FormatAge(elapsed)} after the stop, but observations had gaps, so the time of the new leader cannot be established within the declared {ObservationDeadlineSeconds} s window.",
                references);
            return;
        }

        ResolveLeadership(EtcdVerdict.Passed,
            $"Both remaining voting members reported {leaderReport.Service} as leader {FormatAge(elapsed)} after the stop, within the declared {ObservationDeadlineSeconds} s window. Polling bounds when the change was observed; it does not reveal every vote or the exact election time.",
            references);
    }

    private void ResolveLeadershipDeadline(DateTimeOffset at, EtcdNode[]? nodes)
    {
        var prefix = FreshNodes(at) is null && _lastObservedAt is { } lastAt
            ? $"Last observation was at {FormatAt(lastAt)} (stale at the deadline). "
            : "";
        var observationRef = LogRemainingObservation("leadership deadline", nodes, prefix);
        var references = new List<int>();
        references.AddRange(StopRefs());
        references.AddRange(_leadershipGapRefs);
        if (observationRef is { } obs) references.Add(obs);
        if (_leadershipGapSeen)
        {
            ResolveLeadership(EtcdVerdict.Inconclusive,
                $"The declared {ObservationDeadlineSeconds} s window ended with observation gaps, so no new leader can be established.",
                references);
        }
        else
        {
            ResolveLeadership(EtcdVerdict.Failed,
                $"No single new leader was reported by both remaining voting members within {ObservationDeadlineSeconds} s of the stop under continuous observation.",
                references);
        }

        if (_clientVerdict == EtcdVerdict.NotStarted)
        {
            ResolveClient(EtcdVerdict.Inconclusive,
                "No new leader was reported within the declared window, so post-failover client operations were not tested.",
                StopRefs().Concat(references.Where(id => !StopRefs().Contains(id))));
        }
    }

    private int? LogRemainingObservation(string label, EtcdNode[]? nodes, string prefix)
    {
        if (nodes is null) return null;
        var remaining = MemberNames.Where(service => !string.Equals(service, _stoppedService, StringComparison.Ordinal));
        var text = string.Join("; ", remaining.Select(service =>
        {
            var node = nodes.FirstOrDefault(item => string.Equals(item.Service, service, StringComparison.Ordinal));
            if (node is null) return $"{service} not observed";
            return node.Error is not null
                ? $"{service} did not report ({Clean(node.Error)}), container {node.Container}"
                : $"{service} leader {node.LeaderId ?? "unknown"}, member {node.MemberId ?? "unknown"}, revision {node.Revision?.ToString() ?? "unknown"}, container {node.Container}";
        }));
        return Log("observation", $"{prefix}At the {label}, observations showed: {text}.");
    }

    private void NoteLeadershipGap(string reason, DateTimeOffset at)
    {
        if (!_stopCompleted || _newLeaderObserved || _leadershipVerdict != EtcdVerdict.Pending) return;
        _leadershipGapSeen = true;
        if (_leadershipGapOpen) return;
        _leadershipGapOpen = true;
        var id = Log("gap", $"Observation gap while waiting for a new leader: {reason}");
        _leadershipGapRefs.Add(id);
    }

    private void NoteRejoinGap(string reason, DateTimeOffset at)
    {
        if (!_restartCompleted || _rejoinVerdict != EtcdVerdict.Pending) return;
        _rejoinGapSeen = true;
        if (_rejoinGapOpen) return;
        _rejoinGapOpen = true;
        var id = Log("gap", $"Observation gap while waiting for the restarted member: {reason}");
        _rejoinGapRefs.Add(id);
    }

    // Client operations after failover ------------------------------------

    public bool CanVerifyFailover =>
        _deployCompleted && _stopCompleted && _newLeaderObserved && _baselineVerdict == EtcdVerdict.Passed &&
        !_clientAttempted && _clientVerdict == EtcdVerdict.NotStarted;

    public bool SecondValueDiffers(string value) =>
        !string.IsNullOrWhiteSpace(value) && !string.Equals(value, _baselineValue, StringComparison.Ordinal);

    public int BeginClientVerification(string value)
    {
        _clientAttempted = true;
        _secondValue = value;
        _clientVerdict = EtcdVerdict.Pending;
        _clientReason = "Waiting for the post-failover read and write requests to complete.";
        _originalRead = null;
        _secondWrite = null;
        _secondRead = null;
        _clientAttemptRefs.Clear();
        var id = Log("action",
            $"Post-failover verification requested after {_newLeaderService ?? "the new leader"} was reported: read the original key, then write \"{value}\" and read it back through the surviving members.");
        _clientAttemptRefs.Add(id);
        return id;
    }

    public bool CompleteOriginalRead(EtcdValue value)
    {
        var at = _clock();
        LastReadObserved(value, at);
        _originalRead = value;
        var id = Log("result", $"After failover, reading the original key returned \"{value.Value}\" at revision {value.Revision}.");
        _clientAttemptRefs.Add(id);
        if (!string.Equals(value.Value, _baselineValue, StringComparison.Ordinal))
        {
            ResolveClient(EtcdVerdict.Failed,
                $"Reading the original key returned \"{value.Value}\" instead of the baseline value \"{_baselineValue}\".",
                ClientRefs());
            return false;
        }

        return true;
    }

    public bool CompleteSecondWrite(EtcdValue verifiedReadback)
    {
        var at = _clock();
        LastWriteObserved(verifiedReadback, at);
        _secondWrite = verifiedReadback;
        var id = Log("result",
            $"After failover, writing second value \"{_secondValue}\" returned verified value \"{verifiedReadback.Value}\" at revision {verifiedReadback.Revision}.");
        _clientAttemptRefs.Add(id);
        if (!string.Equals(verifiedReadback.Value, _secondValue, StringComparison.Ordinal))
        {
            ResolveClient(EtcdVerdict.Failed,
                $"The write readback returned \"{verifiedReadback.Value}\" instead of the second value \"{_secondValue}\".",
                ClientRefs());
            return false;
        }

        return true;
    }

    public void CompleteSecondRead(EtcdValue value)
    {
        var at = _clock();
        LastReadObserved(value, at);
        _secondRead = value;
        var id = Log("result", $"After failover, reading the second value returned \"{value.Value}\" at revision {value.Revision}.");
        _clientAttemptRefs.Add(id);
        if (!string.Equals(value.Value, _secondValue, StringComparison.Ordinal))
        {
            ResolveClient(EtcdVerdict.Failed,
                $"Reading the second value returned \"{value.Value}\" instead of \"{_secondValue}\".",
                ClientRefs());
            return;
        }

        var references = new List<int>();
        references.AddRange(_baselineRefs);
        references.AddRange(StopRefs());
        if (_newLeaderObservationRef is { } leader) references.Add(leader);
        references.AddRange(_clientAttemptRefs);
        ResolveClient(EtcdVerdict.Passed,
            $"After the leader change, the original key still read \"{_baselineValue}\" (revision {_originalRead?.Revision}); writing and reading \"{_secondValue}\" returned it at revision {value.Revision}.",
            references);
    }

    public void FailClient(string operation, string message, bool cancelled)
    {
        var text = Clean(message);
        var id = Log("failure", cancelled
            ? $"{operation} cancelled or timed out: {text}"
            : $"{operation} failed: {text}");
        _clientAttemptRefs.Add(id);
        ResolveClient(
            cancelled ? EtcdVerdict.Inconclusive : EtcdVerdict.Failed,
            cancelled
                ? $"{operation} was cancelled or timed out, so the post-failover client verification is inconclusive."
                : $"{operation} failed: {text}",
            ClientRefs());
    }

    private IEnumerable<int> ClientRefs() => _baselineRefs.Concat(StopRefs()).Concat(
        _newLeaderObservationRef is { } leader ? [leader] : Array.Empty<int>()).Concat(_clientAttemptRefs);

    private void ResolveClient(EtcdVerdict verdict, string reason, IEnumerable<int> references)
    {
        _clientVerdict = verdict;
        _clientReason = reason;
        _clientRefs.Clear();
        _clientRefs.AddRange(references.Distinct());
        Log("check", $"Client operations: {VerdictLabel(verdict)}. {reason}");
    }

    // Free read and write requests ---------------------------------------

    public int BeginFreeWrite(string value)
    {
        _lastRequestFailure = null;
        return Log("action", $"Write requested for key {Key}: value \"{value}\".");
    }

    public void CompleteFreeWrite(int requestRef, EtcdValue value)
    {
        LastWriteObserved(value, _clock());
        Log("result", $"Write returned verified value \"{value.Value}\" at revision {value.Revision} (request #{requestRef}).");
    }

    public void FailFreeWrite(int requestRef, string message, bool cancelled)
    {
        var text = Clean(message);
        _lastRequestFailure = text;
        Log("failure", cancelled
            ? $"Write request #{requestRef} cancelled or timed out: {text}"
            : $"Write request #{requestRef} failed: {text}");
    }

    public int BeginFreeRead()
    {
        _lastRequestFailure = null;
        return Log("action", $"Read requested for key {Key}.");
    }

    public void CompleteFreeRead(int requestRef, EtcdValue value)
    {
        LastReadObserved(value, _clock());
        Log("result", $"Read returned \"{value.Value}\" at revision {value.Revision} (request #{requestRef}).");
    }

    public void FailFreeRead(int requestRef, string message, bool cancelled)
    {
        var text = Clean(message);
        _lastRequestFailure = text;
        Log("failure", cancelled
            ? $"Read request #{requestRef} cancelled or timed out: {text}"
            : $"Read request #{requestRef} failed: {text}");
    }

    private void LastWriteObserved(EtcdValue value, DateTimeOffset at)
    {
        _lastWrite = value;
        _lastWriteAt = at;
        _lastRequestFailure = null;
        if (value.Revision > _highestRevision) _highestRevision = value.Revision;
    }

    private void LastReadObserved(EtcdValue value, DateTimeOffset at)
    {
        _lastRead = value;
        _lastReadAt = at;
        _lastRequestFailure = null;
        if (value.Revision > _highestRevision) _highestRevision = value.Revision;
    }

    // Restart and rejoin --------------------------------------------------

    public bool CanRestart =>
        _deployCompleted && _stopCompleted && !_restartAttempted &&
        _clientVerdict is EtcdVerdict.Passed or EtcdVerdict.Failed or EtcdVerdict.Inconclusive;

    public int BeginRestart()
    {
        _restartAttempted = true;
        _restartFailed = false;
        _catchUpTargetRevision = _highestRevision > 0 ? _highestRevision : null;
        var id = Log("action",
            $"Restart requested for stopped member {_stoppedService}. Catch-up target: revision {_catchUpTargetRevision?.ToString() ?? "unknown"} (highest revision observed in this run before the restart).");
        _restartRequestRef = id;
        return id;
    }

    public void CompleteRestart(DateTimeOffset at)
    {
        _restartCompleted = true;
        _restartCompletedAt = at;
        var id = Log("result",
            $"Docker reported the restart completed for {_stoppedService}. Waiting up to {ObservationDeadlineSeconds} s for the original member ID {_stoppedMemberId} at revision at least {_catchUpTargetRevision?.ToString() ?? "unknown"}.");
        _restartOutcomeRef = id;
        _rejoinVerdict = EtcdVerdict.Pending;
        _rejoinReason = $"Waiting for restarted {_stoppedService} to report its original member ID and a revision at least {_catchUpTargetRevision?.ToString() ?? "unknown"}.";
        _rejoinRefs.Clear();
        _rejoinRefs.AddRange(StopRefs());
        _rejoinRefs.AddRange(RestartRefs());
        _rejoinGapSeen = false;
        _rejoinGapOpen = false;
        _lastRejoinRevision = null;
        _lastRejoinMemberId = null;
    }

    public void FailRestart(string message, bool cancelled)
    {
        _restartFailed = true;
        var text = Clean(message);
        var id = Log("failure", cancelled
            ? $"Restart request cancelled or timed out: {text}"
            : $"Restart request failed: {text}");
        ResolveRejoin(
            EtcdVerdict.Inconclusive,
            cancelled
                ? "The restart request was cancelled or timed out, so rejoin and catch-up were not verified."
                : $"The restart request failed, so rejoin and catch-up were not verified: {text}",
            StopRefs().Concat(RestartRefs()).Append(id));
    }

    private void EvaluateRejoinObservation(EtcdNode[] nodes, DateTimeOffset at)
    {
        var node = nodes.FirstOrDefault(item => string.Equals(item.Service, _stoppedService, StringComparison.Ordinal));
        if (node is null)
        {
            _lastRejoinRevision = null;
            _lastRejoinMemberId = null;
            return;
        }

        if (node.Error is not null)
        {
            // A restarting member can miss status calls briefly. That is waiting, not an
            // observation gap; keep the last valid report for the deadline explanation.
            return;
        }

        if (node.MemberId is null || node.ClusterId is null || node.Revision is null)
        {
            NoteRejoinGap("the restarted member report omitted its member ID, cluster ID or revision", at);
            return;
        }

        _rejoinGapOpen = false;
        _lastRejoinMemberId = node.MemberId;
        _lastRejoinRevision = node.Revision;
        if (!string.Equals(node.MemberId, _stoppedMemberId, StringComparison.Ordinal))
        {
            var observationRef = Log("observation",
                $"Restarted {_stoppedService} reports member ID {node.MemberId} (revision {node.Revision?.ToString() ?? "unknown"}, container {node.Container}), not the original member ID {_stoppedMemberId}.");
            ResolveRejoin(EtcdVerdict.Failed,
                $"The restarted member reported member ID {node.MemberId} instead of its original member ID {_stoppedMemberId}.",
                RejoinRefs(observationRef));
            return;
        }

        if (_clusterId is null || !string.Equals(node.ClusterId, _clusterId, StringComparison.Ordinal))
        {
            var observationRef = Log("observation",
                $"Restarted {_stoppedService} reports cluster ID {node.ClusterId}, not the original cluster ID {_clusterId}.");
            ResolveRejoin(EtcdVerdict.Failed,
                $"The restarted member reported cluster ID {node.ClusterId} instead of {_clusterId}.",
                RejoinRefs(observationRef));
            return;
        }

        if (node.Revision is not { } revision || _catchUpTargetRevision is not { } target || revision < target) return;

        var refId = Log("observation",
            $"Restarted {_stoppedService} reports the original member ID {node.MemberId} at revision {revision}, at least the catch-up target {target} (container {node.Container}, voting {node.Voting?.ToString() ?? "unknown"}).");
        var references = new List<int>();
        references.AddRange(StopRefs());
        references.AddRange(RestartRefs());
        references.AddRange(_rejoinGapRefs);
        references.Add(refId);
        if (_rejoinGapSeen)
        {
            ResolveRejoin(EtcdVerdict.Inconclusive,
                $"Restarted {_stoppedService} reported the original member ID and revision {revision} (at least {target}), but observations had gaps, so catch-up within the declared {ObservationDeadlineSeconds} s window cannot be established.",
                references);
            return;
        }

        ResolveRejoin(EtcdVerdict.Passed,
            $"Restarted {_stoppedService} reported the original member ID {node.MemberId} and revision {revision}, at least the catch-up target {target}, within the declared {ObservationDeadlineSeconds} s window.",
            references);
    }

    private void ResolveRejoinDeadline(DateTimeOffset at, EtcdNode[]? nodes)
    {
        int? observationRef = null;
        if (nodes is not null)
        {
            var node = nodes.FirstOrDefault(item => string.Equals(item.Service, _stoppedService, StringComparison.Ordinal));
            var text = node is null
                ? "the member was not observed"
                : node.Error is not null
                    ? $"it did not report ({Clean(node.Error)}), container {node.Container}"
                    : $"member ID {node.MemberId ?? "unknown"}, revision {node.Revision?.ToString() ?? "unknown"}, container {node.Container}";
            var staleNote = FreshNodes(at) is null && _lastObservedAt is { } lastAt
                ? $" Last observation was at {FormatAt(lastAt)} (stale at the deadline)."
                : "";
            observationRef = Log("observation", $"At the rejoin deadline, restarted {_stoppedService} showed: {text}.{staleNote}");
        }

        var references = new List<int>();
        references.AddRange(StopRefs());
        references.AddRange(RestartRefs());
        references.AddRange(_rejoinGapRefs);
        if (observationRef is { } obs) references.Add(obs);
        if (_rejoinGapSeen)
        {
            ResolveRejoin(EtcdVerdict.Inconclusive,
                $"The declared {ObservationDeadlineSeconds} s rejoin window ended with observation gaps, so catch-up cannot be established.",
                references);
            return;
        }

        var detail = _lastRejoinMemberId is not null && string.Equals(_lastRejoinMemberId, _stoppedMemberId, StringComparison.Ordinal)
            ? $"Restarted {_stoppedService} reported its original member ID but revision {_lastRejoinRevision?.ToString() ?? "unknown"}, below the catch-up target {_catchUpTargetRevision?.ToString() ?? "unknown"}, after {ObservationDeadlineSeconds} s under continuous observation."
            : $"Restarted {_stoppedService} did not report its original member ID at revision {_catchUpTargetRevision?.ToString() ?? "unknown"} within {ObservationDeadlineSeconds} s under continuous observation.";
        ResolveRejoin(EtcdVerdict.Failed, detail, references);
    }

    private IEnumerable<int> RejoinRefs(params int[] extra) => StopRefs().Concat(RestartRefs()).Concat(extra);

    private void ResolveRejoin(EtcdVerdict verdict, string reason, IEnumerable<int> references)
    {
        _rejoinVerdict = verdict;
        _rejoinReason = reason;
        _rejoinRefs.Clear();
        _rejoinRefs.AddRange(references.Distinct());
        Log("check", $"Rejoin and catch-up: {VerdictLabel(verdict)}. {reason}");
    }

    public void MarkRunEnded(string reason)
    {
        var note = Clean(reason);
        var endRef = Log("run", $"Run ended: {note}");
        EndCheckIfUnfinished("Leadership change", ref _leadershipVerdict, ref _leadershipReason, _leadershipRefs, endRef, note);
        EndCheckIfUnfinished("Client operations", ref _clientVerdict, ref _clientReason, _clientRefs, endRef, note);
        EndCheckIfUnfinished("Rejoin and catch-up", ref _rejoinVerdict, ref _rejoinReason, _rejoinRefs, endRef, note);
        _observationFailed = true;
        _observationError = "Observation stopped: " + note;
    }

    private void EndCheckIfUnfinished(
        string name,
        ref EtcdVerdict verdict,
        ref string reason,
        List<int> references,
        int endRef,
        string note)
    {
        if (verdict is not (EtcdVerdict.Pending or EtcdVerdict.NotStarted)) return;
        verdict = EtcdVerdict.Inconclusive;
        reason = $"Run ended before this check was established: {note}";
        if (!references.Contains(endRef)) references.Add(endRef);
        Log("check", $"{name}: Inconclusive. {reason}");
    }

    private void ResolveLeadership(EtcdVerdict verdict, string reason, IEnumerable<int> references)
    {
        _leadershipVerdict = verdict;
        _leadershipReason = reason;
        _leadershipRefs.Clear();
        _leadershipRefs.AddRange(references.Distinct());
        Log("check", $"Leadership change: {VerdictLabel(verdict)}. {reason}");
    }
}
