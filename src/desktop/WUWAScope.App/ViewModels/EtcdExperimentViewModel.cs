using WUWAScope.Docker;

namespace WUWAScope.App.ViewModels;

public enum EtcdVerdict
{
    NotStarted,
    Pending,
    Passed,
    Failed,
    Inconclusive
}

public enum EtcdStepAction
{
    None,
    Deploy,
    Baseline,
    StopLeader,
    VerifyFailover,
    Restart
}

public sealed record EtcdEvidenceEntry(int Id, DateTimeOffset At, string Kind, string Text);

public sealed record EtcdCheckResult(string Name, EtcdVerdict Verdict, string Reason, IReadOnlyList<int> References);

public sealed record EtcdCheckView(string Name, string VerdictText, LiveTone Tone, string Reason, string ReferencesText);

public sealed record EtcdMemberView(
    string Service,
    string RoleText,
    LiveTone RoleTone,
    string ContainerState,
    string StatusText,
    LiveTone StatusTone,
    string ClusterId,
    string MemberId,
    string LeaderId,
    string Revision,
    string Voting,
    string AgeText,
    LiveTone AgeTone,
    string Detail,
    string ErrorText,
    bool IsLeader);

public sealed record EtcdStepView(
    int Number,
    string Title,
    string Description,
    EtcdStepAction Action,
    string ActionText,
    bool ActionEnabled,
    string Status,
    LiveTone StatusTone,
    string Detail);

public sealed record EtcdStopTarget(string Service, string MemberId, string LeaderId, DateTimeOffset ObservedAt);

public sealed class EtcdEvidenceDocument
{
    public string Template { get; init; } = "etcd/native-v1";
    public string Image { get; init; } = EtcdExperimentViewModel.Image;
    public string RunId { get; init; } = "";
    public string Key { get; init; } = "";
    public string[] Services { get; init; } = [];
    public int ObservationDeadlineSeconds { get; init; } = EtcdExperimentViewModel.ObservationDeadlineSeconds;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? SavedAt { get; set; }
    public string? BaselineValue { get; set; }
    public long? BaselineRevision { get; set; }
    public string? SecondValue { get; set; }
    public long? CatchUpTargetRevision { get; set; }
    public EtcdNode[]? LastObservation { get; set; }
    public DateTimeOffset? LastObservedAt { get; set; }
    public List<EtcdEvidenceEntry> Events { get; init; } = [];
    public List<EtcdCheckResult> Checks { get; init; } = [];
}

/// <summary>
/// Evidence, guided steps and the three independent checks for the etcd experiment.
/// This type has no Docker dependency: the window sends results of adapter calls here.
/// </summary>
public sealed partial class EtcdExperimentViewModel
{
    public const string Image = "quay.io/coreos/etcd:v3.6.18";
    public const int ObservationDeadlineSeconds = 30;
    public static readonly TimeSpan ObservationDeadline = TimeSpan.FromSeconds(ObservationDeadlineSeconds);
    public static readonly TimeSpan ObserveStaleAfter = TimeSpan.FromSeconds(4);
    private static readonly string[] MemberNames = ["etcd-1", "etcd-2", "etcd-3"];

    private readonly string? _folder;
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<EtcdEvidenceEntry> _events = [];
    private readonly List<int> _leadershipRefs = [];
    private readonly List<int> _clientRefs = [];
    private readonly List<int> _clientAttemptRefs = [];
    private readonly List<int> _rejoinRefs = [];
    private readonly List<int> _leadershipGapRefs = [];
    private readonly List<int> _rejoinGapRefs = [];
    private int _nextId = 1;
    private bool _evidenceStarted;
    private string? _evidencePath;
    private string? _evidenceError;

    private EtcdNode[]? _lastNodes;
    private DateTimeOffset? _lastObservedAt;
    private bool _observationFailed;
    private string? _observationError;

    private bool _deployInProgress;
    private bool _deployCompleted;
    private string? _deployError;
    private int? _clusterBaselineRef;
    private string? _clusterId;
    private string? _clusterLeaderId;
    private string? _clusterLeaderService;

    private EtcdVerdict _baselineVerdict;
    private string _baselineReason = "";
    private string? _baselineAttemptValue;
    private EtcdValue? _baselineWrite;
    private EtcdValue? _baselineRead;
    private string? _baselineValue;
    private long? _baselineRevision;
    private readonly List<int> _baselineRefs = [];

    private bool _stopAttempted;
    private bool _stopCompleted;
    private bool _stopFailed;
    private string? _stoppedService;
    private string? _stoppedMemberId;
    private string? _preStopLeaderId;
    private DateTimeOffset? _stopCompletedAt;
    private int? _stopRequestRef;
    private int? _stopOutcomeRef;
    private bool _stopWasCancelled;
    private string? _stopFailure;
    private bool _stopTargetChanged;
    private string _stopFailureReason = "";

