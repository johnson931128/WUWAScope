using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using WUWAScope.Docker;

namespace WUWAScope.App.ViewModels;

public sealed partial class EtcdExperimentViewModel
{
    private static readonly JsonSerializerOptions EvidenceJson = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string VerdictLabel(EtcdVerdict verdict) => verdict switch
    {
        EtcdVerdict.Pending => "Waiting",
        EtcdVerdict.Passed => "Passed",
        EtcdVerdict.Failed => "Failed",
        EtcdVerdict.Inconclusive => "Inconclusive",
        _ => "Not started"
    };

    public static LiveTone ToneFor(EtcdVerdict verdict) => verdict switch
    {
        EtcdVerdict.Passed => LiveTone.Active,
        EtcdVerdict.Failed => LiveTone.Failure,
        EtcdVerdict.Pending or EtcdVerdict.Inconclusive => LiveTone.Warning,
        _ => LiveTone.Neutral
    };

    public string EvidenceLocation =>
        _folder is null ? "" : Path.Combine(_folder, RunId + ".json");

    public string EvidenceDescription
    {
        get
        {
            if (_folder is null) return "Evidence saving is disabled.";
            var location = EvidenceLocation;
            if (_evidenceError is not null) return $"Evidence could not be saved to {location}: {_evidenceError}";
            return _evidencePath is null
                ? $"Evidence is written to {location} when an action starts or you choose Save evidence."
                : $"Evidence saved locally to {_evidencePath}";
        }
    }

    public string DescribeEvidence() => string.Join(Environment.NewLine,
        _events.Select(entry => $"#{entry.Id}   {entry.At.UtcDateTime:HH:mm:ss.fff}   {entry.Text}"));

    public void SaveEvidence()
    {
        _evidenceStarted = true;
        Persist();
    }

