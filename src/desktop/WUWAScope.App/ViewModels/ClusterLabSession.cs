using System.Text.Json;
using WUWAScope.Docker;

namespace WUWAScope.App.ViewModels;

public sealed record ClusterLabEvent(int Reference, DateTimeOffset AtUtc, string Kind, string Source, string Detail);

/// <summary>
/// Pure C# state, freshness, verdict, event log, and atomic evidence persistence model
/// shared by Redis, ZooKeeper, Kafka, and HDFS native Docker lab windows.
/// Contains no Avalonia or Docker process dependencies.
/// </summary>
public sealed class ClusterLabSession
{
    public static readonly TimeSpan ObservationFreshWindow = TimeSpan.FromSeconds(5);

    private readonly string _runId;
    private readonly string _templateId;
    private readonly string _image;
    private readonly string _evidenceFolder;
    private readonly string _recoveryTarget;
    private readonly string _evidenceLimit;
    private readonly string _restartOutcome;
    private readonly string _manualReadOutcome;
    private readonly bool _peerTopology;
    private readonly bool _hasRecoveryCheck;
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<ClusterLabEvent> _events = [];

    private LabNode[] _nodes = [];
    private string? _written;
    private string? _valueBeforeStop;
    private string? _writtenWhileStopped;
    private string? _stopped;
    private int? _stopRef;
    private int? _stoppedWriteRef;
    private int? _restartRef;
    private int? _getRef;
    private int _sequence;

    public ClusterLabSession(
        string runId,
        string templateId,
        string image,
        string evidenceFolder,
        string recoveryTarget,
        string evidenceLimit,
        string restartOutcome,
        string manualReadOutcome,
        bool peerTopology,
        bool hasRecoveryCheck,
        Func<DateTimeOffset>? clock = null)
    {
        _runId = runId;
        _templateId = templateId;
        _image = image;
        _evidenceFolder = evidenceFolder;
        _recoveryTarget = recoveryTarget;
        _evidenceLimit = evidenceLimit;
        _restartOutcome = restartOutcome;
        _manualReadOutcome = manualReadOutcome;
        _peerTopology = peerTopology;
        _hasRecoveryCheck = hasRecoveryCheck;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        VerdictText = hasRecoveryCheck
            ? "Not started — stop a node, write a new value while it is stopped, restart it, then verify."
            : string.Empty;
    }

    public IReadOnlyList<ClusterLabEvent> Events => _events;
    public IReadOnlyList<LabNode> Nodes => _nodes;
    public DateTimeOffset? ObservedAt { get; private set; }
    public bool ObservationFailed { get; private set; }
    public bool Deployed { get; private set; }
    public bool StopAttempted { get; private set; }
    public bool Restarted { get; private set; }
    public bool Verified { get; private set; }
    public bool CheckInvalidated { get; private set; }
    public string? StoppedService => _stopped;
    public string? WrittenWhileStopped => _writtenWhileStopped;
    public string VerdictText { get; private set; }
    public int Sequence => _sequence;

    public int RecordEvent(string kind, string source, string detail)
    {
        var item = new ClusterLabEvent(++_sequence, _clock(), kind, source, detail);
        _events.Add(item);
        return item.Reference;
    }

    public void RecordDeployed()
    {
        Deployed = true;
        RecordEvent("Action", "Deploy", "Adapter reported deployment ready.");
    }

    public void RecordObservation(LabNode[] nodes)
    {
        _nodes = nodes;
        ObservationFailed = false;
        ObservedAt = _clock();
        foreach (var node in nodes)
        {
            RecordEvent("Observation", node.Service,
                $"container={node.Container}; reportedState={node.Role ?? "unknown"}; detail={node.Detail ?? "unknown"}; {node.Error ?? "report received"}");
        }
    }

    public void RecordObservationFailure()
    {
        ObservationFailed = true;
    }

    public LabNode? GetNode(string service) =>
        _nodes.FirstOrDefault(node => node.Service == service);

    public bool IsFreshObservation() =>
        ObservedAt is { } at && _clock() - at <= ObservationFreshWindow;

    public bool IsObservedContainerState(string service, string expected) =>
        IsFreshObservation() &&
        string.Equals(GetNode(service)?.Container, expected, StringComparison.OrdinalIgnoreCase);

    public bool IsNodeStale(LabNode? node) =>
        node is null || node.Error is not null || ObservationFailed || !IsFreshObservation();

    public TimeSpan? ObservationAge() =>
        ObservedAt is { } observed ? _clock() - observed : null;

    public void ValidateWrite(string value)
    {
        if (_hasRecoveryCheck && Restarted && !Verified)
            throw new InvalidOperationException("Verify the recovered node before writing again.");
        if (_hasRecoveryCheck && _stopped is not null && !Restarted && !IsObservedContainerState(_stopped, "exited"))
            throw new InvalidOperationException("Wait for a fresh exited-container observation before writing while the selected node is stopped.");
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Enter a value first.");
        if (_hasRecoveryCheck && _stopped is not null && !Restarted && _valueBeforeStop is not null && value == _valueBeforeStop)
            throw new InvalidOperationException("Use a different value from the one written before stopping the node.");
    }

    public void RecordWrite(string value, string outcome)
    {
        _written = value;
        if (_hasRecoveryCheck && _stopped is not null && !Restarted)
        {
            _writtenWhileStopped = value;
            _stoppedWriteRef = RecordEvent("Write", _stopped,
                $"Value written while this node was stopped: {JsonSerializer.Serialize(value)}. {outcome}");
        }
        else
        {
            RecordEvent("Write", "cluster", $"Successful write: {JsonSerializer.Serialize(value)}. {outcome}");
        }

        if (_hasRecoveryCheck && Restarted && Verified)
        {
            CheckInvalidated = true;
            _writtenWhileStopped = null;
        }

        Verified = false;
        if (_hasRecoveryCheck)
        {
            VerdictText = _stopped is null
                ? "Not started — stop a node, write a new value while it is stopped, restart it, then verify."
                : Restarted
                    ? $"Inconclusive — a later write invalidated the recovery check. {_evidenceLimit}"
                    : $"Inconclusive — latest value written while the node was stopped is recorded; restart and verify. {_evidenceLimit}";
        }
    }