    private EtcdVerdict _leadershipVerdict;
    private string _leadershipReason = "";
    private bool _newLeaderObserved;
    private string? _newLeaderId;
    private string? _newLeaderService;
    private DateTimeOffset? _newLeaderObservedAt;
    private int? _newLeaderObservationRef;
    private bool _leadershipGapSeen;
    private bool _leadershipGapOpen;

    private bool _clientAttempted;
    private string? _secondValue;
    private EtcdVerdict _clientVerdict;
    private string _clientReason = "";
    private EtcdValue? _originalRead;
    private EtcdValue? _secondWrite;
    private EtcdValue? _secondRead;

    private bool _restartAttempted;
    private bool _restartCompleted;
    private bool _restartFailed;
    private DateTimeOffset? _restartCompletedAt;
    private int? _restartRequestRef;
    private int? _restartOutcomeRef;
    private long? _catchUpTargetRevision;
    private EtcdVerdict _rejoinVerdict;
    private string _rejoinReason = "";
    private bool _rejoinGapSeen;
    private bool _rejoinGapOpen;
    private long? _lastRejoinRevision;
    private string? _lastRejoinMemberId;

    private long _highestRevision;
    private EtcdValue? _lastWrite;
    private EtcdValue? _lastRead;
    private DateTimeOffset? _lastWriteAt;
    private DateTimeOffset? _lastReadAt;
    private string? _lastRequestFailure;

    public EtcdExperimentViewModel(
        string runId,
        string key,
        string? evidenceFolder = null,
        Func<DateTimeOffset>? clock = null)
    {
        RunId = runId;
        Key = key;
        _folder = string.IsNullOrWhiteSpace(evidenceFolder) ? null : evidenceFolder;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        StartedAt = _clock();
        Log("run", $"etcd native run created. Image {Image}; three voting members; key {Key}; declared observation deadline {ObservationDeadlineSeconds} s.");
    }

    public static string DefaultEvidenceFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WUWAScope", "etcd-evidence");

    public static IReadOnlyList<string> Services => MemberNames;

    public string RunId { get; }
    public string Key { get; }
    public DateTimeOffset StartedAt { get; }
    public string? SelectedService { get; private set; } = MemberNames[0];

    public bool IsDeployed => _deployCompleted;
    public bool DeployInProgress => _deployInProgress;
    public bool DeployCompleted => _deployCompleted;
    public string? DeployError => _deployError;
    public string? ClusterId => _clusterId;
    public string? ClusterLeaderId => _clusterLeaderId;
    public string? ClusterLeaderService => _clusterLeaderService;
    public int? ClusterBaselineRef => _clusterBaselineRef;

    public EtcdVerdict BaselineVerdict => _baselineVerdict;
    public string BaselineReason => _baselineReason;
    public string? BaselineValue => _baselineValue;
    public long? BaselineRevision => _baselineRevision;

    public bool StopAttempted => _stopAttempted;
    public bool StopInProgress => _stopAttempted && !_stopCompleted && !_stopFailed;
    public bool StopCompleted => _stopCompleted;
    public bool StopFailed => _stopFailed;
    public bool StopTargetChanged => _stopTargetChanged;
    public string? StoppedService => _stoppedService;
    public string? StoppedMemberId => _stoppedMemberId;

    public bool NewLeaderObserved => _newLeaderObserved;
    public string? NewLeaderId => _newLeaderId;
    public string? NewLeaderService => _newLeaderService;
    public DateTimeOffset? NewLeaderObservedAt => _newLeaderObservedAt;

    public bool ClientAttempted => _clientAttempted;
    public string? SecondValue => _secondValue;
    public EtcdVerdict ClientVerdict => _clientVerdict;

    public bool RestartAttempted => _restartAttempted;
    public bool RestartCompleted => _restartCompleted;
    public bool RestartFailed => _restartFailed;
    public EtcdVerdict RejoinVerdict => _rejoinVerdict;
    public long? CatchUpTargetRevision => _catchUpTargetRevision;

    public EtcdValue? LastWrite => _lastWrite;
    public EtcdValue? LastRead => _lastRead;
    public DateTimeOffset? LastWriteAt => _lastWriteAt;
    public DateTimeOffset? LastReadAt => _lastReadAt;
    public string? LastRequestFailure => _lastRequestFailure;

    public EtcdNode[]? LastNodes => _lastNodes;
    public DateTimeOffset? LastObservedAt => _lastObservedAt;