    public void Persist()
    {
        if (_folder is null || !_evidenceStarted) return;
        try
        {
            Directory.CreateDirectory(_folder);
            var path = EvidenceLocation;
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(BuildDocument(), EvidenceJson));
            File.Move(temporary, path, true);
            _evidencePath = path;
            _evidenceError = null;
        }
        catch (Exception ex)
        {
            _evidenceError = Clean(ex.Message);
        }
    }

    private EtcdEvidenceDocument BuildDocument() => new()
    {
        RunId = RunId,
        Key = Key,
        Services = MemberNames.ToArray(),
        StartedAt = StartedAt,
        SavedAt = _clock(),
        BaselineValue = _baselineValue,
        BaselineRevision = _baselineRevision,
        SecondValue = _secondValue,
        CatchUpTargetRevision = _catchUpTargetRevision,
        LastObservation = _lastNodes,
        LastObservedAt = _lastObservedAt,
        Events = _events.ToList(),
        Checks = Checks.ToList()
    };

    public void BeginCleanup()
    {
        _evidenceStarted = true;
        MarkRunEnded("Cleanup requested for this run.");
        Log("action", $"Cleanup requested for run {RunId}.");
    }

    public void CompleteCleanup()
    {
        Log("result", "Cleanup completed. This run's Docker resources were removed. Saved evidence is kept.");
    }

    public void FailCleanup(string message, bool cancelled)
    {
        var text = Clean(message);
        Log("failure", cancelled
            ? "Cleanup cancelled or timed out. Some resources may remain; refresh and inspect interrupted runs in Docker Lab."
            : $"Cleanup failed: {text} Some resources may remain; retry cleanup or inspect interrupted runs in Docker Lab.");
    }

    public void RecordLeave()
    {
        if (_evidenceStarted)
        {
            MarkRunEnded("Window closed without completed cleanup. Resources may remain and can be inspected in Docker Lab interrupted runs. Saved evidence is kept.");
        }
    }

    public void RecordWindowClosed()
    {
        if (_evidenceStarted) Log("run", "Window closed. Saved evidence is kept.");
    }

    // Member display -----------------------------------------------------

    public IReadOnlyList<EtcdMemberView> BuildMembers(DateTimeOffset now)
    {
        var hasObservation = _lastNodes is not null && _lastObservedAt is not null;
        var age = hasObservation ? now - _lastObservedAt!.Value : TimeSpan.Zero;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        var stale = hasObservation && (_observationFailed || age > ObserveStaleAfter);
        var list = new List<EtcdMemberView>(MemberNames.Length);
        foreach (var service in MemberNames)
        {
            var node = _lastNodes?.FirstOrDefault(item => string.Equals(item.Service, service, StringComparison.Ordinal));
            list.Add(BuildMember(service, node, hasObservation, stale, age));
        }

        return list;
    }

    private EtcdMemberView BuildMember(string service, EtcdNode? node, bool hasObservation, bool stale, TimeSpan age)
    {
        if (!hasObservation)
        {
            var detail = _observationFailed && _observationError is not null
                ? $"Unknown · observation failed: {_observationError}"
                : "Unknown · no etcd observation yet.";
            return new EtcdMemberView(service, "unknown", LiveTone.Warning, "unknown", "unknown", LiveTone.Warning,
                "unknown", "unknown", "unknown", "unknown", "unknown",
                "Not observed yet", LiveTone.Neutral,
                detail, _observationFailed && _observationError is not null ? _observationError : "", false);
        }

        if (stale)
        {
            var detail = node is null
                ? $"Stale · last etcd observation {FormatAge(age)} ago ({FormatAt(_lastObservedAt!.Value)}) did not include {service}."
                : node.Error is not null
                    ? $"Stale · last etcd observation {FormatAge(age)} ago ({FormatAt(_lastObservedAt!.Value)}) had no report from {service} ({Clean(node.Error)}); container state was {FormatContainer(node.Container)}."
                    : $"Stale · last etcd observation {FormatAge(age)} ago ({FormatAt(_lastObservedAt!.Value)}) showed {DescribeNode(node)}.";
            if (_observationFailed && _observationError is not null)
            {
                detail += $" Latest observation problem: {_observationError}.";
            }

            return new EtcdMemberView(service, "stale", LiveTone.Warning, FormatContainer(node?.Container), "stale", LiveTone.Warning,
                "stale", "stale", "stale", "stale", "stale",
                $"Stale · last {FormatAge(age)} ago", LiveTone.Warning,
                detail, node?.Error ?? _observationError ?? "", false);
        }

        var observed = $"Observed {FormatAge(age)} ago";
        var container = FormatContainer(node?.Container);
        if (node is null)
        {
            return new EtcdMemberView(service, "unknown", LiveTone.Warning, container, "unknown", LiveTone.Warning,
                "unknown", "unknown", "unknown", "unknown", "unknown",
                observed, LiveTone.Neutral,
                $"Fresh observation ({FormatAt(_lastObservedAt!.Value)}) did not include {service}.", "No observation returned for this member.", false);
        }

        if (node.Error is not null)
        {
            return new EtcdMemberView(service, "unknown", LiveTone.Warning, container, "no report", LiveTone.Warning,
                "unknown", "unknown", "unknown", "unknown", "unknown",
                observed, LiveTone.Neutral,
                $"Fresh observation ({FormatAt(_lastObservedAt!.Value)}) · {service} did not answer: {Clean(node.Error)}.",
                node.Error, false);
        }

        var isLeader = node.MemberId is not null && node.LeaderId is not null &&
                       string.Equals(node.MemberId, node.LeaderId, StringComparison.Ordinal);
        var voting = node.Voting switch
        {
            true => "Yes (voter)",
            false => "No (learner)",
            _ => "unknown"
        };
        return new EtcdMemberView(
            service,
            isLeader ? "Leader" : "Follower",
            isLeader ? LiveTone.Active : LiveTone.Neutral,
            container,
            "reported",
            LiveTone.Neutral,
            node.ClusterId ?? "unknown",
            node.MemberId ?? "unknown",
            node.LeaderId ?? "no leader reported",
            node.Revision?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
            voting,
            observed,
            LiveTone.Neutral,
            $"Fresh · etcd status and member list through the client port · {FormatAge(age)} ago ({FormatAt(_lastObservedAt!.Value)}).",
            "",
            isLeader);
    }

    public string DescribeObservation(DateTimeOffset now)
    {
        if (_lastNodes is null || _lastObservedAt is null)
        {
            return _observationFailed && _observationError is not null
                ? $"Unknown · the etcd observation failed: {_observationError}. No member report is available yet."
                : "No etcd observation yet. Select a member to inspect its reported state.";
        }

        var age = now - _lastObservedAt.Value;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        if (_observationFailed)
        {
            return $"Stale · last successful observation {FormatAge(age)} ago at {FormatAt(_lastObservedAt.Value)}. Latest observation problem: {_observationError ?? "unknown error"}.";
        }

        if (age > ObserveStaleAfter)
        {
            return $"Stale · last observation {FormatAge(age)} ago at {FormatAt(_lastObservedAt.Value)}. No newer observation has arrived.";
        }

        var failedMembers = _lastNodes.Where(node => node.Error is not null).Select(node => node.Service).ToArray();
        var extra = failedMembers.Length == 0
            ? ""
            : $" No report from {string.Join(", ", failedMembers)}.";
        return $"Fresh · observed {FormatAge(age)} ago at {FormatAt(_lastObservedAt.Value)} · source: each member's etcd status and member list through its client port.{extra}";
    }

    private static string FormatContainer(string? container) =>
        string.IsNullOrWhiteSpace(container) ? "unknown" : container.Trim().ToLowerInvariant();

    private static string DescribeNode(EtcdNode? node)
    {
        if (node is null) return "no record";
        if (node.Error is not null)
        {
            return $"{node.Service} did not report ({Clean(node.Error)}); container state {FormatContainer(node.Container)}";
        }

        return $"{node.Service} member {node.MemberId ?? "unknown"}, leader {node.LeaderId ?? "unknown"}, revision {node.Revision?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, container state {FormatContainer(node.Container)}";
    }

    private static string FormatAge(TimeSpan age) =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.0} s", Math.Max(0, age.TotalSeconds));

    private static string FormatAt(DateTimeOffset at) =>
        at.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " UTC";

    // Checks and guided steps --------------------------------------------

    public IReadOnlyList<EtcdCheckView> BuildChecks() => Checks.Select(check => new EtcdCheckView(
        check.Name,
        VerdictLabel(check.Verdict),
        ToneFor(check.Verdict),
        string.IsNullOrWhiteSpace(check.Reason) ? "No evidence yet." : check.Reason,
        check.References.Count == 0
            ? "No references yet"
            : "Refs: " + string.Join(", ", check.References.Select(id => $"#{id}")))).ToArray();

    public IReadOnlyList<EtcdStepView> BuildSteps(DateTimeOffset now, bool busy)
    {
        var steps = new List<EtcdStepView>(7);

        // 1. Deploy
        var deployEnabled = !_deployCompleted && !_deployInProgress && !busy;
        var deployStatus = "Not started";
        var deployTone = LiveTone.Neutral;
        var deployDetail = "Deploy three voting members; no Docker command is sent until you choose Deploy locally.";
        if (_deployInProgress)
        {
            deployStatus = "In progress";
            deployTone = LiveTone.Warning;
            deployDetail = "Deploying three etcd members on this computer. Progress appears above.";
        }
        else if (_deployError is not null)
        {
            deployStatus = "Failed";
            deployTone = LiveTone.Failure;
            deployDetail = _deployError;
        }
        else if (_deployCompleted && _clusterBaselineRef is null)
        {
            deployStatus = "Deployed · waiting for cluster report";
            deployTone = LiveTone.Warning;
            deployDetail = "Deployment completed. Waiting for three distinct voting members to report the same cluster ID and leader.";
        }
        else if (_deployCompleted)
        {
            deployStatus = "Passed";
            deployTone = LiveTone.Active;
            deployDetail = $"Cluster {_clusterId}; leader {_clusterLeaderService ?? "unknown"}. Three voting members reported the same cluster ID (evidence #{_clusterBaselineRef}).";
        }

        steps.Add(new EtcdStepView(1, "Deploy", "Deploy three voting members and wait for one cluster ID, three member IDs and a leader. Leader selection stays with etcd.",
            EtcdStepAction.Deploy, "Deploy locally", deployEnabled, deployStatus, deployTone, deployDetail));

        // 2. Baseline
        var baselineEnabled = CanStartBaseline && _baselineVerdict != EtcdVerdict.Pending && !busy;
        var baselineStatus = VerdictLabel(_baselineVerdict);
        var baselineTone = ToneFor(_baselineVerdict);
        var baselineDetail = _baselineVerdict switch
        {
            EtcdVerdict.NotStarted => _deployCompleted
                ? "Writes the run key, then reads it back and records the returned value and revision."
                : "Deploy the three members first.",
            EtcdVerdict.Pending => "Waiting for the write and read to complete.",
            _ => _baselineReason
        };
        steps.Add(new EtcdStepView(2, "Write & read baseline", "Write the run key and read it back. Record the value and revision as the baseline.",
            EtcdStepAction.Baseline, "Write & read baseline", baselineEnabled, baselineStatus, baselineTone, baselineDetail));

        // 3. Stop selected current leader
        var target = GetStopTarget(now);
        var stopEnabled = target is not null && !busy;
        string stopStatus;
        var stopTone = LiveTone.Neutral;
        string stopDetail;
        if (_stopCompleted)
        {
            stopStatus = "Stopped " + _stoppedService;
            stopTone = LiveTone.Active;
            stopDetail = $"Docker stopped the container for {_stoppedService}. Step 4 waits up to {ObservationDeadlineSeconds} s for a new leader. Stopping a container does not remove the member.";
        }
        else if (_stopFailed)
        {
            stopStatus = _stopTargetChanged ? "Inconclusive · target changed" : _stopWasCancelled ? "Inconclusive · cancelled" : "Failed";
            stopTone = _stopTargetChanged || _stopWasCancelled ? LiveTone.Warning : LiveTone.Failure;
            stopDetail = _stopFailureReason;
        }
        else if (StopInProgress)
        {
            stopStatus = "In progress";
            stopTone = LiveTone.Warning;
            stopDetail = $"Stopping {_stoppedService} after the adapter rechecks the leader report.";
        }
        else if (!_deployCompleted)
        {
            stopStatus = "Not started";
            stopDetail = "Deploy the three members first.";
        }
        else if (_baselineVerdict != EtcdVerdict.Passed)
        {
            stopStatus = "Not started";
            stopDetail = "Complete the baseline first.";
        }
        else if (!TryUnanimousLeader(now, out _, out var leaderService, out _))
        {
            stopStatus = "Waiting for leader report";
            stopTone = LiveTone.Warning;
            stopDetail = "Waiting for fresh observations where all three voting members report the same leader.";
        }
        else if (!string.Equals(SelectedService, leaderService, StringComparison.Ordinal))
        {
            stopStatus = "Select the reported leader";
            stopTone = LiveTone.Warning;
            stopDetail = $"Select {leaderService} in the member cards; all three members currently report it as leader.";
        }
        else
        {
            stopStatus = "Ready";
            stopDetail = $"Ready to stop {target!.Service}. The adapter rechecks all three reports before stopping the container.";
        }

        steps.Add(new EtcdStepView(3, "Stop selected current leader", "Select the member that all three members report as leader. The adapter rechecks that it is still the unanimous leader before stopping its container.",
            EtcdStepAction.StopLeader, "Stop selected leader", stopEnabled, stopStatus, stopTone, stopDetail));

        // 4. Observe new leader
        var leaderStatus = VerdictLabel(_leadershipVerdict);
        var leaderTone = ToneFor(_leadershipVerdict);
        var leaderDetail = _leadershipVerdict == EtcdVerdict.NotStarted
            ? $"Waits up to {ObservationDeadlineSeconds} s after the stop for both remaining voting members to report the same new leader."
            : _leadershipReason;
        if (_leadershipVerdict == EtcdVerdict.Pending)
        {
            leaderStatus = $"Waiting · up to {ObservationDeadlineSeconds} s";
        }

        steps.Add(new EtcdStepView(4, $"Observe new leader within {ObservationDeadlineSeconds} s", $"The two remaining voting members must report the same new leader within the declared {ObservationDeadlineSeconds} s window. Polling bounds when the change is seen; it does not reveal every vote or the exact election time.",
            EtcdStepAction.None, "", false, leaderStatus, leaderTone, leaderDetail));

        // 5. Verify original read and second write/read
        var verifyEnabled = CanVerifyFailover && !busy;
        var clientStatus = VerdictLabel(_clientVerdict);
        var clientTone = ToneFor(_clientVerdict);
        var clientDetail = _clientVerdict switch
        {
            EtcdVerdict.NotStarted when _newLeaderObserved =>
                $"Enter a value different from the baseline in Value, then verify: read the original key, write and read the second value. Baseline \"{_baselineValue}\".",
            EtcdVerdict.NotStarted => "Available after a new leader is reported within the window.",
            EtcdVerdict.Pending => "Waiting for the read and write requests to complete.",
            _ => _clientReason
        };
        steps.Add(new EtcdStepView(5, "Verify original read + write/read second value", "Read the original key, then write and read a different value through the surviving members. Failed requests are recorded.",
            EtcdStepAction.VerifyFailover, "Verify after failover", verifyEnabled, clientStatus, clientTone, clientDetail));

        // 6. Restart stopped member
        var restartEnabled = CanRestart && !busy;
        string restartStatus;
        var restartTone = LiveTone.Neutral;
        string restartDetail;
        if (_restartCompleted)
        {
            restartStatus = _rejoinVerdict == EtcdVerdict.Pending ? "Restarted · waiting for catch-up" : "Restarted " + _stoppedService;
            restartTone = _rejoinVerdict == EtcdVerdict.Pending ? LiveTone.Warning : LiveTone.Active;
            restartDetail = _rejoinVerdict == EtcdVerdict.Pending
                ? $"Docker restarted the container for {_stoppedService}. Step 7 waits up to {ObservationDeadlineSeconds} s for its original member ID and catch-up revision."
                : $"Docker restarted the container for {_stoppedService}. See Rejoin and catch-up for the result.";
        }
        else if (_restartFailed)
        {
            restartStatus = "Inconclusive";
            restartTone = LiveTone.Warning;
            restartDetail = _rejoinReason;
        }
        else if (_restartAttempted)
        {
            restartStatus = "In progress";
            restartTone = LiveTone.Warning;
            restartDetail = $"Starting the container for {_stoppedService}.";
        }
        else if (!_stopCompleted)
        {
            restartStatus = "Not started";
            restartDetail = "Stop the leader first.";
        }
        else if (_clientVerdict is EtcdVerdict.NotStarted or EtcdVerdict.Pending)
        {
            restartStatus = "Not started";
            restartDetail = "Complete the post-failover client verification first.";
        }
        else
        {
            restartStatus = "Ready";
            restartDetail = $"Ready to restart {_stoppedService}. Its member ID and revision catch-up are checked after Docker starts it.";
        }

        steps.Add(new EtcdStepView(6, "Restart selected stopped member", "Restart the member you stopped. Its data stays with the container, so its member ID should stay the same.",
            EtcdStepAction.Restart, "Restart stopped member", restartEnabled, restartStatus, restartTone, restartDetail));

        // 7. Verify same ID and catch-up via revision
        var rejoinStatus = VerdictLabel(_rejoinVerdict);
        var rejoinTone = ToneFor(_rejoinVerdict);
        var rejoinDetail = _rejoinVerdict == EtcdVerdict.NotStarted
            ? $"Waits up to {ObservationDeadlineSeconds} s after the restart for the original member ID and a revision at least {_catchUpTargetRevision?.ToString(CultureInfo.InvariantCulture) ?? "the pre-restart revision"}."
            : _rejoinReason;
        if (_rejoinVerdict == EtcdVerdict.Pending)
        {
            rejoinStatus = $"Waiting · up to {ObservationDeadlineSeconds} s";
        }

        steps.Add(new EtcdStepView(7, "Verify same ID & catch-up via revision", "Wait for the restarted member to report its original member ID and a revision at least as high as the target revision observed before the restart.",
            EtcdStepAction.None, "", false, rejoinStatus, rejoinTone, rejoinDetail));

        return steps;
    }
}
