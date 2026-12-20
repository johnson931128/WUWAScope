using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Chapter 08 — Pure C# deterministic discrete-event simulation engine for Apache Kafka:
/// Keyed Partition Total Ordering (hash(key) % 2: Alice -> P0, Bob -> P1),
/// In-Sync Replicas (ISR), acks=all + min.insync.replicas=2 guard vs acks=1,
/// Partition Leader Failover, and Consumer Group Exclusive Offsets via sendfile() Zero-Copy.
/// Follows Distributed-System notes/08-kafka-stream-processing.md §2–§4 (P217–P230).
/// </summary>
public sealed class KafkaStreamingEngine : ISimulationEngine
{
    public const string ScenarioIdValue = "kafka-streaming-isr";
    public const int MinInSyncReplicas = 2;

    private readonly int _seed;
    private PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)> _queue = null!;
    private long _currentTimeMs;
    private long _nextQueueSeq;
    private long _nextEventSeq;
    private int _nextMessageNum;
    private int _aliceSeq;
    private int _bobSeq;

    // Durability setting: true => acks=all (requires ISR >= min.insync.replicas=2); false => acks=1 (leader only)
    private bool _acksAll = true;

    // 3 Brokers (kf-b1, kf-b2, kf-b3)
    private readonly Dictionary<string, bool> _brokerAlive = new();
    private string _p0LeaderId = "kf-b1";
    private string _p1LeaderId = "kf-b2";

    // Partition logs (offset -> record) & High Watermarks (highest committed offset)
    private readonly List<KafkaRecord> _p0Log = [];
    private readonly List<KafkaRecord> _p1Log = [];
    private int _p0HighWatermark;
    private int _p1HighWatermark;

    // Consumer Group A exclusive offsets (C1 owns P0, C2 owns P1)
    private int _c1CommittedOffset;
    private int _c2CommittedOffset;

    // Metrics
    private int _producedCommittedCount;
    private int _rejectedMinIsrCount;
    private int _zeroCopyFetches;
    private int _messagesSent;
    private string? _lastActiveModuleId;

    private readonly Dictionary<string, MessageEntity> _inFlightMessages = new();
    private readonly List<EventRecord> _eventLog = [];
    private SimulationState _snapshot = null!;

    public KafkaStreamingEngine(int seed = 42)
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
            case KafkaProduceRecordAction prod:
                var val = string.IsNullOrWhiteSpace(prod.Value)
                    ? (prod.Key == "Alice" ? $"Order#{++_aliceSeq}" : $"Click#{++_bobSeq}")
                    : prod.Value;
                EnqueueWork(_currentTimeMs + 15, new ProduceWork(prod.Key, val));
                break;

            case KafkaToggleAcksModeAction:
                EnqueueWork(_currentTimeMs, new ToggleAcksWork());
                break;

            case CrashWorkerAction crash:
                if (_brokerAlive.TryGetValue(crash.WorkerId, out var alive) && alive && _brokerAlive.Values.Count(v => v) > 1)
                {
                    EnqueueWork(_currentTimeMs, new SetBrokerHealthWork(crash.WorkerId, Alive: false));
                }
                break;

            case RecoverWorkerAction recover:
                if (_brokerAlive.TryGetValue(recover.WorkerId, out var isAlive) && !isAlive)
                {
                    EnqueueWork(_currentTimeMs, new SetBrokerHealthWork(recover.WorkerId, Alive: true));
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
                "Timeline finished. Try 'Produce (Alice → P0)', 'Produce (Bob → P1)', 'Toggle acks', or crash a Broker to test ISR Failover.");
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
        _aliceSeq = 0;
        _bobSeq = 0;

        _acksAll = true;
        _brokerAlive.Clear();
        _brokerAlive["kf-b1"] = true;
        _brokerAlive["kf-b2"] = true;
        _brokerAlive["kf-b3"] = true;
        _p0LeaderId = "kf-b1";
        _p1LeaderId = "kf-b2";

        _p0Log.Clear();
        _p1Log.Clear();
        _p0HighWatermark = 0;
        _p1HighWatermark = 0;
        _c1CommittedOffset = 0;
        _c2CommittedOffset = 0;

        _producedCommittedCount = 0;
        _rejectedMinIsrCount = 0;
        _zeroCopyFetches = 0;
        _messagesSent = 0;
        _lastActiveModuleId = null;

        _inFlightMessages.Clear();
        _eventLog.Clear();

        // Exact §2.1 e-commerce example:
        // Alice's Create -> Cancel BOTH hash to P0 preserving strict causal order, while Bob's event runs in parallel on P1!
        EnqueueWork(0, new ProduceWork("Alice", "OrderCreate"));
        EnqueueWork(240, new ProduceWork("Bob", "Checkout"));
        EnqueueWork(540, new ProduceWork("Alice", "OrderCancel"));

        RebuildSnapshot();
    }

    public static int PartitionForKey(string key)
    {
        if (string.Equals(key, "Alice", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(key, "Bob", StringComparison.OrdinalIgnoreCase)) return 1;

        // Deterministic 32-bit FNV-1a over UTF-8 bytes (string.GetHashCode() is randomized per process in .NET).
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
        var hash = offsetBasis;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(key))
        {
            hash ^= b;
            hash *= prime;
        }
        return (int)(hash % 2u);
    }

    private EventRecord ExecuteWork(ScheduledWork work) => work switch
    {
        ProduceWork w => HandleProduce(w),
        ReplicateIsrWork w => HandleReplicateIsr(w),
        ConsumerFetchWork w => HandleConsumerFetch(w),
        ToggleAcksWork => HandleToggleAcks(),
        SetBrokerHealthWork w => HandleSetBrokerHealth(w),
        _ => throw new InvalidOperationException($"Unsupported Kafka work: {work.GetType().Name}")
    };

    private EventRecord HandleProduce(ProduceWork w)
    {
        var partition = PartitionForKey(w.Key);
        var leaderId = partition == 0 ? _p0LeaderId : _p1LeaderId;
        var isr = GetAliveBrokers();
        var isrCount = isr.Count;

        SendMessage(MessageKind.KafkaProduce, "kf-producer", leaderId, $"P{partition} {w.Key}:{w.Value}", 90);
        _lastActiveModuleId = $"{leaderId}-log";

        // Exact §3.2 safety guard: acks=all + min.insync.replicas=2 rejects writes if ISR < 2!
        if (_acksAll && isrCount < MinInSyncReplicas)
        {
            _rejectedMinIsrCount++;
            return LogEvent(
                SimulationEventType.KafkaWriteRejectedMinIsr,
                EventCategory.Faults,
                leaderId,
                "kf-producer",
                $"{leaderId}-isr",
                null,
                $"NotEnoughReplicas: P{partition} rejected '{w.Key}:{w.Value}' (ISR={isrCount} < min.insync.replicas={MinInSyncReplicas})",
                $"With acks=all and min.insync.replicas={MinInSyncReplicas} (§3.2), Kafka refuses writes when ISR shrinks to {isrCount} broker instead of risking silent data loss on a single surviving replica.",
                new Dictionary<string, string>
                {
                    ["partition"] = $"P{partition}",
                    ["acks"] = "all",
                    ["isrSize"] = $"{isrCount} (need >= {MinInSyncReplicas})",
                    ["error"] = "NotEnoughReplicasException"
                });
        }

        var log = partition == 0 ? _p0Log : _p1Log;
        var offset = log.Count;
        var rec = new KafkaRecord(partition, offset, w.Key, w.Value, Committed: !_acksAll);
        log.Add(rec);

        if (!_acksAll)
        {
            // acks=1: Leader immediately advances HW & ACKs without waiting for ISR followers (faster, risks loss on crash!)
            if (partition == 0) _p0HighWatermark = Math.Max(_p0HighWatermark, offset + 1);
            else _p1HighWatermark = Math.Max(_p1HighWatermark, offset + 1);
            _producedCommittedCount++;
        }

        var evt = LogEvent(
            SimulationEventType.KafkaRecordProduced,
            EventCategory.Protocol,
            "kf-producer",
            leaderId,
            $"{leaderId}-log",
            null,
            $"Produced '{w.Key}:{w.Value}' → P{partition} @ offset {offset} on {FormatBrokerName(leaderId)} (acks={(_acksAll ? "all" : "1")})",
            $"hash('{w.Key}') mod 2 = P{partition} (§2.1), guaranteeing all of {w.Key}'s events append strictly in order to Partition P{partition} in OS Page Cache.",
            new Dictionary<string, string>
            {
                ["key"] = w.Key,
                ["value"] = w.Value,
                ["partition"] = $"P{partition}",
                ["offset"] = offset.ToString(),
                ["acks"] = _acksAll ? "all (wait ISR)" : "1 (leader only)"
            });

        var followers = isr.Where(id => id != leaderId).ToList();
        if (followers.Count > 0)
        {
            EnqueueWork(_currentTimeMs + 95, new ReplicateIsrWork(partition, offset, leaderId, followers, evt.Id));
        }
        else if (!_acksAll)
        {
            EnqueueWork(_currentTimeMs + 100, new ConsumerFetchWork(partition, offset, leaderId, evt.Id));
        }

        return evt;
    }

    private EventRecord HandleReplicateIsr(ReplicateIsrWork w)
    {
        var liveFollowers = w.FollowerIds.Where(id => _brokerAlive[id]).ToList();
        var log = w.Partition == 0 ? _p0Log : _p1Log;
        if (w.Offset >= log.Count)
        {
            return LogEvent(SimulationEventType.KafkaIsrReplicated, EventCategory.Protocol, w.LeaderId, null, $"{w.LeaderId}-isr", w.CauseEventId,
                "No pending offset", "", new Dictionary<string, string>());
        }

        foreach (var f in liveFollowers)
        {
            SendMessage(MessageKind.KafkaIsrSync, w.LeaderId, f, $"ISR P{w.Partition} off={w.Offset}", 90);
        }

        var totalSynced = (_brokerAlive[w.LeaderId] ? 1 : 0) + liveFollowers.Count;
        if (_acksAll && totalSynced >= MinInSyncReplicas)
        {
            log[w.Offset] = log[w.Offset] with { Committed = true };
            if (w.Partition == 0) _p0HighWatermark = Math.Max(_p0HighWatermark, w.Offset + 1);
            else _p1HighWatermark = Math.Max(_p1HighWatermark, w.Offset + 1);
            _producedCommittedCount++;
        }

        var targetFollower = liveFollowers.FirstOrDefault() ?? w.LeaderId;
        _lastActiveModuleId = $"{targetFollower}-isr";

        var hw = w.Partition == 0 ? _p0HighWatermark : _p1HighWatermark;
        var evt = LogEvent(
            SimulationEventType.KafkaIsrReplicated,
            EventCategory.Protocol,
            w.LeaderId,
            targetFollower,
            $"{targetFollower}-isr",
            w.CauseEventId,
            $"ISR synced P{w.Partition} offset {w.Offset} across {totalSynced} broker(s) → High Watermark = {hw}",
            $"In-Sync Replicas persisted P{w.Partition} offset {w.Offset}. High Watermark advanced to {hw}, making the record visible to Consumer Group A.",
            new Dictionary<string, string>
            {
                ["partition"] = $"P{w.Partition}",
                ["offset"] = w.Offset.ToString(),
                ["isrCount"] = totalSynced.ToString(),
                ["highWatermark"] = hw.ToString()
            });

        EnqueueWork(_currentTimeMs + 105, new ConsumerFetchWork(w.Partition, w.Offset, w.LeaderId, evt.Id));
        return evt;
    }

    private EventRecord HandleConsumerFetch(ConsumerFetchWork w)
    {
        var consumerId = w.Partition == 0 ? "kf-c1" : "kf-c2";
        var consumerName = w.Partition == 0 ? "Consumer C1" : "Consumer C2";
        var leaderId = w.Partition == 0 ? _p0LeaderId : _p1LeaderId;
        var log = w.Partition == 0 ? _p0Log : _p1Log;
        var rec = log[w.Offset];

        if (w.Partition == 0) _c1CommittedOffset = Math.Max(_c1CommittedOffset, w.Offset + 1);
        else _c2CommittedOffset = Math.Max(_c2CommittedOffset, w.Offset + 1);
        _zeroCopyFetches++;

        SendMessage(MessageKind.KafkaZeroCopyFetch, leaderId, consumerId, $"sendfile() off={w.Offset}", 95);
        _lastActiveModuleId = $"{consumerId}-offset";

        return LogEvent(
            SimulationEventType.KafkaConsumerFetched,
            EventCategory.Protocol,
            leaderId,
            consumerId,
            $"{consumerId}-offset",
            w.CauseEventId,
            $"{consumerName} (Group A) read P{w.Partition} off={w.Offset} ('{rec.Key}:{rec.Value}') via sendfile() Zero-Copy",
            $"In Consumer Group A, {consumerName} exclusively owns Partition P{w.Partition} (§3.3). Broker transferred bytes directly from OS Page Cache to NIC via sendfile() Zero-Copy (0 CPU copies, §4.2).",
            new Dictionary<string, string>
            {
                ["consumer"] = $"{consumerName} (Group A)",
                ["exclusivePartition"] = $"P{w.Partition}",
                ["offsetRead"] = w.Offset.ToString(),
                ["record"] = $"{rec.Key}:{rec.Value}",
                ["transport"] = "sendfile() Zero-Copy (0 JVM copies)"
            });
    }

    private EventRecord HandleToggleAcks()
    {
        _acksAll = !_acksAll;
        _lastActiveModuleId = "kf-producer-cfg";
        return LogEvent(
            SimulationEventType.KafkaAcksModeChanged,
            EventCategory.Protocol,
            "kf-producer",
            null,
            "kf-producer-cfg",
            null,
            _acksAll
                ? $"Producer switched to acks=all (min.insync.replicas={MinInSyncReplicas}) — strong durability"
                : "Producer switched to acks=1 (Leader-only ACK) — lower latency, risks data loss on Leader crash",
            _acksAll
                ? "acks=all requires all in-sync replicas (at least 2 brokers) to persist a record before acknowledging the Producer (§3.2)."
                : "acks=1 acknowledges as soon as the Partition Leader writes to its local Page Cache, before ISR Followers replicate (§3.2).",
            new Dictionary<string, string>
            {
                ["acks"] = _acksAll ? "all" : "1",
                ["minInSyncReplicas"] = MinInSyncReplicas.ToString()
            });
    }

    private EventRecord HandleSetBrokerHealth(SetBrokerHealthWork w)
    {
        _brokerAlive[w.BrokerId] = w.Alive;
        var alive = GetAliveBrokers();
        _lastActiveModuleId = $"{w.BrokerId}-isr";

        if (!w.Alive)
        {
            var failoverNotes = new List<string>();
            if (_p0LeaderId == w.BrokerId)
            {
                _p0LeaderId = alive[0];
                failoverNotes.Add($"P0 Leader → {FormatBrokerName(_p0LeaderId)}");
            }
            if (_p1LeaderId == w.BrokerId)
            {
                _p1LeaderId = alive[^1];
                failoverNotes.Add($"P1 Leader → {FormatBrokerName(_p1LeaderId)}");
            }

            var evtType = failoverNotes.Count > 0 ? SimulationEventType.KafkaLeaderFailover : SimulationEventType.WorkerCrashed;
            var detail = failoverNotes.Count > 0
                ? $"{FormatBrokerName(w.BrokerId)} CRASHED → ISR Failover ({string.Join(", ", failoverNotes)}) · ISR={alive.Count}/3"
                : $"{FormatBrokerName(w.BrokerId)} CRASHED → Removed from ISR (ISR={alive.Count}/3)";

            return LogEvent(
                evtType,
                EventCategory.Faults,
                w.BrokerId,
                failoverNotes.Count > 0 ? _p0LeaderId : null,
                $"{w.BrokerId}-isr",
                null,
                detail,
                alive.Count >= MinInSyncReplicas
                    ? $"Remaining ISR has {alive.Count} brokers (>= min.insync.replicas={MinInSyncReplicas}), so Partition Leaders continue serving acks=all writes safely."
                    : $"ISR shrank to {alive.Count} broker (< min.insync.replicas={MinInSyncReplicas})! New acks=all writes will now be rejected with NotEnoughReplicas until a Broker recovers.",
                new Dictionary<string, string>
                {
                    ["crashedBroker"] = FormatBrokerName(w.BrokerId),
                    ["remainingIsr"] = $"{alive.Count} / 3",
                    ["p0Leader"] = FormatBrokerName(_p0LeaderId),
                    ["p1Leader"] = FormatBrokerName(_p1LeaderId)
                });
        }

        return LogEvent(
            SimulationEventType.WorkerRecovered,
            EventCategory.Faults,
            w.BrokerId,
            null,
            $"{w.BrokerId}-isr",
            null,
            $"{FormatBrokerName(w.BrokerId)} recovered & caught up to High Watermark → rejoined ISR ({alive.Count}/3)",
            $"{FormatBrokerName(w.BrokerId)} synced partition logs up to HW and rejoined the In-Sync Replicas set.",
            new Dictionary<string, string>
            {
                ["recoveredBroker"] = FormatBrokerName(w.BrokerId),
                ["isrCount"] = $"{alive.Count} / 3"
            });
    }

    private List<string> GetAliveBrokers() =>
        _brokerAlive.Where(kv => kv.Value).Select(kv => kv.Key).ToList();

    private static string FormatBrokerName(string id) => id switch
    {
        "kf-b1" => "Broker 1",
        "kf-b2" => "Broker 2",
        "kf-b3" => "Broker 3",
        _ => id
    };

    private void SendMessage(MessageKind kind, string src, string dst, string label, int latencyMs)
    {
        var id = $"kf-msg-{++_nextMessageNum}";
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
            $"kf-evt-{seq:0000}",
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
        var aliveCount = GetAliveBrokers().Count;

        var producerNode = new NodeState(
            Id: "kf-producer",
            Name: "Producer",
            Role: NodeRole.Client,
            Health: NodeHealthStatus.Healthy,
            Capacity: 1,
            ActiveTaskCount: 0,
            StatusSummary: _acksAll ? $"acks=all · ISR {aliveCount}/3" : "acks=1 (Leader only)",
            PlainDescription: "Hashes record keys (hash(key) % 2) so all events for Alice go strictly in order to Partition P0 and Bob's go to P1. Toggle acks=all vs acks=1 to explore durability trade-offs (§3.2).",
            GridX: -3.6,
            GridY: 0.0,
            Modules:
            [
                new ModuleState(
                    "kf-producer-cfg", "kf-producer", "Partitioner & acks", "Key Hash Routing",
                    "Routes Alice → P0 and Bob → P1 so single-key causal order never breaks across partitions (§2.1).",
                    _lastActiveModuleId == "kf-producer-cfg" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    [$"acks = {(_acksAll ? "all (min.isr=2)" : "1 (leader only)")}", $"Committed writes: {_producedCommittedCount}", $"Rejected (MinISR): {_rejectedMinIsrCount}"],
                    new Dictionary<string, string>
                    {
                        ["acks Mode"] = _acksAll ? "all" : "1",
                        ["min.insync.replicas"] = MinInSyncReplicas.ToString(),
                        ["Committed Records"] = _producedCommittedCount.ToString()
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var b1 = BuildBrokerNode("kf-b1", "Broker 1", -0.4, -2.0, aliveCount);
        var b2 = BuildBrokerNode("kf-b2", "Broker 2", -0.4, 2.0, aliveCount);
        var b3 = BuildBrokerNode("kf-b3", "Broker 3 (ISR)", 2.4, 0.0, aliveCount);

        var c1 = BuildConsumerNode("kf-c1", "Consumer C1", "P0", _c1CommittedOffset, _p0Log, 5.0, -1.8);
        var c2 = BuildConsumerNode("kf-c2", "Consumer C2", "P1", _c2CommittedOffset, _p1Log, 5.0, 1.8);

        var nodes = new List<NodeState> { producerNode, b1, b2, b3, c1, c2 };

        var links = new List<LinkState>
        {
            new("kf-e1", "kf-producer", _p0LeaderId, 90, "Alice → P0"),
            new("kf-e2", "kf-producer", _p1LeaderId, 90, "Bob → P1"),
            new("kf-e3", "kf-b1", "kf-b3", 90, "ISR Sync"),
            new("kf-e4", "kf-b2", "kf-b3", 90, "ISR Sync"),
            new("kf-e5", _p0LeaderId, "kf-c1", 95, "sendfile() P0"),
            new("kf-e6", _p1LeaderId, "kf-c2", 95, "sendfile() P1")
        };

        // Deduplicate any overlapping source/target link pairs cleanly when leader fails over
        var seenPairs = new HashSet<string>();
        var uniqueLinks = new List<LinkState>();
        foreach (var l in links)
        {
            var k = $"{l.SourceNodeId}|{l.TargetNodeId}";
            if (seenPairs.Add(k)) uniqueLinks.Add(l);
        }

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
            "Ch 08 · Kafka Partitions, ISR & Consumer Groups",
            IsPrototypeStub: false,
            _seed,
            _currentTimeMs,
            nodes,
            uniqueLinks,
            activeMsgs,
            Jobs: [],
            Tasks: [],
            Attempts: [],
            EventLog: _eventLog.ToList(),
            Metrics: new SimulatedMetrics(
                SimulatedTimeMs: _currentTimeMs,
                QueueDepth: aliveCount,
                PendingTasks: _p0HighWatermark + _p1HighWatermark,
                RunningTasks: _c1CommittedOffset + _c2CommittedOffset,
                CompletedTasks: _producedCommittedCount,
                DispatchedTasks: _zeroCopyFetches,
                RetryCount: _rejectedMinIsrCount,
                MessagesSent: _messagesSent,
                MessagesDropped: 0,
                StaleResultsIgnored: 0,
                LastJobDurationMs: null,
                ArmedDelayCount: 0,
                ArmedDropCount: 0));
    }

    private NodeState BuildBrokerNode(string id, string name, double gx, double gy, int aliveCount)
    {
        var alive = _brokerAlive[id];
        var leadsP0 = _p0LeaderId == id && alive;
        var leadsP1 = _p1LeaderId == id && alive;
        var rolePrefix = leadsP0 && leadsP1
            ? "LEADER P0+P1"
            : leadsP0
                ? "LEADER P0"
                : leadsP1
                    ? "LEADER P1"
                    : "ISR Follower";

        var summary = !alive
            ? "CRASHED · Out of ISR"
            : $"{rolePrefix} · HW {_p0HighWatermark}/{_p1HighWatermark}";

        var p0Lines = _p0Log.Count == 0
            ? new List<string> { "P0 log empty" }
            : _p0Log.Select(r => $"P0[{r.Offset}] {r.Key}:{r.Value} {(r.Committed ? "✓" : "…")}").ToList();
        var p1Lines = _p1Log.Count == 0
            ? new List<string> { "P1 log empty" }
            : _p1Log.Select(r => $"P1[{r.Offset}] {r.Key}:{r.Value} {(r.Committed ? "✓" : "…")}").ToList();

        return new NodeState(
            Id: id,
            Name: name,
            Role: leadsP0 || leadsP1 ? NodeRole.ZooKeeperNode : NodeRole.StorageNode,
            Health: !alive ? NodeHealthStatus.Failed : (aliveCount < MinInSyncReplicas ? NodeHealthStatus.Suspected : NodeHealthStatus.Healthy),
            Capacity: 2,
            ActiveTaskCount: (leadsP0 ? 1 : 0) + (leadsP1 ? 1 : 0),
            StatusSummary: summary,
            PlainDescription: $"{name} stores append-only partition segments in OS Page Cache (avoiding JVM GC pauses) and serves consumers directly via sendfile() Zero-Copy (§4.1–4.2).",
            GridX: gx,
            GridY: gy,
            Modules:
            [
                new ModuleState(
                    $"{id}-log", id, "Commit Log (PageCache)", "Append-Only Segments",
                    "Sequential partition log segments cached in Linux OS Page Cache and streamed to NIC via sendfile().",
                    !alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{id}-log" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 0.0,
                    [..p0Lines, ..p1Lines],
                    new Dictionary<string, string>
                    {
                        ["P0 High Watermark"] = _p0HighWatermark.ToString(),
                        ["P1 High Watermark"] = _p1HighWatermark.ToString()
                    }),
                new ModuleState(
                    $"{id}-isr", id, "ISR Replicator", "Quorum & Failover",
                    $"Tracks In-Sync Replicas ({aliveCount}/3) and enforces min.insync.replicas={MinInSyncReplicas} for acks=all.",
                    !alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{id}-isr" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    2.8, 0.0,
                    [$"Role: {rolePrefix}", $"Cluster ISR: {aliveCount}/3 (min={MinInSyncReplicas})"],
                    new Dictionary<string, string>
                    {
                        ["ISR Status"] = alive ? $"In-Sync ({aliveCount}/3)" : "Removed (Crashed)",
                        ["Zero-Copy Fetches"] = _zeroCopyFetches.ToString()
                    })
            ],
            InternalLinks:
            [
                new ModuleLink($"{id}-il1", $"{id}-log", $"{id}-isr", "Replicate Log")
            ],
            InboxItems: [],
            OutboxItems: []);
    }

    private NodeState BuildConsumerNode(string id, string name, string partition, int committedOffset, List<KafkaRecord> log, double gx, double gy)
    {
        return new NodeState(
            Id: id,
            Name: name,
            Role: NodeRole.Process,
            Health: committedOffset > 0 ? NodeHealthStatus.Processing : NodeHealthStatus.Healthy,
            Capacity: 1,
            ActiveTaskCount: committedOffset,
            StatusSummary: $"Group A · {partition} off={committedOffset}",
            PlainDescription: $"{name} belongs to Consumer Group A and holds exclusive ownership of Partition {partition} (§3.3) — no other consumer in Group A reads {partition} simultaneously.",
            GridX: gx,
            GridY: gy,
            Modules:
            [
                new ModuleState(
                    $"{id}-offset", id, "Offset Tracker", $"Exclusive {partition}",
                    $"Reads committed records (<= High Watermark) from {partition} via sendfile() Zero-Copy and advances Group A's committed offset.",
                    _lastActiveModuleId == $"{id}-offset" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    [
                        $"Assigned Partition: {partition} (Exclusive in Group A)",
                        $"Committed Offset: {committedOffset}",
                        ..log.Take(committedOffset).Select(r => $"Consumed [{r.Offset}] {r.Key}:{r.Value}")
                    ],
                    new Dictionary<string, string>
                    {
                        ["Consumer Group"] = "Group A",
                        ["Assigned Partition"] = partition,
                        ["Committed Offset"] = committedOffset.ToString()
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);
    }

    private sealed record KafkaRecord(int Partition, int Offset, string Key, string Value, bool Committed);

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

    private sealed record ProduceWork(string Key, string Value) : ScheduledWork;
    private sealed record ReplicateIsrWork(int Partition, int Offset, string LeaderId, List<string> FollowerIds, string CauseEventId) : ScheduledWork;
    private sealed record ConsumerFetchWork(int Partition, int Offset, string LeaderId, string CauseEventId) : ScheduledWork;
    private sealed record ToggleAcksWork : ScheduledWork;
    private sealed record SetBrokerHealthWork(string BrokerId, bool Alive) : ScheduledWork;
}