    public EtcdCheckResult LeadershipCheck =>
        new("Leadership change", _leadershipVerdict, _leadershipReason, _leadershipRefs.ToArray());
    public EtcdCheckResult ClientCheck =>
        new("Client operations", _clientVerdict, _clientReason, _clientRefs.ToArray());
    public EtcdCheckResult RejoinCheck =>
        new("Rejoin and catch-up", _rejoinVerdict, _rejoinReason, _rejoinRefs.ToArray());
    public IReadOnlyList<EtcdCheckResult> Checks => [LeadershipCheck, ClientCheck, RejoinCheck];

    public string? EvidencePath => _evidencePath;
    public string? EvidenceError => _evidenceError;

    public void Select(string? service)
    {
        if (service is not null && MemberNames.Contains(service, StringComparer.Ordinal))
        {
            SelectedService = service;
        }
    }

    public int Log(string kind, string text)
    {
        var entry = new EtcdEvidenceEntry(_nextId++, _clock(), kind, text);
        _events.Add(entry);
        Persist();
        return entry.Id;
    }

   // Deploy -------------------------------------------------------------

    public int BeginDeploy()
    {
        _evidenceStarted = true;
        _deployInProgress = true;
        _deployError = null;
        return Log("action", $"Deployment requested for {string.Join(", ", MemberNames)} using {Image}.");
    }

    public void CompleteDeploy()
    {
        _deployInProgress = false;
        _deployCompleted = true;
        _deployError = null;
        Log("result", "Deployment completed. Waiting for three voting members to report one cluster ID, three distinct member IDs and a unanimous leader.");
    }

    public void FailDeploy(string message, bool cancelled)
    {
        _deployInProgress = false;
        _deployError = Clean(message);
        Log("failure", cancelled
            ? "Deployment cancelled or timed out. Some containers may remain; clean up this run."
            : $"Deployment failed: {_deployError}");
    }

    // Baseline -----------------------------------------------------------

    public bool CanStartBaseline => _deployCompleted && !_stopAttempted && _baselineVerdict != EtcdVerdict.Passed;

    public int BeginBaseline(string value)
    {
        _baselineAttemptValue = value;
        _baselineVerdict = EtcdVerdict.Pending;
        _baselineReason = "Waiting for the baseline write and read to complete.";
        _baselineWrite = null;
        _baselineRead = null;
        _baselineRefs.Clear();
        var id = Log("action", $"Baseline requested: write value \"{value}\" to key {Key}, then read it back.");
        _baselineRefs.Add(id);
        return id;
    }

    public void CompleteBaseline(EtcdValue writeReadback, EtcdValue read)
    {
        var at = _clock();
        LastWriteObserved(writeReadback, at);
        LastReadObserved(read, at);
        var writeRef = Log("result", $"Baseline write returned verified value \"{writeReadback.Value}\" at revision {writeReadback.Revision}.");
        var readRef = Log("result", $"Baseline read returned \"{read.Value}\" at revision {read.Revision}.");
        _baselineRefs.Add(writeRef);
        _baselineRefs.Add(readRef);
        _baselineWrite = writeReadback;
        _baselineRead = read;
        if (!string.Equals(writeReadback.Value, _baselineAttemptValue, StringComparison.Ordinal))
        {
            ResolveBaseline(EtcdVerdict.Failed,
                $"The write readback returned \"{writeReadback.Value}\" instead of the written value \"{_baselineAttemptValue}\".");
            return;
        }

        if (!string.Equals(read.Value, _baselineAttemptValue, StringComparison.Ordinal))
        {
            ResolveBaseline(EtcdVerdict.Failed,
                $"The baseline read returned \"{read.Value}\" instead of the written value \"{_baselineAttemptValue}\".");
            return;
        }

        _baselineValue = _baselineAttemptValue;
        _baselineRevision = read.Revision;
        ResolveBaseline(EtcdVerdict.Passed,
            $"Wrote and read back \"{_baselineAttemptValue}\" at revision {read.Revision} for run key {Key}.");
    }

    public void FailBaseline(string message, bool cancelled)
    {
        var text = Clean(message);
        var id = Log("failure", cancelled
            ? $"Baseline request cancelled or timed out: {text}"
            : $"Baseline request failed: {text}");
        _baselineRefs.Add(id);
        ResolveBaseline(
            cancelled ? EtcdVerdict.Inconclusive : EtcdVerdict.Failed,
            cancelled
                ? "The baseline write or read was cancelled or timed out, so the baseline is not established."
                : $"The baseline write or read failed: {text}");
    }