    public void RecordManualRead(string service, string value)
    {
        RecordEvent("Read", service, $"Returned value {JsonSerializer.Serialize(value)}. {_manualReadOutcome}");
    }

    public void ValidateStop(string service, bool canStop)
    {
        if (StopAttempted)
            throw new InvalidOperationException("Only one stop attempt is allowed in this run.");
        if (!canStop)
            throw new InvalidOperationException("This node cannot be stopped by the selected template.");
        if (!IsObservedContainerState(service, "running"))
            throw new InvalidOperationException("The selected node must have a fresh running-container observation.");
    }

    public void BeginStopAttempt()
    {
        _valueBeforeStop = _written;
        StopAttempted = true;
    }

    public void RecordStopCompleted(string service)
    {
        _stopped = service;
        Restarted = false;
        Verified = false;
        _writtenWhileStopped = null;
        _stoppedWriteRef = _restartRef = _getRef = null;
        _stopRef = RecordEvent("Stop", service, "Adapter completed the selected-node stop request.");
        VerdictText = "Inconclusive — waiting for Docker to report exited, then a new write, restart and read.";
    }

    public void ValidateRestart(string service)
    {
        if (_hasRecoveryCheck && (_stopped is null || service != _stopped))
            throw new InvalidOperationException("Select the stopped node to restart it for this check.");
        if (!IsObservedContainerState(service, "exited"))
            throw new InvalidOperationException("Restart is available only after Docker reports the selected node exited.");
    }

    public void RecordRestartCompleted(string service)
    {
        Restarted = true;
        _restartRef = RecordEvent("Restart", service, _restartOutcome);
        VerdictText = $"Inconclusive — recovery readiness passed; read via {_recoveryTarget} to verify the value written while the node was stopped. {_evidenceLimit}";
    }

    public string ValidateVerify()
    {
        if (_stopped is null || _writtenWhileStopped is null || !Restarted)
            throw new InvalidOperationException("Stop a node, write while Docker reports it exited, and restart that same node first.");
        if (!IsObservedContainerState(_stopped, "running"))
            throw new InvalidOperationException("Wait for a fresh running-container observation before verification.");
        return _stopped;
    }

    public void RecordVerifyResult(string service, string actual)
    {
        _getRef = RecordEvent("Read", service,
            $"Recovery check read via {service} ({_recoveryTarget}): {JsonSerializer.Serialize(actual)}.");
        Verified = true;
        var references = $"Refs: #{_stopRef}, #{_stoppedWriteRef}, #{_restartRef}, #{_getRef}.";
        VerdictText = actual == _writtenWhileStopped
            ? $"Passed — {_recoveryTarget} returned the latest value written while the node was stopped. {references} {_evidenceLimit}"
            : $"Failed — {_recoveryTarget} did not return the latest value written while the node was stopped. {references}";
    }

    public void RecordActionIncomplete(string label, bool isFailure)
    {
        if (!_hasRecoveryCheck) return;
        if (isFailure) Verified = false;
        VerdictText = isFailure
            ? $"Inconclusive — {label} did not complete successfully. Refs: #{_sequence}. {_evidenceLimit}"
            : $"Inconclusive — {label} did not complete. Refs: #{_sequence}. {_evidenceLimit}";
    }

    public bool CanEnableWrite(bool controlsBusy, bool closeRequested) =>
        !controlsBusy && Deployed && !closeRequested &&
        (!_hasRecoveryCheck || !(Restarted && !Verified) && (_stopped is null || Restarted || IsObservedContainerState(_stopped, "exited")));

    public bool CanEnableStop(bool controlsBusy, bool closeRequested, string? selected, bool adapterCanStop) =>
        !controlsBusy && Deployed && !StopAttempted && (_peerTopology || _stopped is null) &&
        selected is not null && adapterCanStop && IsObservedContainerState(selected, "running") && !closeRequested;

    public bool CanEnableRestart(bool controlsBusy, bool closeRequested, string? selected) =>
        !controlsBusy && Deployed && (!_hasRecoveryCheck || _stopped is not null && selected == _stopped) &&
        (_peerTopology || !Restarted) && IsObservedContainerState(selected ?? "", "exited") && !closeRequested;

    public bool CanEnableVerify(bool controlsBusy, bool closeRequested) =>
        _hasRecoveryCheck && !controlsBusy && Deployed && _stopped is not null && _writtenWhileStopped is not null &&
        Restarted && IsObservedContainerState(_stopped, "running") && !Verified && !CheckInvalidated && !closeRequested;

    public string BuildDefaultEvidencePath()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WUWAScope",
            _evidenceFolder);
        return Path.Combine(folder, $"{_runId}.json");
    }

    public string SaveEvidenceTo(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Record the save event before serializing so the persisted file is self-contained.
        RecordEvent("Save evidence", path, "Saving evidence record separately.");
        var json = JsonSerializer.Serialize(new
        {
            runId = _runId,
            templateId = _templateId,
            image = _image,
            savedAtUtc = _clock(),
            events = _events,
            verdict = VerdictText,
            evidenceReferences = new
            {
                stop = _stopRef,
                stoppedWrite = _stoppedWriteRef,
                restart = _restartRef,
                get = _getRef
            }
        }, new JsonSerializerOptions { WriteIndented = true });

        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
        return path;
    }
}
