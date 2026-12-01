using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Chapter 05 — Pure C# deterministic discrete-event simulation engine for
/// Two-Phase Commit (2PC) integrated with Optimistic Concurrency Control (OCC):
/// Cross-server transfer T1 ($100 from Server X Account A=$500 to Server Y Account B=$200, total $700 conserved).
/// Demonstrates Phase 1 OCC Validation + Force-Write Prepare WAL, unanimous Yes commit,
/// OCC conflict Abort rollback, and Coordinator crash Uncertain-State Blocking.
/// Follows Distributed-System notes/05-consistency-replication-transactions.md §6.1–§6.3 (P153–P154).
/// </summary>
public sealed class TwoPhaseCommitOccEngine : ISimulationEngine
{
    public const string ScenarioIdValue = "two-phase-commit-occ";
    public const int TotalConservedDollars = 700;

    private readonly int _seed;
    private PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)> _queue = null!;
    private long _currentTimeMs;
    private long _nextQueueSeq;
    private long _nextEventSeq;
    private int _nextMessageNum;
    private int _nextTxNum;

    // Shard A (Server X) & Shard B (Server Y) committed state + OCC version
    private int _balanceA;
    private int _versionA;
    private int _balanceB;
    private int _versionB;

    // Active transaction state
    private ActiveTx? _activeTx;
    private bool _coordinatorAlive;
    private string _coordWalDecision = "Idle";
    private bool _participantXUncertain;
    private bool _participantYUncertain;
    private int? _tentativeA;
    private int? _tentativeB;

    // Metrics
    private int _committedTxCount;
    private int _abortedTxCount;
    private int _messagesSent;
    private string? _lastActiveModuleId;

    private readonly Dictionary<string, MessageEntity> _inFlightMessages = new();
    private readonly List<EventRecord> _eventLog = [];
    private SimulationState _snapshot = null!;

    public TwoPhaseCommitOccEngine(int seed = 42)
    {
        _seed = seed;
        InitializeInternalState();
    }

    public bool IsPrototypeStub => false;

    public event EventHandler<SimulationState>? StateChanged;

    public SimulationState GetState() => _snapshot;

    public long? PeekNextEventTimeMs() =>
        _queue.TryPeek(out var next, out _) ? next.ScheduledTimeMs : null;

    public SimulationState Reset()
    {
        InitializeInternalState();
        StateChanged?.Invoke(this, _snapshot);
        return _snapshot;
    }

    public void DispatchAction(UserAction action)
    {
        switch (action)
        {
            case StartTwoPcTransferAction tx:
                if (_activeTx is not null && (_participantXUncertain || _participantYUncertain))
                {
                    // Blocked on crashed coordinator — cannot start new tx until recovered
                    return;
                }
                if (!_coordinatorAlive)
                {
                    EnqueueWork(_currentTimeMs, new RecoverCoordinatorWork());
                    EnqueueWork(_currentTimeMs + 160, new StartTxWork(tx.Amount, tx.InjectOccConflict, tx.CrashCoordinatorMidPhase));
                }
                else
                {
                    EnqueueWork(_currentTimeMs + 15, new StartTxWork(tx.Amount, tx.InjectOccConflict, tx.CrashCoordinatorMidPhase));
                }
                break;

            case CrashWorkerAction crash when crash.WorkerId == "tx-coord":
                if (_coordinatorAlive)
                {
                    EnqueueWork(_currentTimeMs, new CrashCoordinatorWork(DuringPrepare: _activeTx is not null));
                }
                break;

            case RecoverWorkerAction recover when recover.WorkerId == "tx-coord":
                if (!_coordinatorAlive)
                {
                    EnqueueWork(_currentTimeMs, new RecoverCoordinatorWork());
                }
                break;
        }
    }

    public StepResult Step()
    {
        if (!_queue.TryDequeue(out var work, out _))
        {
            return new StepResult(
                false,
                null,
                _snapshot,
                _coordinatorAlive
                    ? "Timeline finished. Try 'Transfer $100', 'OCC Conflict (Vote No)', or 'Crash Coord (Blocking)'."
                    : "2PC Coordinator is crashed and participants are BLOCKED in Uncertain state. Click 'Recover 2PC Coord' to unblock.");
        }

        _currentTimeMs = Math.Max(_currentTimeMs, work.ScheduledTimeMs);
        var evt = ExecuteWork(work);

        var expiredIds = _inFlightMessages.Values
            .Where(m => m.DeliverAtMs <= _currentTimeMs)
            .Select(m => m.Id)
            .ToList();
        foreach (var id in expiredIds)
        {
            _inFlightMessages.Remove(id);
        }

        RebuildSnapshot();
        StateChanged?.Invoke(this, _snapshot);
        return new StepResult(true, evt, _snapshot);
    }

    private void InitializeInternalState()
    {
        _queue = new PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)>();
        _currentTimeMs = 0;
        _nextQueueSeq = 0;
        _nextEventSeq = 0;
        _nextMessageNum = 0;
        _nextTxNum = 0;

        // Exact P154 balances: A = $500, B = $200 (Total = $700 conserved!)
        _balanceA = 500;
        _versionA = 1;
        _balanceB = 200;
        _versionB = 1;

        _activeTx = null;
        _coordinatorAlive = true;
        _coordWalDecision = "No active decision";
        _participantXUncertain = false;
        _participantYUncertain = false;
        _tentativeA = null;
        _tentativeB = null;

        _committedTxCount = 0;
        _abortedTxCount = 0;
        _messagesSent = 0;
        _lastActiveModuleId = null;

        _inFlightMessages.Clear();
        _eventLog.Clear();

        // Seed exact P154 happy path: T1 transfers $100 from Account A ($500) -> Account B ($200)
        EnqueueWork(0, new StartTxWork(Amount: 100, InjectOccConflict: false, CrashCoordMidPhase: false));

        RebuildSnapshot();
    }

    private EventRecord ExecuteWork(ScheduledWork work) => work switch
    {
        StartTxWork w => HandleStartTx(w),
        SendPrepareWork w => HandleSendPrepare(w),
        ValidateParticipantWork w => HandleValidateParticipant(w),
        CoordinateDecisionWork w => HandleCoordinateDecision(w),
        ApplyDecisionWork w => HandleApplyDecision(w),
        CrashCoordinatorWork w => HandleCrashCoordinator(w),
        RecoverCoordinatorWork => HandleRecoverCoordinator(),
        _ => throw new InvalidOperationException($"Unsupported 2PC work: {work.GetType().Name}")
    };

    private EventRecord HandleStartTx(StartTxWork w)
    {
        var txId = $"T{++_nextTxNum}";
        // Alternate direction if Account A runs low so users can run unlimited transfers cleanly
        var fromAToB = _balanceA >= w.Amount;
        var deltaA = fromAToB ? -w.Amount : w.Amount;
        var deltaB = fromAToB ? w.Amount : -w.Amount;

        var readVerA = _versionA;
        var readVerB = _versionB;

        _tentativeA = _balanceA + deltaA;
        _tentativeB = _balanceB + deltaB;

        // If injecting OCC conflict (§6.3 P154), simulate a concurrent local transaction bumping Server Y's version before Validation
        if (w.InjectOccConflict)
        {
            _versionB++;
        }

        _activeTx = new ActiveTx(
            txId,
            w.Amount,
            fromAToB,
            readVerA,
            readVerB,
            _tentativeA.Value,
            _tentativeB.Value,
            w.InjectOccConflict,
            w.CrashCoordMidPhase);

        _coordWalDecision = $"{txId}: Working Phase";
        SendMessage(MessageKind.ClientRequest, "tx-client", "tx-coord", $"closeTx({txId})", 100);
        _lastActiveModuleId = "tx-coord-mgr";

        var dirLabel = fromAToB ? $"A → B (${w.Amount})" : $"B → A (${w.Amount})";
        var evt = LogEvent(
            SimulationEventType.TxStarted,
            EventCategory.Protocol,
            "tx-client",
            "tx-coord",
            "tx-coord-mgr",
            null,
            $"{txId} Working Phase buffered ({dirLabel}); calling closeTransaction()",
            w.InjectOccConflict
                ? $"{txId} buffered tentative writes (A'=${_tentativeA}, B'=${_tentativeB}) without locking (OCC Working Phase). Meanwhile, a concurrent local write bumped Server Y's version to v{_versionB}, setting up an OCC validation conflict."
                : $"{txId} read A=${_balanceA} (v{readVerA}) and B=${_balanceB} (v{readVerB}) and buffered tentative writes (A'=${_tentativeA}, B'=${_tentativeB}) in isolated OCC workspaces. Committed balances remain untouched (Isolation).",
            new Dictionary<string, string>
            {
                ["txId"] = txId,
                ["transfer"] = dirLabel,
                ["tentativeA"] = $"${_tentativeA}",
                ["tentativeB"] = $"${_tentativeB}",
                ["committedTotal"] = $"${_balanceA + _balanceB}"
            });

        EnqueueWork(_currentTimeMs + 110, new SendPrepareWork(txId, evt.Id));
        return evt;
    }

    private EventRecord HandleSendPrepare(SendPrepareWork w)
    {
        if (_activeTx is null || _activeTx.TxId != w.TxId)
        {
            return LogEvent(SimulationEventType.TwoPcPrepareSent, EventCategory.Protocol, "tx-coord", null, "tx-coord-mgr", w.CauseEventId,
                "No active transaction to prepare", "", new Dictionary<string, string>());
        }

        _coordWalDecision = $"{w.TxId}: Phase 1 (PREPARING)";
        SendMessage(MessageKind.TwoPcPrepare, "tx-coord", "tx-server-x", $"canCommit? {w.TxId}", 110);
        SendMessage(MessageKind.TwoPcPrepare, "tx-coord", "tx-server-y", $"canCommit? {w.TxId}", 110);
        _lastActiveModuleId = "tx-coord-mgr";

        var evt = LogEvent(
            SimulationEventType.TwoPcPrepareSent,
            EventCategory.Protocol,
            "tx-coord",
            null,
            "tx-coord-mgr",
            w.CauseEventId,
            $"Phase 1 (Prepare): Coordinator broadcast canCommit?({w.TxId}) to Server X & Server Y",
            "2PC Phase 1 asks every participant owning a data shard to run local OCC Validation and force-write a Prepare WAL record before voting Yes or No.",
            new Dictionary<string, string>
            {
                ["txId"] = w.TxId,
                ["phase"] = "Phase 1 (Prepare / Voting)",
                ["requiredVotes"] = "2 / 2 (Unanimous Yes)"
            });

        EnqueueWork(_currentTimeMs + 115, new ValidateParticipantWork(w.TxId, "tx-server-x", evt.Id));
        EnqueueWork(_currentTimeMs + 220, new ValidateParticipantWork(w.TxId, "tx-server-y", evt.Id));
        return evt;
    }

    private EventRecord HandleValidateParticipant(ValidateParticipantWork w)
    {
        var tx = _activeTx!;
        var isX = w.ServerId == "tx-server-x";
        var serverName = isX ? "Server X" : "Server Y";
        var readVer = isX ? tx.ReadVerA : tx.ReadVerB;
        var currVer = isX ? _versionA : _versionB;
        var valid = readVer == currVer;

        _lastActiveModuleId = $"{w.ServerId}-occ";

        if (valid)
        {
            if (isX) { tx.VoteX = true; _participantXUncertain = true; }
            else { tx.VoteY = true; _participantYUncertain = true; }

            SendMessage(MessageKind.TwoPcVoteYes, w.ServerId, "tx-coord", $"Vote YES ({tx.TxId})", 100);
            var evt = LogEvent(
                SimulationEventType.OccValidationPassed,
                EventCategory.Protocol,
                w.ServerId,
                "tx-coord",
                $"{w.ServerId}-occ",
                w.CauseEventId,
                $"{serverName} OCC Validation PASSED (v{readVer}==v{currVer}) → Force-wrote WAL & voted YES",
                $"{serverName} verified no concurrent transaction modified its shard since {tx.TxId} started, force-wrote the Prepare record to disk, and entered the Uncertain state awaiting the Coordinator's Phase 2 decision.",
                new Dictionary<string, string>
                {
                    ["txId"] = tx.TxId,
                    ["participant"] = serverName,
                    ["occCheck"] = $"read v{readVer} == current v{currVer} (PASS)",
                    ["vote"] = "YES (Force-wrote Prepare WAL)"
                });

            SchedulePostVotesIfReady(tx, evt.Id);
            return evt;
        }
        else
        {
            if (isX) tx.VoteX = false;
            else tx.VoteY = false;

            SendMessage(MessageKind.TwoPcVoteNo, w.ServerId, "tx-coord", $"Vote NO (OCC!)", 100);
            var evt = LogEvent(
                SimulationEventType.OccValidationFailed,
                EventCategory.Faults,
                w.ServerId,
                "tx-coord",
                $"{w.ServerId}-occ",
                w.CauseEventId,
                $"{serverName} OCC Validation FAILED (read v{readVer} != current v{currVer}) → Voted NO!",
                $"Another transaction already updated {serverName}'s shard to v{currVer}. OCC rejects {tx.TxId} and votes NO; because 2PC requires unanimous Yes, the entire distributed transaction MUST abort.",
                new Dictionary<string, string>
                {
                    ["txId"] = tx.TxId,
                    ["participant"] = serverName,
                    ["occCheck"] = $"read v{readVer} != current v{currVer} (CONFLICT)",
                    ["vote"] = "NO (Local Abort)"
                });

            SchedulePostVotesIfReady(tx, evt.Id);
            return evt;
        }
    }

    private void SchedulePostVotesIfReady(ActiveTx tx, string causeEventId)
    {
        if (!tx.VoteX.HasValue || !tx.VoteY.HasValue) return;

        if (tx.CrashCoordMidPhase && tx.VoteX == true && tx.VoteY == true)
        {
            EnqueueWork(_currentTimeMs + 100, new CrashCoordinatorWork(DuringPrepare: true));
            return;
        }

        EnqueueWork(_currentTimeMs + 115, new CoordinateDecisionWork(tx.TxId, causeEventId));
    }

    private EventRecord HandleCoordinateDecision(CoordinateDecisionWork w)
    {
        var tx = _activeTx!;
        var commit = tx.VoteX == true && tx.VoteY == true;
        tx.GlobalDecision = commit ? "COMMIT" : "ABORT";
        _coordWalDecision = $"{tx.TxId}: {tx.GlobalDecision} (WAL Durable)";
        _lastActiveModuleId = "tx-coord-wal";

        if (commit)
        {
            SendMessage(MessageKind.TwoPcCommit, "tx-coord", "tx-server-x", $"doCommit({tx.TxId})", 110);
            SendMessage(MessageKind.TwoPcCommit, "tx-coord", "tx-server-y", $"doCommit({tx.TxId})", 110);

            var evt = LogEvent(
                SimulationEventType.TwoPcCommitted,
                EventCategory.Protocol,
                "tx-coord",
                null,
                "tx-coord-wal",
                w.CauseEventId,
                $"Phase 2 (Decision): Unanimous YES (2/2) → Coordinator logged COMMIT({tx.TxId}) & sent doCommit",
                $"Both Server X and Server Y voted Yes. The Coordinator force-wrote COMMIT({tx.TxId}) to its WAL and broadcast doCommit to execute the OCC Update Phase atomically.",
                new Dictionary<string, string>
                {
                    ["txId"] = tx.TxId,
                    ["votes"] = "2 / 2 YES",
                    ["walDecision"] = "COMMIT"
                });

            EnqueueWork(_currentTimeMs + 120, new ApplyDecisionWork(tx.TxId, Commit: true, evt.Id));
            return evt;
        }
        else
        {
            SendMessage(MessageKind.TwoPcAbort, "tx-coord", "tx-server-x", $"doAbort({tx.TxId})", 110);
            SendMessage(MessageKind.TwoPcAbort, "tx-coord", "tx-server-y", $"doAbort({tx.TxId})", 110);

            var evt = LogEvent(
                SimulationEventType.TwoPcAborted,
                EventCategory.Faults,
                "tx-coord",
                null,
                "tx-coord-wal",
                w.CauseEventId,
                $"Phase 2 (Decision): Vote NO received → Coordinator logged ABORT({tx.TxId}) & broadcast doAbort",
                $"Because 2PC requires unanimous agreement, Server Y's OCC conflict forces a global ABORT. Server X must discard its tentative write so Account A + Account B stays strictly ${TotalConservedDollars}.",
                new Dictionary<string, string>
                {
                    ["txId"] = tx.TxId,
                    ["votes"] = $"X={(tx.VoteX == true ? "YES" : "NO")}, Y={(tx.VoteY == true ? "YES" : "NO")}",
                    ["walDecision"] = "ABORT"
                });

            EnqueueWork(_currentTimeMs + 120, new ApplyDecisionWork(tx.TxId, Commit: false, evt.Id));
            return evt;
        }
    }

    private EventRecord HandleApplyDecision(ApplyDecisionWork w)
    {
        var tx = _activeTx!;
        _participantXUncertain = false;
        _participantYUncertain = false;

        SendMessage(MessageKind.TwoPcAck, "tx-server-x", "tx-coord", $"ACK {tx.TxId}", 85);
        SendMessage(MessageKind.TwoPcAck, "tx-server-y", "tx-coord", $"ACK {tx.TxId}", 85);

        if (w.Commit)
        {
            _balanceA = tx.TentativeA;
            _balanceB = tx.TentativeB;
            _versionA++;
            _versionB++;
            _committedTxCount++;
            _tentativeA = null;
            _tentativeB = null;
            _activeTx = null;
            _lastActiveModuleId = "tx-server-y-shard";

            return LogEvent(
                SimulationEventType.ClientResponded,
                EventCategory.Protocol,
                "tx-server-y",
                "tx-client",
                "tx-server-y-shard",
                w.CauseEventId,
                $"{tx.TxId} COMMITTED atomically: A=${_balanceA} (v{_versionA}), B=${_balanceB} (v{_versionB}) · Total=${_balanceA + _balanceB}",
                $"Both shards completed the OCC Update Phase and sent ACKs. Total balance A + B = ${_balanceA + _balanceB} (Atomicity & Conservation preserved!).",
                new Dictionary<string, string>
                {
                    ["txId"] = tx.TxId,
                    ["accountA"] = $"${_balanceA} (v{_versionA})",
                    ["accountB"] = $"${_balanceB} (v{_versionB})",
                    ["totalConserved"] = $"${_balanceA + _balanceB}"
                });
        }
        else
        {
            _abortedTxCount++;
            _tentativeA = null;
            _tentativeB = null;
            _activeTx = null;
            _lastActiveModuleId = "tx-server-x-occ";

            return LogEvent(
                SimulationEventType.TwoPcAborted,
                EventCategory.Faults,
                "tx-server-x",
                "tx-client",
                "tx-server-x-occ",
                w.CauseEventId,
                $"{tx.TxId} ROLLED BACK cleanly: A=${_balanceA}, B=${_balanceB} · Total=${_balanceA + _balanceB} preserved",
                $"Server X discarded its prepared workspace and released resources. Neither shard applied partial changes — ACID Atomicity holds.",
                new Dictionary<string, string>
                {
                    ["txId"] = tx.TxId,
                    ["accountA"] = $"${_balanceA}",
                    ["accountB"] = $"${_balanceB}",
                    ["totalConserved"] = $"${_balanceA + _balanceB}"
                });
        }
    }

    private EventRecord HandleCrashCoordinator(CrashCoordinatorWork w)
    {
        _coordinatorAlive = false;
        _lastActiveModuleId = "tx-coord-wal";

        if (_activeTx is not null && (_participantXUncertain || _participantYUncertain))
        {
            _coordWalDecision = $"{_activeTx.TxId}: CRASHED BEFORE PHASE 2";
            return LogEvent(
                SimulationEventType.ParticipantUncertainBlocked,
                EventCategory.Faults,
                "tx-coord",
                null,
                "tx-coord-wal",
                null,
                $"2PC Coordinator CRASHED after YES votes → Server X & Y BLOCKED in Uncertain State!",
                $"Classic 2PC Blocking Problem (§6.2): Server X and Server Y already voted YES and force-wrote Prepare WAL. Neither can unilaterally commit or abort without knowing what the Coordinator decided. Click 'Recover 2PC Coord' to unblock!",
                new Dictionary<string, string>
                {
                    ["txId"] = _activeTx.TxId,
                    ["participantState"] = "UNCERTAIN (BLOCKED)",
                    ["committedTotal"] = $"${_balanceA + _balanceB} (still isolated)"
                });
        }

        return LogEvent(
            SimulationEventType.WorkerCrashed,
            EventCategory.Faults,
            "tx-coord",
            null,
            "tx-coord-mgr",
            null,
            "2PC Coordinator crashed while idle",
            "No transaction was in the Uncertain window, so participants are not blocked. Recover Coordinator to resume transactions.",
            new Dictionary<string, string> { ["status"] = "Crashed (Idle)" });
    }

    private EventRecord HandleRecoverCoordinator()
    {
        _coordinatorAlive = true;
        _lastActiveModuleId = "tx-coord-wal";

        if (_activeTx is not null && (_participantXUncertain || _participantYUncertain))
        {
            var txId = _activeTx.TxId;
            var evt = LogEvent(
                SimulationEventType.CoordinatorRecoveredUnblocked,
                EventCategory.Faults,
                "tx-coord",
                null,
                "tx-coord-wal",
                null,
                $"2PC Coordinator RECOVERED — resuming Phase 2 decision for blocked {txId}",
                "Upon recovery, the Coordinator consults its durable WAL and broadcasts the Phase 2 decision to unblock Uncertain participants.",
                new Dictionary<string, string>
                {
                    ["txId"] = txId,
                    ["action"] = "Resume Phase 2 Decision"
                });

            EnqueueWork(_currentTimeMs + 100, new CoordinateDecisionWork(txId, evt.Id));
            return evt;
        }

        return LogEvent(
            SimulationEventType.WorkerRecovered,
            EventCategory.Faults,
            "tx-coord",
            null,
            "tx-coord-mgr",
            null,
            "2PC Coordinator recovered and ready for transactions",
            "Coordinator is back online.",
            new Dictionary<string, string> { ["status"] = "Healthy" });
    }

    private void SendMessage(MessageKind kind, string src, string dst, string label, int latencyMs)
    {
        var id = $"tx-msg-{++_nextMessageNum}";
        _messagesSent++;
        _inFlightMessages[id] = new MessageEntity(id, kind, src, dst, _currentTimeMs, _currentTimeMs + latencyMs, label);
    }

    private EventRecord LogEvent(
        SimulationEventType type,
        EventCategory category,
        string sourceNodeId,
        string? targetNodeId,
        string? moduleId,
        string? causeEventId,
        string summary,
        string plainExplanation,
        IReadOnlyDictionary<string, string> payload)
    {
        var seq = ++_nextEventSeq;
        var evt = new EventRecord(
            $"tx-evt-{seq:0000}",
            _currentTimeMs,
            seq,
            type,
            category,
            sourceNodeId,
            targetNodeId,
            moduleId,
            causeEventId,
            summary,
            plainExplanation,
            payload);
        _eventLog.Add(evt);
        return evt;
    }

    private void EnqueueWork(long timeMs, ScheduledWork work)
    {
        var seq = ++_nextQueueSeq;
        _queue.Enqueue(work with { ScheduledTimeMs = timeMs }, (timeMs, seq));
    }

    private void RebuildSnapshot()
    {
        var clientNode = new NodeState(
            Id: "tx-client",
            Name: "Tx Client",
            Role: NodeRole.Client,
            Health: _activeTx is not null ? NodeHealthStatus.Processing : NodeHealthStatus.Healthy,
            Capacity: 1,
            ActiveTaskCount: _activeTx is not null ? 1 : 0,
            StatusSummary: _activeTx is not null ? $"Running {_activeTx.TxId}" : $"Conserved ${_balanceA + _balanceB}",
            PlainDescription: "Initiates cross-server bank transfer transactions ($100 between Account A on Server X and Account B on Server Y) and calls closeTransaction() to trigger 2PC.",
            GridX: -3.2,
            GridY: 0.0,
            Modules:
            [
                new ModuleState(
                    "tx-client-driver", "tx-client", "Tx Driver", "ACID Client",
                    "Runs Working Phase reads/writes across shards and asks 2PC Coordinator to commit atomically.",
                    _activeTx is not null ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    [
                        _activeTx is not null ? $"Active: {_activeTx.TxId} (${_activeTx.Amount})" : "Idle — ready for next transfer",
                        $"Committed: {_committedTxCount} · Aborted: {_abortedTxCount}"
                    ],
                    new Dictionary<string, string>
                    {
                        ["Total Conserved"] = $"${_balanceA + _balanceB}",
                        ["Committed / Aborted"] = $"{_committedTxCount} / {_abortedTxCount}"
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var coordNode = new NodeState(
            Id: "tx-coord",
            Name: "2PC Coord",
            Role: NodeRole.ZooKeeperNode, // Crisp coordinator styling with crown/status pill
            Health: !_coordinatorAlive
                ? NodeHealthStatus.Failed
                : _activeTx is not null
                    ? NodeHealthStatus.Processing
                    : NodeHealthStatus.Healthy,
            Capacity: 2,
            ActiveTaskCount: _activeTx is not null ? 1 : 0,
            StatusSummary: !_coordinatorAlive
                ? "CRASHED (Blocking!)"
                : _activeTx is not null
                    ? $"2PC {_activeTx.TxId} · Active"
                    : $"Ready · {_committedTxCount} OK / {_abortedTxCount} Abort",
            PlainDescription: "Single 2PC Coordinator. Runs Phase 1 (canCommit? requiring unanimous Yes from all shards) and Phase 2 (force-writes Commit/Abort to WAL before broadcasting doCommit/doAbort). Crashing mid-phase blocks Uncertain participants (§6.2).",
            GridX: 0.0,
            GridY: 0.0,
            Modules:
            [
                new ModuleState(
                    "tx-coord-mgr", "tx-coord", "2PC Protocol", "Prepare & Decide",
                    "Collects unanimous Yes votes in Phase 1 and broadcasts doCommit or doAbort in Phase 2.",
                    !_coordinatorAlive ? ModuleStatus.Failed : (_lastActiveModuleId == "tx-coord-mgr" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 0.0,
                    [$"Decision WAL: {_coordWalDecision}", $"Committed: {_committedTxCount} · Aborted: {_abortedTxCount}"],
                    new Dictionary<string, string>
                    {
                        ["Coordinator"] = _coordinatorAlive ? "Online" : "CRASHED",
                        ["Decision State"] = _coordWalDecision
                    }),
                new ModuleState(
                    "tx-coord-wal", "tx-coord", "Decision WAL", "Durable Commit Log",
                    "Force-writes the global Commit/Abort decision to disk before sending Phase 2 messages so crash recovery remains consistent.",
                    !_coordinatorAlive ? ModuleStatus.Failed : (_lastActiveModuleId == "tx-coord-wal" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    2.8, 0.0,
                    [$"WAL: {_coordWalDecision}"],
                    new Dictionary<string, string>
                    {
                        ["Committed Txs"] = _committedTxCount.ToString(),
                        ["Aborted Txs"] = _abortedTxCount.ToString()
                    })
            ],
            InternalLinks:
            [
                new ModuleLink("tx-cl-1", "tx-coord-mgr", "tx-coord-wal", "Force-Write Decision")
            ],
            InboxItems: [],
            OutboxItems: []);

        var serverX = BuildShardNode(
            "tx-server-x", "Server X (A)", "Account A",
            _balanceA, _versionA, _tentativeA, _participantXUncertain, 3.0, -2.2);

        var serverY = BuildShardNode(
            "tx-server-y", "Server Y (B)", "Account B",
            _balanceB, _versionB, _tentativeB, _participantYUncertain, 3.0, 2.2);

        var nodes = new List<NodeState> { clientNode, coordNode, serverX, serverY };

        var links = new List<LinkState>
        {
            new("tx-l-c-coord", "tx-client", "tx-coord", 100, "closeTx()"),
            new("tx-l-coord-x", "tx-coord", "tx-server-x", 110, "2PC Shard A"),
            new("tx-l-coord-y", "tx-coord", "tx-server-y", 110, "2PC Shard B")
        };

        var activeMsgs = _inFlightMessages.Values
            .Select(m => new MessageState(
                m.Id, m.Kind, m.SourceNodeId, m.TargetNodeId,
                TaskId: null, AttemptId: null,
                m.SentAtMs, m.DeliverAtMs,
                MessageDeliveryStatus.InFlight,
                m.Label))
            .ToList();

        _snapshot = new SimulationState(
            ScenarioIdValue,
            "Ch 05 · 2PC + OCC Distributed Transactions",
            IsPrototypeStub: false,
            _seed,
            _currentTimeMs,
            nodes,
            links,
            activeMsgs,
            Jobs: [],
            Tasks: [],
            Attempts: [],
            EventLog: _eventLog.ToList(),
            Metrics: new SimulatedMetrics(
                SimulatedTimeMs: _currentTimeMs,
                QueueDepth: (_participantXUncertain ? 1 : 0) + (_participantYUncertain ? 1 : 0),
                PendingTasks: _activeTx is not null ? 1 : 0,
                RunningTasks: _activeTx is not null ? 1 : 0,
                CompletedTasks: _committedTxCount,
                DispatchedTasks: _nextTxNum,
                RetryCount: _abortedTxCount,
                MessagesSent: _messagesSent,
                MessagesDropped: 0,
                StaleResultsIgnored: 0,
                LastJobDurationMs: null,
                ArmedDelayCount: 0,
                ArmedDropCount: 0));
    }

    private NodeState BuildShardNode(
        string id,
        string name,
        string acctName,
        int balance,
        int version,
        int? tentative,
        bool uncertain,
        double gx,
        double gy)
    {
        var blocked = uncertain && !_coordinatorAlive;
        var summary = blocked
            ? $"UNCERTAIN · BLOCKED (${balance})"
            : uncertain
                ? $"Prepared (${balance} → ${tentative})"
                : $"{acctName}: ${balance} · v{version}";

        var health = blocked
            ? NodeHealthStatus.Suspected
            : uncertain
                ? NodeHealthStatus.Processing
                : NodeHealthStatus.Healthy;

        return new NodeState(
            Id: id,
            Name: name,
            Role: NodeRole.StorageNode,
            Health: health,
            Capacity: 1,
            ActiveTaskCount: uncertain ? 1 : 0,
            StatusSummary: summary,
            PlainDescription: $"{name} owns {acctName} (${balance}, v{version}). In 2PC + OCC, Phase 1 validates read version against committed version and force-writes Prepare WAL before voting Yes; Phase 2 runs the OCC Update Phase.",
            GridX: gx,
            GridY: gy,
            Modules:
            [
                new ModuleState(
                    $"{id}-occ", id, "OCC Validator", "Phase 1 Backward Check",
                    "Checks whether any concurrent transaction updated this shard since Working Phase began. Votes Yes (after WAL force-write) or No (abort).",
                    blocked ? ModuleStatus.Suspected : (_lastActiveModuleId == $"{id}-occ" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 0.0,
                    [
                        tentative.HasValue ? $"Tentative workspace: {acctName}' = ${tentative}" : "Workspace empty (Isolated)",
                        blocked ? "BLOCKED in Uncertain State — waiting for Coordinator!" : (uncertain ? "Prepared (Voted YES, awaiting Phase 2)" : "Idle")
                    ],
                    new Dictionary<string, string>
                    {
                        ["2PC State"] = blocked ? "UNCERTAIN (BLOCKED)" : (uncertain ? "Prepared (YES)" : "Idle"),
                        ["Committed Version"] = $"v{version}"
                    }),
                new ModuleState(
                    $"{id}-shard", id, $"{acctName} Shard", "Phase 2 Atomic Store",
                    "Committed account ledger updated only during 2PC Phase 2 (doCommit).",
                    _lastActiveModuleId == $"{id}-shard" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    2.8, 0.0,
                    [$"Committed {acctName} = ${balance} (v{version})", $"Total A + B = ${_balanceA + _balanceB}"],
                    new Dictionary<string, string>
                    {
                        [acctName] = $"${balance}",
                        ["Version"] = $"v{version}"
                    })
            ],
            InternalLinks:
            [
                new ModuleLink($"{id}-il1", $"{id}-occ", $"{id}-shard", "doCommit → Update")
            ],
            InboxItems: [],
            OutboxItems: []);
    }

    private sealed class ActiveTx(
        string txId,
        int amount,
        bool fromAToB,
        int readVerA,
        int readVerB,
        int tentativeA,
        int tentativeB,
        bool injectOccConflict,
        bool crashCoordMidPhase)
    {
        public string TxId { get; } = txId;
        public int Amount { get; } = amount;
        public bool FromAToB { get; } = fromAToB;
        public int ReadVerA { get; } = readVerA;
        public int ReadVerB { get; } = readVerB;
        public int TentativeA { get; } = tentativeA;
        public int TentativeB { get; } = tentativeB;
        public bool InjectOccConflict { get; } = injectOccConflict;
        public bool CrashCoordMidPhase { get; } = crashCoordMidPhase;
        public bool? VoteX { get; set; }
        public bool? VoteY { get; set; }
        public string? GlobalDecision { get; set; }
    }

    private sealed record MessageEntity(
        string Id,
        MessageKind Kind,
        string SourceNodeId,
        string TargetNodeId,
        long SentAtMs,
        long DeliverAtMs,
        string Label);

    private abstract record ScheduledWork
    {
        public long ScheduledTimeMs { get; init; }
    }

    private sealed record StartTxWork(int Amount, bool InjectOccConflict, bool CrashCoordMidPhase) : ScheduledWork;
    private sealed record SendPrepareWork(string TxId, string CauseEventId) : ScheduledWork;
    private sealed record ValidateParticipantWork(string TxId, string ServerId, string CauseEventId) : ScheduledWork;
    private sealed record CoordinateDecisionWork(string TxId, string CauseEventId) : ScheduledWork;
    private sealed record ApplyDecisionWork(string TxId, bool Commit, string CauseEventId) : ScheduledWork;
    private sealed record CrashCoordinatorWork(bool DuringPrepare) : ScheduledWork;
    private sealed record RecoverCoordinatorWork : ScheduledWork;
}