    private void ResolveBaseline(EtcdVerdict verdict, string reason)
    {
        _baselineVerdict = verdict;
        _baselineReason = reason;
        Log("check", $"Baseline: {VerdictLabel(verdict)}. {reason}");
    }

    // Stop leader --------------------------------------------------------

    /// <summary>
    /// The selected member can be stopped only when baseline evidence exists, observations are fresh,
    /// all three voting members report the same leader and that leader is the selected member.
    /// </summary>
    public EtcdStopTarget? GetStopTarget(DateTimeOffset now)
    {
        if (!_deployCompleted || _baselineVerdict != EtcdVerdict.Passed || _stopAttempted)
        {
            return null;
        }

        if (SelectedService is not { } selected) return null;
        if (!TryUnanimousLeader(now, out var leaderId, out var leaderService, out var memberIds)) return null;
        if (!string.Equals(selected, leaderService, StringComparison.Ordinal)) return null;
        return new EtcdStopTarget(selected, memberIds[selected], leaderId, _lastObservedAt!.Value);
    }

    public bool IsObservedLeader(string service, DateTimeOffset now) =>
        TryUnanimousLeader(now, out _, out var leaderService, out _) &&
        string.Equals(service, leaderService, StringComparison.Ordinal);

    public int BeginStop(EtcdStopTarget target)
    {
        _stopAttempted = true;
        _stopCompleted = false;
        _stopFailed = false;
        _stoppedService = target.Service;
        _stoppedMemberId = target.MemberId;
        _preStopLeaderId = target.LeaderId;
        var id = Log("action",
            $"Stop requested for selected leader {target.Service} (member {target.MemberId}, leader {target.LeaderId}, first observed at {FormatAt(target.ObservedAt)}). The adapter rechecks that all three members still report it as leader before stopping its container.");
        _stopRequestRef = id;
        return id;
    }

    public void CompleteStop(DateTimeOffset at)
    {
        _stopCompleted = true;
        _stopCompletedAt = at;
        var id = Log("result",
            $"Docker reported the stop completed for {_stoppedService}. Waiting up to {ObservationDeadlineSeconds} s for the two remaining voting members to report the same new leader. Member {_stoppedMemberId} was not removed from the cluster.");
        _stopOutcomeRef = id;
        _leadershipVerdict = EtcdVerdict.Pending;
        _leadershipReason = $"Waiting for both remaining voting members to report the same new leader within {ObservationDeadlineSeconds} s of the stop.";
        _leadershipRefs.Clear();
        _leadershipRefs.AddRange(StopRefs());
    }

    public void FailStop(string message, bool cancelled, DateTimeOffset at)
    {
        _stopFailed = true;
        _stopFailure = Clean(message);
        _stopWasCancelled = cancelled;
        var failureRef = Log("failure", cancelled
            ? $"Stop request cancelled or timed out: {_stopFailure}"
            : $"Stop request failed: {_stopFailure}");
        var refs = new List<int>();
        if (_stopRequestRef is { } request) refs.Add(request);
        refs.Add(failureRef);
        var changed = TryUnanimousLeader(at, out var leaderId, out var leaderService, out _) &&
                      !string.Equals(leaderId, _preStopLeaderId, StringComparison.Ordinal);
        if (changed)
        {
            var observationRef = Log("observation",
                $"Fresh observation after the failed stop reports {leaderService} as leader (member {leaderId}), not {_preStopLeaderId}.");
            refs.Add(observationRef);
        }

        var reason = changed
            ? $"The reported leader changed before the stop completed: {leaderService} is now reported as leader. The leadership, client and rejoin checks are inconclusive for this run."
            : cancelled
                ? "The stop request was cancelled or timed out, so no failover was tested."
                : $"The stop request failed: {_stopFailure}";
        _stopTargetChanged = changed;
        _stopFailureReason = reason;
        ResolveLeadership(EtcdVerdict.Inconclusive, reason, refs);
        ResolveClient(EtcdVerdict.Inconclusive, "No leader stop completed, so post-failover client operations were not tested.", refs);
        ResolveRejoin(EtcdVerdict.Inconclusive, "No member was stopped, so rejoin and catch-up were not tested.", refs);
    }

    private IEnumerable<int> StopRefs()
    {
        if (_stopRequestRef is { } request) yield return request;
        if (_stopOutcomeRef is { } outcome) yield return outcome;
    }

    private IEnumerable<int> RestartRefs()
    {
        if (_restartRequestRef is { } request) yield return request;
        if (_restartOutcomeRef is { } outcome) yield return outcome;
    }

    private static string Clean(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "The operation failed.";
        var text = message.Trim().ReplaceLineEndings(" ");
        return text.Length <= 300 ? text : text[..297] + "…";
    }
}
