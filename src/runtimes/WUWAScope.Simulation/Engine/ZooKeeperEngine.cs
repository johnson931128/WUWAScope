using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Chapter 03 — Pure C# deterministic discrete-event simulation engine for ZooKeeper Coordination:
/// ZAB Quorum writes (Epoch &amp; zxid), Version CAS (/app/config), Sessions &amp; Ephemeral Sequential Locks,
/// One-Shot Predecessor Watches (avoiding Thundering Herd), and External Storage Fencing Tokens.
/// Follows Distributed-System notes/03-zookeeper.md §2–§8.
/// </summary>
public sealed class ZooKeeperEngine : ISimulationEngine
{
    public const string ScenarioIdValue = "zookeeper-coordination";
    public const int Epoch = 7;
    public const int QuorumRequired = 2; // 3 voting servers (Leader + F1 + F2) -> floor(3/2) + 1 = 2

    private readonly int _seed;
    private PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)> _queue = null!;
    private long _currentTimeMs;
    private long _nextQueueSeq;
    private long _nextEventSeq;
    private int _nextMessageNum;

    // ZAB & Znode tree state
    private int _zxidCounter;
    private int _configLimit;
    private int _configVersion;
    private int _nextLockSeq;
    private int _nextFencingToken;

    // Voting followers health
    private readonly Dictionary<string, bool> _serverAlive = new();
    private readonly Dictionary<string, int> _replicatedZxid = new();

    // Lock queue: ordered ephemeral sequential entries under /locks/job
    private readonly List<LockEntry> _lockQueue = [];
    // One-shot watches: watchedZnodeName -> watchingClientId
    private readonly Dictionary<string, string> _oneShotWatches = new();
    // Client sessions & ownership state
    private readonly Dictionary<string, ClientSessionState> _clients = new();

    // External storage with atomic Fencing Token guard (§8.4)
    private int _maxAcceptedToken;
    private string _storageValue = "init";
    private int _storageAcceptedCount;
    private int _storageRejectedCount;

    // Active in-flight messages & log
    private readonly Dictionary<string, MessageEntity> _inFlightMessages = new();
    private readonly List<EventRecord> _eventLog = [];
    private int _messagesSent;
    private int _casRejectedCount;
    private int _watchesTriggeredCount;
    private int _armedDelayMs;
    private string? _lastActiveModuleId;

    private SimulationState _snapshot = null!;

    public ZooKeeperEngine(int seed = 42)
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
            case TriggerZkConfigCasRaceAction:
                ScheduleConfigCasRace();
                break;

            case ToggleZkLockAction:
                ScheduleLockReleaseOrAcquire();
                break;

            case SimulateZkSessionExpiryFencingAction:
                ScheduleSessionExpiryAndFencing();
                break;

            case CrashWorkerAction crash:
                if (crash.WorkerId is "zk-f1" or "zk-f2" && _serverAlive.TryGetValue(crash.WorkerId, out var alive) && alive)
                {
                    EnqueueWork(_currentTimeMs, new SetFollowerHealthWork(crash.WorkerId, Alive: false));
                }
                break;

            case RecoverWorkerAction recover:
                if (recover.WorkerId is "zk-f1" or "zk-f2" && _serverAlive.TryGetValue(recover.WorkerId, out var isAlive) && !isAlive)
                {
                    EnqueueWork(_currentTimeMs, new SetFollowerHealthWork(recover.WorkerId, Alive: true));
                }
                break;

            case DelayNextMessageAction delay:
                _armedDelayMs = Math.Max(300, delay.ExtraDelayMs);
                RebuildSnapshot();
                StateChanged?.Invoke(this, _snapshot);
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
                "Timeline finished. Try 'Config CAS Race', 'Release / Acquire', 'Session Expire + Fence', or crash a Follower.");
        }

        _currentTimeMs = Math.Max(_currentTimeMs, work.ScheduledTimeMs);
        var evt = ExecuteWork(work);

        // Retire delivered in-flight messages once simulated clock passes delivery time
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

        // Matches notes/03-zookeeper.md §3.3 & §4.2 initial values
        _zxidCounter = 40;
        _configLimit = 10;
        _configVersion = 4;
        _nextLockSeq = 0;
        _nextFencingToken = 40;

        _serverAlive.Clear();
        _serverAlive["zk-leader"] = true;
        _serverAlive["zk-f1"] = true;
        _serverAlive["zk-f2"] = true;

        _replicatedZxid.Clear();
        _replicatedZxid["zk-leader"] = 40;
        _replicatedZxid["zk-f1"] = 40;
        _replicatedZxid["zk-f2"] = 40;

        _lockQueue.Clear();
        _oneShotWatches.Clear();
        _clients.Clear();
        _clients["zk-c1"] = new ClientSessionState("zk-c1", "Client 1", "S1", sessionActive: true);
        _clients["zk-c2"] = new ClientSessionState("zk-c2", "Client 2", "S2", sessionActive: true);

        _maxAcceptedToken = 0;
        _storageValue = "init";
        _storageAcceptedCount = 0;
        _storageRejectedCount = 0;

        _inFlightMessages.Clear();
        _eventLog.Clear();
        _messagesSent = 0;
        _casRejectedCount = 0;
        _watchesTriggeredCount = 0;
        _armedDelayMs = 0;
        _lastActiveModuleId = null;

        // Seed deterministic teaching timeline:
        // 1) Client 1 acquires /locks/job/x-001 (Token 41) via ZAB Quorum (Leader + F1)
        // 2) Client 2 queues /locks/job/x-002 (Token 42) and sets one-shot Watch on x-001
        // 3) Client 1 performs valid external write with Token 41 (maxToken -> 41)
        EnqueueWork(0, new ProposeCreateLockWork("zk-c1"));
        EnqueueWork(480, new ProposeCreateLockWork("zk-c2"));
        EnqueueWork(1020, new SendStorageWriteWork("zk-c1", ExplicitToken: null, OpLabel: "write-A"));

        RebuildSnapshot();
    }

    private void ScheduleConfigCasRace()
    {
        var baseTime = _currentTimeMs + 20;
        var expectedVer = _configVersion;
        // Exact §4.2 scenario: Client 1 wants limit + 1, Client 2 wants limit + 2, both read expectedVersion
        EnqueueWork(baseTime, new ProposeConfigCasWork("zk-c1", _configLimit + 1, expectedVer));
        EnqueueWork(baseTime + 320, new ProposeConfigCasWork("zk-c2", _configLimit + 2, expectedVer));
    }

    private void ScheduleLockReleaseOrAcquire()
    {
        var baseTime = _currentTimeMs + 20;
        if (_lockQueue.Count > 0)
        {
            var holder = _lockQueue[0];
            EnqueueWork(baseTime, new ProposeDeleteLockWork(holder.ClientId, holder.SeqName, FromSessionExpiry: false));
            return;
        }

        // If queue is empty, re-queue C1 and C2 cleanly
        var c1 = _clients["zk-c1"];
        var c2 = _clients["zk-c2"];
        c1.SessionActive = true;
        c2.SessionActive = true;
        EnqueueWork(baseTime, new ProposeCreateLockWork("zk-c1"));
        EnqueueWork(baseTime + 460, new ProposeCreateLockWork("zk-c2"));
    }

    private void ScheduleSessionExpiryAndFencing()
    {
        var baseTime = _currentTimeMs + 20;

        // Ensure there is a lock holder and a waiting successor; if not, set up C1 (holder) & C2 (watcher)
        if (_lockQueue.Count == 0)
        {
            _clients["zk-c1"].SessionActive = true;
            _clients["zk-c2"].SessionActive = true;
            EnqueueWork(baseTime, new ProposeCreateLockWork("zk-c1"));
            EnqueueWork(baseTime + 440, new ProposeCreateLockWork("zk-c2"));
            EnqueueWork(baseTime + 960, new ExpireHolderAndFenceWork());
            return;
        }

        if (_lockQueue.Count == 1)
        {
            var holderId = _lockQueue[0].ClientId;
            var otherId = holderId == "zk-c1" ? "zk-c2" : "zk-c1";
            _clients[otherId].SessionActive = true;
            EnqueueWork(baseTime, new ProposeCreateLockWork(otherId));
            EnqueueWork(baseTime + 480, new ExpireHolderAndFenceWork());
            return;
        }

        EnqueueWork(baseTime, new ExpireHolderAndFenceWork());
    }

    private EventRecord ExecuteWork(ScheduledWork work) => work switch
    {
        ProposeCreateLockWork w => HandleProposeCreateLock(w),
        ZabAckWork w => HandleZabAck(w),
        ZabCommitWork w => HandleZabCommit(w),
        RegisterWatchWork w => HandleRegisterWatch(w),
        ProposeConfigCasWork w => HandleProposeConfigCas(w),
        ProposeDeleteLockWork w => HandleProposeDeleteLock(w),
        FireWatchWork w => HandleFireWatch(w),
        AcquireAfterWatchWork w => HandleAcquireAfterWatch(w),
        SendStorageWriteWork w => HandleSendStorageWrite(w),
        DeliverStorageWriteWork w => HandleDeliverStorageWrite(w),
        ExpireHolderAndFenceWork => HandleExpireHolderAndFence(),
        SetFollowerHealthWork w => HandleSetFollowerHealth(w),
        _ => throw new InvalidOperationException($"Unsupported ZooKeeper work: {work.GetType().Name}")
    };

    private EventRecord HandleProposeCreateLock(ProposeCreateLockWork w)
    {
        var client = _clients[w.ClientId];
        client.SessionActive = true;
        var nextZxid = _zxidCounter + 1;
        var seqName = $"x-{_nextLockSeq + 1:000}";
        var token = _nextFencingToken + 1;

        var gw = _serverAlive["zk-f1"] ? "zk-f1" : (_serverAlive["zk-f2"] ? "zk-f2" : "zk-leader");
        SendMessage(MessageKind.ClientRequest, w.ClientId, gw, $"create {seqName}", 80);

        var aliveFollowers = GetAliveFollowers();
        if (aliveFollowers.Count == 0)
        {
            _lastActiveModuleId = "zk-leader-proposer";
            return LogEvent(
                SimulationEventType.ZabProposed,
                EventCategory.Faults,
                "zk-leader",
                null,
                "zk-leader-proposer",
                null,
                $"Quorum lost (1/3 voting servers) — proposal ({Epoch},{nextZxid}) blocked",
                $"ZooKeeper needs at least {QuorumRequired} of 3 voting servers (Leader + 1 Follower) to commit writes. With both Followers crashed, {client.Name}'s lock request safely blocks instead of faking ownership.",
                new Dictionary<string, string>
                {
                    ["zxid"] = $"({Epoch},{nextZxid})",
                    ["quorum"] = $"1 / {QuorumRequired} (BLOCKED)",
                    ["requestedZnode"] = $"/locks/job/{seqName}"
                });
        }

        _zxidCounter = nextZxid;
        _replicatedZxid["zk-leader"] = nextZxid;
        _nextLockSeq++;
        _nextFencingToken = token;

        foreach (var f in aliveFollowers)
        {
            SendMessage(MessageKind.ZabProposal, "zk-leader", f, $"Prop ({Epoch},{nextZxid})", 95);
        }

        var ackFollower = aliveFollowers[0];
        var prop = new PendingZabOp(
            nextZxid,
            ZabOpKind.CreateLock,
            w.ClientId,
            seqName,
            token,
            NewConfigLimit: null,
            FromSessionExpiry: false);

        var ackEvent = LogEvent(
            SimulationEventType.ZabProposed,
            EventCategory.Protocol,
            "zk-leader",
            ackFollower,
            "zk-leader-proposer",
            null,
            $"ZAB Proposal ({Epoch},{nextZxid}) for /locks/job/{seqName} (Token {token})",
            $"{client.Name} requested an ephemeral sequential lock node {seqName}. The Leader assigned zxid ({Epoch},{nextZxid}) and broadcast the proposal to healthy Followers.",
            new Dictionary<string, string>
            {
                ["zxid"] = $"({Epoch},{nextZxid})",
                ["znode"] = $"/locks/job/{seqName}",
                ["fencingToken"] = token.ToString(),
                ["client"] = client.Name
            });

        EnqueueWork(_currentTimeMs + 100 + ConsumeArmedDelay(), new ZabAckWork(ackFollower, prop, ackEvent.Id));
        _lastActiveModuleId = "zk-leader-proposer";
        return ackEvent;
    }

    private EventRecord HandleProposeConfigCas(ProposeConfigCasWork w)
    {
        var client = _clients[w.ClientId];
        var gw = _serverAlive["zk-f1"] ? "zk-f1" : (_serverAlive["zk-f2"] ? "zk-f2" : "zk-leader");
        SendMessage(MessageKind.ClientRequest, w.ClientId, gw, $"setData v={w.ExpectedVersion}", 85);

        // Version CAS check (§4.2): reject stale expectedVersion immediately with BadVersion
        if (w.ExpectedVersion != _configVersion)
        {
            _casRejectedCount++;
            _lastActiveModuleId = "zk-leader-tree";
            return LogEvent(
                SimulationEventType.CasRejected,
                EventCategory.Faults,
                "zk-leader",
                w.ClientId,
                "zk-leader-tree",
                null,
                $"BadVersion: {client.Name} wrote with expectedVersion={w.ExpectedVersion} (current is v{_configVersion})",
                $"Compare-and-Set (CAS) protected /app/config from a lost update: {client.Name} assumed version {w.ExpectedVersion}, but version {_configVersion} (limit={_configLimit}) is already committed. {client.Name} must reread before retrying.",
                new Dictionary<string, string>
                {
                    ["path"] = "/app/config",
                    ["expectedVersion"] = w.ExpectedVersion.ToString(),
                    ["currentVersion"] = _configVersion.ToString(),
                    ["currentLimit"] = _configLimit.ToString(),
                    ["result"] = "BadVersion"
                });
        }

        var aliveFollowers = GetAliveFollowers();
        if (aliveFollowers.Count == 0)
        {
            _lastActiveModuleId = "zk-leader-proposer";
            return LogEvent(
                SimulationEventType.ZabProposed,
                EventCategory.Faults,
                "zk-leader",
                null,
                "zk-leader-proposer",
                null,
                $"Quorum lost (1/3) — /app/config CAS write blocked",
                $"With both Followers crashed, the Leader cannot reach majority quorum ({QuorumRequired} of 3) to commit the config update.",
                new Dictionary<string, string>
                {
                    ["path"] = "/app/config",
                    ["quorum"] = $"1 / {QuorumRequired} (BLOCKED)"
                });
        }

        var nextZxid = ++_zxidCounter;
        _replicatedZxid["zk-leader"] = nextZxid;
        foreach (var f in aliveFollowers)
        {
            SendMessage(MessageKind.ZabProposal, "zk-leader", f, $"Prop ({Epoch},{nextZxid})", 90);
        }

        var prop = new PendingZabOp(
            nextZxid,
            ZabOpKind.SetConfig,
            w.ClientId,
            "/app/config",
            0,
            NewConfigLimit: w.NewLimit,
            FromSessionExpiry: false);

        var evt = LogEvent(
            SimulationEventType.ZabProposed,
            EventCategory.Protocol,
            "zk-leader",
            aliveFollowers[0],
            "zk-leader-proposer",
            null,
            $"ZAB Proposal ({Epoch},{nextZxid}): setData /app/config → limit={w.NewLimit} (expected v{w.ExpectedVersion})",
            $"{client.Name} passed the version check (v{w.ExpectedVersion}) and the Leader proposed zxid ({Epoch},{nextZxid}) to update /app/config to limit={w.NewLimit}.",
            new Dictionary<string, string>
            {
                ["zxid"] = $"({Epoch},{nextZxid})",
                ["path"] = "/app/config",
                ["newLimit"] = w.NewLimit.ToString(),
                ["expectedVersion"] = w.ExpectedVersion.ToString()
            });

        EnqueueWork(_currentTimeMs + 95 + ConsumeArmedDelay(), new ZabAckWork(aliveFollowers[0], prop, evt.Id));
        _lastActiveModuleId = "zk-leader-proposer";
        return evt;
    }

    private EventRecord HandleProposeDeleteLock(ProposeDeleteLockWork w)
    {
        var aliveFollowers = GetAliveFollowers();
        if (aliveFollowers.Count == 0)
        {
            _lastActiveModuleId = "zk-leader-proposer";
            return LogEvent(
                SimulationEventType.ZabProposed,
                EventCategory.Faults,
                "zk-leader",
                null,
                "zk-leader-proposer",
                null,
                $"Quorum lost (1/3) — cannot commit delete of {w.SeqName}",
                $"Even releasing or cleaning up an ephemeral lock requires majority quorum ({QuorumRequired} of 3).",
                new Dictionary<string, string>
                {
                    ["znode"] = $"/locks/job/{w.SeqName}",
                    ["quorum"] = $"1 / {QuorumRequired}"
                });
        }

        var nextZxid = ++_zxidCounter;
        _replicatedZxid["zk-leader"] = nextZxid;
        foreach (var f in aliveFollowers)
        {
            SendMessage(MessageKind.ZabProposal, "zk-leader", f, $"Del {w.SeqName}", 90);
        }

        var prop = new PendingZabOp(
            nextZxid,
            ZabOpKind.DeleteLock,
            w.ClientId,
            w.SeqName,
            0,
            NewConfigLimit: null,
            FromSessionExpiry: w.FromSessionExpiry);

        var reason = w.FromSessionExpiry ? "Session expired" : $"{_clients[w.ClientId].Name} released lock";
        var evt = LogEvent(
            SimulationEventType.ZabProposed,
            EventCategory.Protocol,
            "zk-leader",
            aliveFollowers[0],
            "zk-leader-proposer",
            null,
            $"ZAB Proposal ({Epoch},{nextZxid}): delete /locks/job/{w.SeqName} ({reason})",
            $"The Leader proposed deleting ephemeral node /locks/job/{w.SeqName} because {reason}. Once quorum commits it, any direct predecessor Watch will fire.",
            new Dictionary<string, string>
            {
                ["zxid"] = $"({Epoch},{nextZxid})",
                ["znode"] = $"/locks/job/{w.SeqName}",
                ["reason"] = reason
            });

        EnqueueWork(_currentTimeMs + 95 + ConsumeArmedDelay(), new ZabAckWork(aliveFollowers[0], prop, evt.Id));
        _lastActiveModuleId = "zk-leader-proposer";
        return evt;
    }

    private EventRecord HandleZabAck(ZabAckWork w)
    {
        if (!_serverAlive[w.FollowerId])
        {
            // Try fallback follower if the first one crashed mid-flight
            var fallback = GetAliveFollowers().FirstOrDefault();
            if (fallback is null)
            {
                _lastActiveModuleId = $"{w.FollowerId}-log";
                return LogEvent(
                    SimulationEventType.WorkerTimedOut,
                    EventCategory.Faults,
                    w.FollowerId,
                    "zk-leader",
                    $"{w.FollowerId}-log",
                    w.CauseEventId,
                    $"{FormatServerName(w.FollowerId)} crashed before ACKing ({Epoch},{w.Op.Zxid}) — quorum lost",
                    "Without at least one healthy Follower ACK, the Leader cannot reach majority quorum (2 of 3) and must not commit the proposal.",
                    new Dictionary<string, string>
                    {
                        ["zxid"] = $"({Epoch},{w.Op.Zxid})",
                        ["quorum"] = $"1 / {QuorumRequired}"
                    });
            }
            w = w with { FollowerId = fallback };
        }

        _replicatedZxid[w.FollowerId] = w.Op.Zxid;
        // Also bring other healthy follower up to date on next commit
        SendMessage(MessageKind.ZabAck, w.FollowerId, "zk-leader", $"ACK ({Epoch},{w.Op.Zxid})", 85);

        var evt = LogEvent(
            SimulationEventType.ZabAcked,
            EventCategory.Protocol,
            w.FollowerId,
            "zk-leader",
            $"{w.FollowerId}-log",
            w.CauseEventId,
            $"{FormatServerName(w.FollowerId)} persisted ({Epoch},{w.Op.Zxid}) & sent ACK (Quorum 2/3 reached)",
            $"Leader's own durable log (1 vote) + {FormatServerName(w.FollowerId)}'s ACK (1 vote) reaches majority quorum ({QuorumRequired} of 3 voting servers).",
            new Dictionary<string, string>
            {
                ["zxid"] = $"({Epoch},{w.Op.Zxid})",
                ["votes"] = $"2 / 3 (Quorum >= {QuorumRequired})"
            });

        EnqueueWork(_currentTimeMs + 90, new ZabCommitWork(w.Op, evt.Id));
        _lastActiveModuleId = $"{w.FollowerId}-log";
        return evt;
    }

    private EventRecord HandleZabCommit(ZabCommitWork w)
    {
        var aliveFollowers = GetAliveFollowers();
        foreach (var f in aliveFollowers)
        {
            _replicatedZxid[f] = w.Op.Zxid;
            SendMessage(MessageKind.ZabCommit, "zk-leader", f, $"Commit ({Epoch},{w.Op.Zxid})", 85);
        }

        _lastActiveModuleId = "zk-leader-tree";

        switch (w.Op.Kind)
        {
            case ZabOpKind.CreateLock:
            {
                var entry = new LockEntry(w.Op.TargetName, w.Op.ClientId, w.Op.FencingToken);
                _lockQueue.Add(entry);
                var client = _clients[w.Op.ClientId];
                client.OwnedZnode = w.Op.TargetName;
                client.LastToken = w.Op.FencingToken;

                var isHead = _lockQueue[0].SeqName == entry.SeqName;
                if (isHead)
                {
                    client.HoldsLock = true;
                    client.WatchingZnode = null;
                    return LogEvent(
                        SimulationEventType.LockAcquired,
                        EventCategory.Protocol,
                        "zk-leader",
                        w.Op.ClientId,
                        "zk-leader-tree",
                        w.CauseEventId,
                        $"Commit ({Epoch},{w.Op.Zxid}): {client.Name} acquired lock {entry.SeqName} (Token {entry.FencingToken})",
                        $"ZAB committed /locks/job/{entry.SeqName}. Because {entry.SeqName} is the smallest sequential node in /locks/job, {client.Name} immediately owns the lock with Fencing Token {entry.FencingToken}.",
                        new Dictionary<string, string>
                        {
                            ["zxid"] = $"({Epoch},{w.Op.Zxid})",
                            ["znode"] = $"/locks/job/{entry.SeqName}",
                            ["fencingToken"] = entry.FencingToken.ToString(),
                            ["queuePosition"] = "1 (HEAD)"
                        });
                }
                else
                {
                    client.HoldsLock = false;
                    var predecessor = _lockQueue[_lockQueue.Count - 2];
                    var commitEvt = LogEvent(
                        SimulationEventType.ZabCommitted,
                        EventCategory.Protocol,
                        "zk-leader",
                        w.Op.ClientId,
                        "zk-leader-tree",
                        w.CauseEventId,
                        $"Commit ({Epoch},{w.Op.Zxid}): created /locks/job/{entry.SeqName} (queued behind {predecessor.SeqName})",
                        $"ZAB committed /locks/job/{entry.SeqName}. {client.Name} calls getChildren, sees {predecessor.SeqName} ahead, and will register a one-shot Watch on its immediate predecessor only.",
                        new Dictionary<string, string>
                        {
                            ["zxid"] = $"({Epoch},{w.Op.Zxid})",
                            ["znode"] = $"/locks/job/{entry.SeqName}",
                            ["predecessor"] = predecessor.SeqName
                        });
                    EnqueueWork(_currentTimeMs + 110, new RegisterWatchWork(w.Op.ClientId, predecessor.SeqName, commitEvt.Id));
                    return commitEvt;
                }
            }

            case ZabOpKind.SetConfig:
            {
                _configLimit = w.Op.NewConfigLimit!.Value;
                _configVersion++;
                return LogEvent(
                    SimulationEventType.ZnodeUpdated,
                    EventCategory.Protocol,
                    "zk-leader",
                    w.Op.ClientId,
                    "zk-leader-tree",
                    w.CauseEventId,
                    $"Commit ({Epoch},{w.Op.Zxid}): /app/config → limit={_configLimit}, version=v{_configVersion}",
                    $"ZAB committed {_clients[w.Op.ClientId].Name}'s CAS update. /app/config is now version v{_configVersion}; any racing client still holding v{_configVersion - 1} will receive BadVersion.",
                    new Dictionary<string, string>
                    {
                        ["zxid"] = $"({Epoch},{w.Op.Zxid})",
                        ["path"] = "/app/config",
                        ["limit"] = _configLimit.ToString(),
                        ["version"] = $"v{_configVersion}"
                    });
            }

            case ZabOpKind.DeleteLock:
            {
                _lockQueue.RemoveAll(e => e.SeqName == w.Op.TargetName);
                var prevClient = _clients[w.Op.ClientId];
                if (prevClient.OwnedZnode == w.Op.TargetName)
                {
                    prevClient.OwnedZnode = null;
                    prevClient.HoldsLock = false;
                }

                var commitEvt = LogEvent(
                    SimulationEventType.ZabCommitted,
                    EventCategory.Protocol,
                    "zk-leader",
                    aliveFollowers.FirstOrDefault(),
                    "zk-leader-tree",
                    w.CauseEventId,
                    $"Commit ({Epoch},{w.Op.Zxid}): deleted ephemeral /locks/job/{w.Op.TargetName}",
                    $"Ephemeral node /locks/job/{w.Op.TargetName} was removed from the Znode tree.",
                    new Dictionary<string, string>
                    {
                        ["zxid"] = $"({Epoch},{w.Op.Zxid})",
                        ["deletedZnode"] = $"/locks/job/{w.Op.TargetName}",
                        ["remainingQueue"] = _lockQueue.Count == 0 ? "empty" : string.Join(", ", _lockQueue.Select(e => e.SeqName))
                    });

                // Check one-shot predecessor watch
                if (_oneShotWatches.TryGetValue(w.Op.TargetName, out var watcherId))
                {
                    EnqueueWork(_currentTimeMs + 95, new FireWatchWork(w.Op.TargetName, watcherId, commitEvt.Id));
                }

                return commitEvt;
            }

            default:
                throw new InvalidOperationException();
        }
    }

    private EventRecord HandleRegisterWatch(RegisterWatchWork w)
    {
        var client = _clients[w.ClientId];
        var gw = _serverAlive["zk-f1"] ? "zk-f1" : (_serverAlive["zk-f2"] ? "zk-f2" : "zk-leader");
        _oneShotWatches[w.WatchedZnode] = w.ClientId;
        client.WatchingZnode = w.WatchedZnode;
        SendMessage(MessageKind.ClientRequest, w.ClientId, gw, $"watch {w.WatchedZnode}", 80);

        _lastActiveModuleId = "zk-leader-watches";
        return LogEvent(
            SimulationEventType.WatchRegistered,
            EventCategory.Protocol,
            w.ClientId,
            gw,
            "zk-leader-watches",
            w.CauseEventId,
            $"{client.Name} registered one-shot Watch on predecessor {w.WatchedZnode}",
            $"Instead of every waiter watching the head (which causes a Thundering Herd), {client.Name} watches only its immediate predecessor {w.WatchedZnode}. Standard watches trigger once and are consumed.",
            new Dictionary<string, string>
            {
                ["watcher"] = client.Name,
                ["targetZnode"] = $"/locks/job/{w.WatchedZnode}",
                ["mode"] = "One-Shot Predecessor Watch"
            });
    }

    private EventRecord HandleFireWatch(FireWatchWork w)
    {
        // Consume one-shot watch (§6)
        _oneShotWatches.Remove(w.DeletedZnode);
        _watchesTriggeredCount++;
        var client = _clients[w.WatcherClientId];
        client.WatchingZnode = null;

        var gw = _serverAlive["zk-f1"] ? "zk-f1" : (_serverAlive["zk-f2"] ? "zk-f2" : "zk-leader");
        SendMessage(MessageKind.WatchNotify, gw, w.WatcherClientId, $"NodeDeleted {w.DeletedZnode}", 95);

        var evt = LogEvent(
            SimulationEventType.WatchTriggered,
            EventCategory.Protocol,
            gw,
            w.WatcherClientId,
            "zk-leader-watches",
            w.CauseEventId,
            $"One-shot Watch fired → {client.Name}: NodeDeleted ({w.DeletedZnode})",
            $"Only {client.Name} was woken up (avoiding a Thundering Herd). The one-shot watch is now consumed; {client.Name} must re-read getChildren(/locks/job) to confirm it is the new queue minimum.",
            new Dictionary<string, string>
            {
                ["notifiedClient"] = client.Name,
                ["deletedZnode"] = $"/locks/job/{w.DeletedZnode}",
                ["watchConsumed"] = "true (one-shot)"
            });

        EnqueueWork(_currentTimeMs + 115, new AcquireAfterWatchWork(w.WatcherClientId, evt.Id));
        _lastActiveModuleId = $"{w.WatcherClientId}-lock";
        return evt;
    }

    private EventRecord HandleAcquireAfterWatch(AcquireAfterWatchWork w)
    {
        var client = _clients[w.ClientId];
        if (_lockQueue.Count > 0 && _lockQueue[0].ClientId == w.ClientId)
        {
            var entry = _lockQueue[0];
            client.HoldsLock = true;
            client.LastToken = entry.FencingToken;
            _lastActiveModuleId = $"{w.ClientId}-lock";

            return LogEvent(
                SimulationEventType.LockAcquired,
                EventCategory.Protocol,
                w.ClientId,
                "zk-leader",
                $"{w.ClientId}-lock",
                w.CauseEventId,
                $"{client.Name} rechecked getChildren → acquired lock {entry.SeqName} (Token {entry.FencingToken})",
                $"After waking from the predecessor watch, {client.Name} verified {entry.SeqName} is now the lowest sequential node and took ownership with Fencing Token {entry.FencingToken}.",
                new Dictionary<string, string>
                {
                    ["newOwner"] = client.Name,
                    ["znode"] = $"/locks/job/{entry.SeqName}",
                    ["fencingToken"] = entry.FencingToken.ToString()
                });
        }

        _lastActiveModuleId = $"{w.ClientId}-lock";
        return LogEvent(
            SimulationEventType.WatchRegistered,
            EventCategory.Protocol,
            w.ClientId,
            "zk-leader",
            $"{w.ClientId}-lock",
            w.CauseEventId,
            $"{client.Name} rechecked queue — no active lock entry to acquire",
            "Checking getChildren after a watch callback ensures clients never blindly assume ownership.",
            new Dictionary<string, string> { ["client"] = client.Name });
    }

    private EventRecord HandleSendStorageWrite(SendStorageWriteWork w)
    {
        var client = _clients[w.ClientId];
        var token = w.ExplicitToken ?? client.LastToken;
        var isStale = w.ExplicitToken.HasValue && w.ExplicitToken.Value < _maxAcceptedToken;
        var latency = 125 + ConsumeArmedDelay();
        SendMessage(
            MessageKind.StorageWrite,
            w.ClientId,
            "zk-storage",
            $"Write T={token}",
            latency,
            isDelayed: isStale);

        var evt = LogEvent(
            SimulationEventType.MessageSent,
            EventCategory.Network,
            w.ClientId,
            "zk-storage",
            $"{w.ClientId}-writer",
            null,
            $"{client.Name} sent external write '{w.OpLabel}' carrying Fencing Token {token}",
            isStale
                ? $"{client.Name} woke up from a long pause after its ZooKeeper session expired and sent a delayed write carrying old Token {token}."
                : $"{client.Name} attached its ZooKeeper Fencing Token {token} to the external storage write so storage can verify ownership atomically.",
            new Dictionary<string, string>
            {
                ["client"] = client.Name,
                ["fencingToken"] = token.ToString(),
                ["operation"] = w.OpLabel
            });

        EnqueueWork(_currentTimeMs + latency, new DeliverStorageWriteWork(w.ClientId, token, w.OpLabel, evt.Id));
        _lastActiveModuleId = $"{w.ClientId}-writer";
        return evt;
    }

    private EventRecord HandleDeliverStorageWrite(DeliverStorageWriteWork w)
    {
        var client = _clients[w.ClientId];
        _lastActiveModuleId = "zk-storage-fence";

        // Exact §8.4 atomic fencing guard: if token < greatest_accepted_token -> reject stale owner
        if (w.Token < _maxAcceptedToken)
        {
            _storageRejectedCount++;
            return LogEvent(
                SimulationEventType.FencingRejected,
                EventCategory.Faults,
                "zk-storage",
                w.ClientId,
                "zk-storage-fence",
                w.CauseEventId,
                $"Fencing rejected stale write from {client.Name}: Token {w.Token} < maxAcceptedToken {_maxAcceptedToken}",
                $"External Storage enforced monotonic Fencing Tokens: because Token {_maxAcceptedToken} was already accepted from the newer lock holder, {client.Name}'s delayed write (Token {w.Token}) was safely rejected without corrupting data.",
                new Dictionary<string, string>
                {
                    ["rejectedToken"] = w.Token.ToString(),
                    ["greatestAcceptedToken"] = _maxAcceptedToken.ToString(),
                    ["staleClient"] = client.Name,
                    ["storedValue"] = _storageValue
                });
        }

        _maxAcceptedToken = w.Token;
        _storageValue = $"{w.OpLabel}@T{w.Token}";
        _storageAcceptedCount++;

        return LogEvent(
            SimulationEventType.StorageWriteAccepted,
            EventCategory.Protocol,
            "zk-storage",
            w.ClientId,
            "zk-storage-fence",
            w.CauseEventId,
            $"Ext. Storage accepted '{w.OpLabel}' (Token {w.Token} → maxAcceptedToken = {_maxAcceptedToken})",
            $"Token {w.Token} is >= the previous highest token, so External Storage atomically raised greatest_accepted_token to {_maxAcceptedToken} and applied '{w.OpLabel}'.",
            new Dictionary<string, string>
            {
                ["acceptedToken"] = w.Token.ToString(),
                ["greatestAcceptedToken"] = _maxAcceptedToken.ToString(),
                ["storedValue"] = _storageValue
            });
    }

    private EventRecord HandleExpireHolderAndFence()
    {
        if (_lockQueue.Count < 2)
        {
            return LogEvent(
                SimulationEventType.SessionExpired,
                EventCategory.Faults,
                "zk-leader",
                null,
                "zk-leader-sessions",
                null,
                "Need at least 2 queued clients to demonstrate Session Expiry + Fencing handoff",
                "Press Reset or Release / Acquire first so one client holds the lock and another waits behind it.",
                new Dictionary<string, string>());
        }

        var oldHolder = _lockQueue[0];
        var nextHolder = _lockQueue[1];
        var oldClient = _clients[oldHolder.ClientId];
        oldClient.SessionActive = false;
        oldClient.HoldsLock = false;

        var expEvt = LogEvent(
            SimulationEventType.SessionExpired,
            EventCategory.Faults,
            "zk-leader",
            oldHolder.ClientId,
            "zk-leader-sessions",
            null,
            $"Session {oldClient.SessionId} ({oldClient.Name}) expired — deleting ephemeral {oldHolder.SeqName} (Token {oldHolder.FencingToken})",
            $"{oldClient.Name} lost contact with ZooKeeper past the session timeout. The ensemble expires {oldClient.SessionId} and removes ephemeral {oldHolder.SeqName}, waking {_clients[nextHolder.ClientId].Name} (Token {nextHolder.FencingToken}).",
            new Dictionary<string, string>
            {
                ["expiredSession"] = oldClient.SessionId,
                ["expiredClient"] = oldClient.Name,
                ["deletedZnode"] = $"/locks/job/{oldHolder.SeqName}",
                ["oldToken"] = oldHolder.FencingToken.ToString(),
                ["nextToken"] = nextHolder.FencingToken.ToString()
            });

        // 1) ZAB deletes old ephemeral lock -> fires one-shot Watch -> nextHolder acquires lock
        EnqueueWork(_currentTimeMs + 40, new ProposeDeleteLockWork(oldHolder.ClientId, oldHolder.SeqName, FromSessionExpiry: true));
        // 2) New holder writes with higher Fencing Token (e.g. 42)
        EnqueueWork(_currentTimeMs + 560, new SendStorageWriteWork(nextHolder.ClientId, ExplicitToken: nextHolder.FencingToken, OpLabel: "write-B"));
        // 3) Paused old holder wakes up and sends delayed stale write with old Token (e.g. 41) -> REJECTED!
        EnqueueWork(_currentTimeMs + 820, new SendStorageWriteWork(oldHolder.ClientId, ExplicitToken: oldHolder.FencingToken, OpLabel: "stale-write-A"));

        _lastActiveModuleId = "zk-leader-sessions";
        return expEvt;
    }

    private EventRecord HandleSetFollowerHealth(SetFollowerHealthWork w)
    {
        _serverAlive[w.FollowerId] = w.Alive;
        var healthyCount = 1 + GetAliveFollowers().Count; // Leader + healthy followers
        _lastActiveModuleId = $"{w.FollowerId}-log";

        if (!w.Alive)
        {
            return LogEvent(
                SimulationEventType.WorkerCrashed,
                EventCategory.Faults,
                w.FollowerId,
                null,
                $"{w.FollowerId}-log",
                null,
                $"{FormatServerName(w.FollowerId)} crashed ({healthyCount}/3 voting servers alive — Quorum {(healthyCount >= QuorumRequired ? "OK" : "LOST")})",
                healthyCount >= QuorumRequired
                    ? $"2 of 3 voting servers remain healthy, so ZAB still reaches majority quorum ({QuorumRequired}) and commits writes."
                    : $"Only 1 of 3 voting servers remains alive (< quorum {QuorumRequired}). ZooKeeper safely blocks new writes until a Follower recovers.",
                new Dictionary<string, string>
                {
                    ["server"] = FormatServerName(w.FollowerId),
                    ["votingAlive"] = $"{healthyCount} / 3",
                    ["quorumStatus"] = healthyCount >= QuorumRequired ? "Maintained" : "Lost"
                });
        }

        _replicatedZxid[w.FollowerId] = _zxidCounter;
        return LogEvent(
            SimulationEventType.WorkerRecovered,
            EventCategory.Faults,
            w.FollowerId,
            "zk-leader",
            $"{w.FollowerId}-log",
            null,
            $"{FormatServerName(w.FollowerId)} recovered & synced up to zxid ({Epoch},{_zxidCounter}) ({healthyCount}/3 alive)",
            $"{FormatServerName(w.FollowerId)} rejoined the ZooKeeper ensemble and caught up to the Leader's committed zxid prefix.",
            new Dictionary<string, string>
            {
                ["server"] = FormatServerName(w.FollowerId),
                ["syncedZxid"] = $"({Epoch},{_zxidCounter})",
                ["votingAlive"] = $"{healthyCount} / 3"
            });
    }

    private List<string> GetAliveFollowers()
    {
        var list = new List<string>(2);
        if (_serverAlive["zk-f1"]) list.Add("zk-f1");
        if (_serverAlive["zk-f2"]) list.Add("zk-f2");
        return list;
    }

    private int ConsumeArmedDelay()
    {
        if (_armedDelayMs <= 0) return 0;
        var d = _armedDelayMs;
        _armedDelayMs = 0;
        return d;
    }

    private void SendMessage(MessageKind kind, string src, string dst, string label, int latencyMs, bool isDelayed = false)
    {
        var id = $"zk-msg-{++_nextMessageNum}";
        _messagesSent++;
        _inFlightMessages[id] = new MessageEntity(id, kind, src, dst, _currentTimeMs, _currentTimeMs + latencyMs, label, isDelayed);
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
            $"zk-evt-{seq:0000}",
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
        var healthyVoting = 1 + GetAliveFollowers().Count;
        var quorumOk = healthyVoting >= QuorumRequired;

        var lockLines = _lockQueue.Count == 0
            ? new List<string> { "/locks/job is empty" }
            : _lockQueue.Select((e, i) => $"{(i == 0 ? "🔒" : "◷")} {e.SeqName} ({_clients[e.ClientId].Name}, Token {e.FencingToken})").ToList();

        var watchLines = _oneShotWatches.Count == 0
            ? new List<string> { "No active one-shot watches" }
            : _oneShotWatches.Select(kv => $"👁 {_clients[kv.Value].Name} watches {kv.Key}").ToList();

        var leaderNode = new NodeState(
            Id: "zk-leader",
            Name: "ZK Leader",
            Role: NodeRole.ZooKeeperNode,
            Health: quorumOk ? NodeHealthStatus.Healthy : NodeHealthStatus.Suspected,
            Capacity: 3,
            ActiveTaskCount: _lockQueue.Count,
            StatusSummary: $"LEADER · zxid ({Epoch},{_zxidCounter}) · Q {healthyVoting}/3",
            PlainDescription: "Active ZAB Leader (Epoch 7). Orders every write with a monotonic zxid, checks /app/config version CAS, tracks Sessions, and commits only when majority quorum (2 of 3) acknowledges.",
            GridX: 3.4,
            GridY: -1.6,
            Modules:
            [
                new ModuleState(
                    "zk-leader-proposer", "zk-leader", "ZAB Proposer", "Quorum Broadcast",
                    "Assigns monotonic zxid (epoch, counter) to each write and broadcasts Proposals to Followers. Commits only after reaching majority quorum (2 of 3).",
                    quorumOk ? (_lastActiveModuleId == "zk-leader-proposer" ? ModuleStatus.Processing : ModuleStatus.Healthy) : ModuleStatus.Suspected,
                    0.0, 0.0,
                    [$"Epoch {Epoch} · Last zxid ({Epoch},{_zxidCounter})", $"Voting alive: {healthyVoting}/3 (Quorum >= {QuorumRequired})"],
                    new Dictionary<string, string>
                    {
                        ["Epoch"] = Epoch.ToString(),
                        ["Latest zxid"] = $"({Epoch},{_zxidCounter})",
                        ["Quorum"] = $"{healthyVoting} / 3 (need {QuorumRequired})"
                    }),
                new ModuleState(
                    "zk-leader-tree", "zk-leader", "Znode Data Tree", "Config & Lock Queue",
                    "Stores persistent /app/config (with CAS version) and ephemeral sequential /locks/job/x-NNN entries.",
                    _lastActiveModuleId == "zk-leader-tree" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    2.8, 0.0,
                    [$"/app/config: limit={_configLimit} (v{_configVersion})", ..lockLines],
                    new Dictionary<string, string>
                    {
                        ["/app/config"] = $"limit={_configLimit} (v{_configVersion})",
                        ["CAS BadVersion"] = _casRejectedCount.ToString(),
                        ["Lock Queue Size"] = _lockQueue.Count.ToString()
                    }),
                new ModuleState(
                    "zk-leader-sessions", "zk-leader", "Session Tracker", "Ephemeral Lifecycle",
                    "Tracks client sessions (S1, S2). If a session times out, the ensemble deletes its ephemeral znodes via ZAB.",
                    _lastActiveModuleId == "zk-leader-sessions" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 2.8,
                    _clients.Values.Select(c => $"{c.SessionId} ({c.Name}): {(c.SessionActive ? "Connected" : "Expired")}").ToList(),
                    new Dictionary<string, string>
                    {
                        ["Active Sessions"] = _clients.Values.Count(c => c.SessionActive).ToString(),
                        ["Next Fencing Token"] = (_nextFencingToken + 1).ToString()
                    }),
                new ModuleState(
                    "zk-leader-watches", "zk-leader", "Watch Registry", "One-Shot Triggers",
                    "Holds one-shot predecessor watches so releasing a lock wakes only the next client in line (no Thundering Herd).",
                    _lastActiveModuleId == "zk-leader-watches" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    2.8, 2.8,
                    watchLines,
                    new Dictionary<string, string>
                    {
                        ["Active Watches"] = _oneShotWatches.Count.ToString(),
                        ["Watches Triggered"] = _watchesTriggeredCount.ToString()
                    })
            ],
            InternalLinks:
            [
                new ModuleLink("zk-l-1", "zk-leader-proposer", "zk-leader-tree", "Commit zxid"),
                new ModuleLink("zk-l-2", "zk-leader-sessions", "zk-leader-proposer", "Expire Ephemeral", IsDashed: true),
                new ModuleLink("zk-l-3", "zk-leader-tree", "zk-leader-watches", "NodeDeleted", IsDashed: true)
            ],
            InboxItems: [],
            OutboxItems: []);

        var f1Node = BuildFollowerNode("zk-f1", "Follower F1", 0.6, 0.0);
        var f2Node = BuildFollowerNode("zk-f2", "Follower F2", 3.2, 1.6);

        var c1Node = BuildClientNode(_clients["zk-c1"], -1.6, -3.0);
        var c2Node = BuildClientNode(_clients["zk-c2"], -0.8, 2.9);

        var storageNode = new NodeState(
            Id: "zk-storage",
            Name: "Ext. Storage",
            Role: NodeRole.StorageNode,
            Health: _storageRejectedCount > 0 && _lastActiveModuleId == "zk-storage-fence"
                ? NodeHealthStatus.Processing
                : NodeHealthStatus.Healthy,
            Capacity: 1,
            ActiveTaskCount: _storageAcceptedCount,
            StatusSummary: $"MaxToken {_maxAcceptedToken} · {_storageValue}",
            PlainDescription: "External database protected by monotonic Fencing Tokens (§8.4). Even if an expired client still reaches storage over the network, any write with token < greatest_accepted_token is atomically rejected.",
            GridX: -4.2,
            GridY: -0.8,
            Modules:
            [
                new ModuleState(
                    "zk-storage-fence", "zk-storage", "Fencing Guard", "Monotonic Token Gate",
                    "Checks 'if token < greatest_accepted_token: reject stale owner' atomically on every incoming write.",
                    _lastActiveModuleId == "zk-storage-fence" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    [$"greatest_accepted_token = {_maxAcceptedToken}", $"Stale writes blocked = {_storageRejectedCount}"],
                    new Dictionary<string, string>
                    {
                        ["Max Accepted Token"] = _maxAcceptedToken.ToString(),
                        ["Stale Writes Rejected"] = _storageRejectedCount.ToString()
                    }),
                new ModuleState(
                    "zk-storage-data", "zk-storage", "Atomic Store", "Protected Resource",
                    "Stores the latest accepted write value from the valid lock holder.",
                    ModuleStatus.Healthy,
                    2.8, 0.0,
                    [$"Current value: {_storageValue}", $"Accepted writes: {_storageAcceptedCount}"],
                    new Dictionary<string, string>
                    {
                        ["Stored Value"] = _storageValue,
                        ["Accepted Writes"] = _storageAcceptedCount.ToString()
                    })
            ],
            InternalLinks:
            [
                new ModuleLink("zk-st-1", "zk-storage-fence", "zk-storage-data", "Token OK → Apply")
            ],
            InboxItems: [],
            OutboxItems: []);

        var nodes = new List<NodeState> { c1Node, c2Node, f1Node, leaderNode, f2Node, storageNode };

        var links = new List<LinkState>
        {
            new("zk-link-c1-f1", "zk-c1", "zk-f1", 80, "Session S1"),
            new("zk-link-c2-f1", "zk-c2", "zk-f1", 80, "Session S2"),
            new("zk-link-f1-leader", "zk-f1", "zk-leader", 90, "ZAB Sync"),
            new("zk-link-leader-f2", "zk-leader", "zk-f2", 90, "ZAB Sync"),
            new("zk-link-c1-storage", "zk-c1", "zk-storage", 125, "Fenced Write"),
            new("zk-link-c2-storage", "zk-c2", "zk-storage", 125, "Fenced Write")
        };

        var activeMsgs = _inFlightMessages.Values
            .Select(m => new MessageState(
                m.Id, m.Kind, m.SourceNodeId, m.TargetNodeId,
                TaskId: null, AttemptId: null,
                m.SentAtMs, m.DeliverAtMs,
                MessageDeliveryStatus.InFlight,
                m.Label,
                m.IsDelayed))
            .ToList();

        _snapshot = new SimulationState(
            ScenarioIdValue,
            "Ch 03 · ZooKeeper (ZAB, Watches & Fencing)",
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
                QueueDepth: _lockQueue.Count,
                PendingTasks: _oneShotWatches.Count,
                RunningTasks: _lockQueue.Count > 0 ? 1 : 0,
                CompletedTasks: _storageAcceptedCount,
                DispatchedTasks: _zxidCounter - 40,
                RetryCount: _casRejectedCount,
                MessagesSent: _messagesSent,
                MessagesDropped: 0,
                StaleResultsIgnored: _storageRejectedCount,
                LastJobDurationMs: null,
                ArmedDelayCount: _armedDelayMs > 0 ? 1 : 0,
                ArmedDropCount: 0));
    }

    private NodeState BuildFollowerNode(string id, string name, double gx, double gy)
    {
        var alive = _serverAlive[id];
        var zx = _replicatedZxid[id];
        return new NodeState(
            Id: id,
            Name: name,
            Role: NodeRole.ZooKeeperNode,
            Health: alive ? NodeHealthStatus.Healthy : NodeHealthStatus.Failed,
            Capacity: 1,
            ActiveTaskCount: alive ? 1 : 0,
            StatusSummary: alive ? $"Follower · zxid ({Epoch},{zx})" : "CRASHED",
            PlainDescription: $"{name} is a voting ZooKeeper Follower. It serves fast local reads, forwards client writes to the Leader, persists ZAB proposals, and replies with ACKs toward majority quorum (2 of 3).",
            GridX: gx,
            GridY: gy,
            Modules:
            [
                new ModuleState(
                    $"{id}-gw", id, "Client Gateway", "Reads & Forwarding",
                    "Handles client sessions, serves local reads directly, and forwards writes to the ZK Leader.",
                    alive ? ModuleStatus.Healthy : ModuleStatus.Failed,
                    0.0, 0.0,
                    [alive ? "Accepting client RPCs" : "Offline — clients must reconnect"],
                    new Dictionary<string, string> { ["Status"] = alive ? "Online" : "Crashed" }),
                new ModuleState(
                    $"{id}-log", id, "ZAB Follower Log", "Durable Proposal ACK",
                    "Writes ZAB proposals to durable log before sending ACK to Leader, then applies commits in exact zxid order.",
                    !alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{id}-log" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    2.8, 0.0,
                    [$"Applied up to zxid ({Epoch},{zx})", $"/app/config = limit {_configLimit} (v{_configVersion})"],
                    new Dictionary<string, string>
                    {
                        ["Applied zxid"] = $"({Epoch},{zx})",
                        ["Config Version"] = $"v{_configVersion}"
                    })
            ],
            InternalLinks:
            [
                new ModuleLink($"{id}-l1", $"{id}-gw", $"{id}-log", "Forward / Apply")
            ],
            InboxItems: [],
            OutboxItems: []);
    }

    private NodeState BuildClientNode(ClientSessionState c, double gx, double gy)
    {
        var summary = !c.SessionActive
            ? $"{c.SessionId} Expired · Old T{c.LastToken}"
            : c.HoldsLock
                ? $"Holds {c.OwnedZnode} · T{c.LastToken}"
                : c.WatchingZnode is not null
                    ? $"Watch {c.WatchingZnode} · T{c.LastToken}"
                    : $"{c.SessionId} Connected";

        var health = !c.SessionActive
            ? NodeHealthStatus.Suspected
            : c.HoldsLock
                ? NodeHealthStatus.Processing
                : NodeHealthStatus.Healthy;

        return new NodeState(
            Id: c.Id,
            Name: c.Name,
            Role: NodeRole.Client,
            Health: health,
            Capacity: 1,
            ActiveTaskCount: c.HoldsLock ? 1 : 0,
            StatusSummary: summary,
            PlainDescription: $"{c.Name} maintains ZooKeeper session {c.SessionId}, runs the ephemeral sequential lock recipe (watching only its immediate predecessor), and sends fenced writes to External Storage.",
            GridX: gx,
            GridY: gy,
            Modules:
            [
                new ModuleState(
                    $"{c.Id}-lock", c.Id, "Lock Recipe Loop", "Sequential + Watch",
                    "Creates ephemeral sequential /locks/job/x-NNN, checks getChildren, and watches only the immediate predecessor.",
                    !c.SessionActive ? ModuleStatus.Suspected : (c.HoldsLock ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 0.0,
                    [
                        $"Session {c.SessionId}: {(c.SessionActive ? "Active" : "Expired")}",
                        c.OwnedZnode is not null ? $"Znode: /locks/job/{c.OwnedZnode}" : "No lock znode held",
                        c.WatchingZnode is not null ? $"One-shot watch on {c.WatchingZnode}" : "No active watch"
                    ],
                    new Dictionary<string, string>
                    {
                        ["Session"] = $"{c.SessionId} ({(c.SessionActive ? "Active" : "Expired")})",
                        ["Lock Owner"] = c.HoldsLock ? "Yes" : "No",
                        ["Last Token"] = c.LastToken > 0 ? c.LastToken.ToString() : "None"
                    }),
                new ModuleState(
                    $"{c.Id}-writer", c.Id, "Storage Writer", "Fenced External Write",
                    "Sends operations tagged with the client's Fencing Token to External Storage.",
                    _lastActiveModuleId == $"{c.Id}-writer" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    2.8, 0.0,
                    [c.LastToken > 0 ? $"Carries Fencing Token {c.LastToken}" : "Awaiting lock token"],
                    new Dictionary<string, string> { ["Fencing Token"] = c.LastToken > 0 ? c.LastToken.ToString() : "None" })
            ],
            InternalLinks:
            [
                new ModuleLink($"{c.Id}-l1", $"{c.Id}-lock", $"{c.Id}-writer", "Pass Token")
            ],
            InboxItems: [],
            OutboxItems: []);
    }

    private static string FormatServerName(string id) => id switch
    {
        "zk-leader" => "ZK Leader",
        "zk-f1" => "Follower F1",
        "zk-f2" => "Follower F2",
        _ => id
    };

    private sealed record LockEntry(string SeqName, string ClientId, int FencingToken);

    private sealed class ClientSessionState(string id, string name, string sessionId, bool sessionActive)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string SessionId { get; } = sessionId;
        public bool SessionActive { get; set; } = sessionActive;
        public string? OwnedZnode { get; set; }
        public string? WatchingZnode { get; set; }
        public bool HoldsLock { get; set; }
        public int LastToken { get; set; }
    }

    private enum ZabOpKind
    {
        CreateLock,
        SetConfig,
        DeleteLock
    }

    private sealed record PendingZabOp(
        int Zxid,
        ZabOpKind Kind,
        string ClientId,
        string TargetName,
        int FencingToken,
        int? NewConfigLimit,
        bool FromSessionExpiry);

    private sealed record MessageEntity(
        string Id,
        MessageKind Kind,
        string SourceNodeId,
        string TargetNodeId,
        long SentAtMs,
        long DeliverAtMs,
        string Label,
        bool IsDelayed);

    private abstract record ScheduledWork
    {
        public long ScheduledTimeMs { get; init; }
    }

    private sealed record ProposeCreateLockWork(string ClientId) : ScheduledWork;
    private sealed record ProposeConfigCasWork(string ClientId, int NewLimit, int ExpectedVersion) : ScheduledWork;
    private sealed record ProposeDeleteLockWork(string ClientId, string SeqName, bool FromSessionExpiry) : ScheduledWork;
    private sealed record ZabAckWork(string FollowerId, PendingZabOp Op, string CauseEventId) : ScheduledWork;
    private sealed record ZabCommitWork(PendingZabOp Op, string CauseEventId) : ScheduledWork;
    private sealed record RegisterWatchWork(string ClientId, string WatchedZnode, string CauseEventId) : ScheduledWork;
    private sealed record FireWatchWork(string DeletedZnode, string WatcherClientId, string CauseEventId) : ScheduledWork;
    private sealed record AcquireAfterWatchWork(string ClientId, string CauseEventId) : ScheduledWork;
    private sealed record SendStorageWriteWork(string ClientId, int? ExplicitToken, string OpLabel) : ScheduledWork;
    private sealed record DeliverStorageWriteWork(string ClientId, int Token, string OpLabel, string CauseEventId) : ScheduledWork;
    private sealed record ExpireHolderAndFenceWork : ScheduledWork;
    private sealed record SetFollowerHealthWork(string FollowerId, bool Alive) : ScheduledWork;
}
