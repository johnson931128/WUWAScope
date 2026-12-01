using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Chapter 07 — Pure C# deterministic discrete-event simulation engine for
/// HDFS Rack-Aware 3-Way Data Pipelining, NameNode Small-File RAM Bottleneck (150 B/object),
/// and Spark Narrow-Dependency RDD Lineage Fault Recomputation (recomputing ONLY the lost partition!).
/// Follows Distributed-System notes/07-hdfs-mapreduce-yarn-spark.md §2 &amp; §5 (P189–P193, P207–P208).
/// </summary>
public sealed class HdfsSparkLineageEngine : ISimulationEngine
{
    public const string ScenarioIdValue = "hdfs-spark-lineage";
    public const int BytesPerNameNodeObject = 150; // Exact lecture constant (P193)

    private readonly int _seed;
    private PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)> _queue = null!;
    private long _currentTimeMs;
    private long _nextQueueSeq;
    private long _nextEventSeq;
    private int _nextMessageNum;
    private int _nextBlockNum;

    // NameNode RAM metadata
    private long _nameNodeObjects;
    private int _blocksCommitted;

    // 3 DataNodes / Spark Executors (Rack 1: dn1; Rack 2: dn2 & dn3 — exact §2.2 placement!)
    private readonly List<DataExecutorNode> _nodes = [];
    private readonly Dictionary<string, DataExecutorNode> _nodeMap = new();

    // Spark Lineage tracking
    private bool _rddMaterialized;
    private int _recomputedPartitionsCount;
    private int _untouchedHealthyPartitions;
    private int _messagesSent;
    private string? _lastActiveModuleId;

    private readonly Dictionary<string, MessageEntity> _inFlightMessages = new();
    private readonly List<EventRecord> _eventLog = [];
    private SimulationState _snapshot = null!;

    public HdfsSparkLineageEngine(int seed = 42)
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
            case HdfsWriteBlockAction:
                EnqueueWork(_currentTimeMs + 15, new AllocateBlockWork());
                break;

            case RunSparkLineageAction:
                EnqueueWork(_currentTimeMs + 15, new RunSparkNarrowStageWork());
                break;

            case HdfsSmallFilesBurstAction burst:
                EnqueueWork(_currentTimeMs + 15, new SmallFilesSpikeWork(Math.Max(1000, burst.FileCount)));
                break;

            case CrashWorkerAction crash:
                if (_nodeMap.TryGetValue(crash.WorkerId, out var cn) && cn.Alive && _nodes.Count(x => x.Alive) > 1)
                {
                    EnqueueWork(_currentTimeMs, new CrashExecutorWork(cn.Id));
                }
                break;

            case RecoverWorkerAction recover:
                if (_nodeMap.TryGetValue(recover.WorkerId, out var rn) && !rn.Alive)
                {
                    EnqueueWork(_currentTimeMs, new RecoverExecutorWork(rn.Id));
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
                "Timeline finished. Try 'Write HDFS Block', 'Spark RDD Lineage', 'Crash Node 2 (Lineage!)', or 'Small Files Stress'.");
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
        _nextBlockNum = 0;

        _nameNodeObjects = 12; // Root dirs + initial namespace
        _blocksCommitted = 0;
        _rddMaterialized = false;
        _recomputedPartitionsCount = 0;
        _untouchedHealthyPartitions = 0;
        _messagesSent = 0;
        _lastActiveModuleId = null;

        _nodes.Clear();
        _nodeMap.Clear();

        var defs = new (string Id, string Name, string Rack, double Gx, double Gy)[]
        {
            ("hs-dn1", "Node 1 (R1)", "Rack 1", 0.4, 0.6),
            ("hs-dn2", "Node 2 (R2)", "Rack 2", 3.2, -1.2),
            ("hs-dn3", "Node 3 (R2)", "Rack 2", 3.2, 2.2)
        };

        foreach (var d in defs)
        {
            var n = new DataExecutorNode(d.Id, d.Name, d.Rack, d.Gx, d.Gy);
            _nodes.Add(n);
            _nodeMap[n.Id] = n;
        }

        _inFlightMessages.Clear();
        _eventLog.Clear();

        // Seed deterministic teaching timeline:
        // 1) HDFS Rack-Aware 3-way pipeline writes Block B1 (128 MB) -> Rack 1 (Node 1) -> Rack 2 (Node 2 -> Node 3)
        // 2) Spark Driver executes Narrow-Dependency Lineage (HDFS -> filter -> map) caching Mapped(P0, P1, P2) in RAM
        EnqueueWork(0, new AllocateBlockWork());
        EnqueueWork(560, new RunSparkNarrowStageWork());

        RebuildSnapshot();
    }

    private EventRecord ExecuteWork(ScheduledWork work) => work switch
    {
        AllocateBlockWork => HandleAllocateBlock(),
        PipelineHopWork w => HandlePipelineHop(w),
        CommitBlockWork w => HandleCommitBlock(w),
        RunSparkNarrowStageWork => HandleRunSparkStage(),
        CrashExecutorWork w => HandleCrashExecutor(w),
        RecomputeLineageWork w => HandleRecomputeLineage(w),
        RecoverExecutorWork w => HandleRecoverExecutor(w),
        SmallFilesSpikeWork w => HandleSmallFilesSpike(w),
        _ => throw new InvalidOperationException($"Unsupported HDFS/Spark work: {work.GetType().Name}")
    };

    private EventRecord HandleAllocateBlock()
    {
        var blockId = $"B{++_nextBlockNum}";
        var pipeline = _nodes.Where(n => n.Alive).ToList();
        _nameNodeObjects += 2; // File inode + block metadata object (300 B total)

        SendMessage(MessageKind.HdfsMetadata, "hs-client", "hs-namenode", $"Alloc {blockId}", 85);
        _lastActiveModuleId = "hs-nn-ram";

        var placement = string.Join(" → ", pipeline.Select(p => $"{p.Name}"));
        var evt = LogEvent(
            SimulationEventType.HdfsBlockAllocated,
            EventCategory.Protocol,
            "hs-namenode",
            "hs-client",
            "hs-nn-ram",
            null,
            $"NameNode allocated {blockId} (128 MB) · Rack-Aware Pipeline: {placement}",
            $"HDFS Rack-Aware Placement (§2.2): Replica 1 goes to Rack 1 ({pipeline[0].Name}), Replica 2 goes to remote Rack 2, and Replica 3 stays on another node in the SAME Rack 2 to survive rack failure while saving cross-rack core bandwidth.",
            new Dictionary<string, string>
            {
                ["blockId"] = blockId,
                ["replicationFactor"] = pipeline.Count.ToString(),
                ["pipeline"] = placement,
                ["nameNodeRam"] = FormatNameNodeRam(_nameNodeObjects)
            });

        if (pipeline.Count > 0)
        {
            EnqueueWork(_currentTimeMs + 95, new PipelineHopWork(blockId, pipeline.Select(p => p.Id).ToList(), StepIndex: 0, evt.Id));
        }

        return evt;
    }

    private EventRecord HandlePipelineHop(PipelineHopWork w)
    {
        var targetId = w.PipelineIds[w.StepIndex];
        var srcId = w.StepIndex == 0 ? "hs-client" : w.PipelineIds[w.StepIndex - 1];
        var target = _nodeMap[targetId];
        if (!target.StoredBlocks.Contains(w.BlockId))
        {
            target.StoredBlocks.Add(w.BlockId);
        }

        var hopKind = w.StepIndex == 0
            ? "Client → Rack 1 (R1)"
            : w.StepIndex == 1
                ? "Cross-Rack R1 → R2"
                : "Intra-Rack R2 → R2";

        SendMessage(MessageKind.HdfsBlockPipe, srcId, targetId, $"Pipe {w.BlockId} (R{w.StepIndex + 1})", 100);
        _lastActiveModuleId = $"{targetId}-hdfs";

        var evt = LogEvent(
            SimulationEventType.HdfsPipelineHop,
            EventCategory.Network,
            srcId,
            targetId,
            $"{targetId}-hdfs",
            w.CauseEventId,
            $"Data Pipeline ({hopKind}): {w.BlockId} streamed to {target.Name} (Replica {w.StepIndex + 1}/{w.PipelineIds.Count})",
            "Instead of the Client uploading the same 128 MB block 3 times, HDFS streams packets down a DataNode chain so every link transfers in parallel (§2.1).",
            new Dictionary<string, string>
            {
                ["blockId"] = w.BlockId,
                ["replica"] = $"{w.StepIndex + 1} / {w.PipelineIds.Count}",
                ["hopType"] = hopKind,
                ["rack"] = target.Rack
            });

        if (w.StepIndex + 1 < w.PipelineIds.Count)
        {
            EnqueueWork(_currentTimeMs + 105, new PipelineHopWork(w.BlockId, w.PipelineIds, w.StepIndex + 1, evt.Id));
        }
        else
        {
            EnqueueWork(_currentTimeMs + 100, new CommitBlockWork(w.BlockId, targetId, w.PipelineIds.Count, evt.Id));
        }

        return evt;
    }

    private EventRecord HandleCommitBlock(CommitBlockWork w)
    {
        _blocksCommitted++;
        SendMessage(MessageKind.HdfsMetadata, w.LastNodeId, "hs-namenode", $"ACK {w.BlockId} (RF={w.Replicas})", 85);
        _lastActiveModuleId = "hs-nn-ram";

        return LogEvent(
            SimulationEventType.HdfsBlockCommitted,
            EventCategory.Protocol,
            "hs-namenode",
            "hs-client",
            "hs-nn-ram",
            w.CauseEventId,
            $"HDFS {w.BlockId} committed safely across {w.Replicas} replicas (2 racks protected)",
            $"All {w.Replicas} DataNodes confirmed durable storage of {w.BlockId}. NameNode marked the block complete in RAM.",
            new Dictionary<string, string>
            {
                ["blockId"] = w.BlockId,
                ["replicas"] = w.Replicas.ToString(),
                ["totalBlocks"] = _blocksCommitted.ToString()
            });
    }

    private EventRecord HandleRunSparkStage()
    {
        _rddMaterialized = true;
        var alive = _nodes.Where(n => n.Alive).ToList();
        var partitions = new[] { "Mapped(P0)", "Mapped(P1)", "Mapped(P2)" };

        foreach (var n in _nodes) n.CachedPartitions.Clear();
        for (var i = 0; i < partitions.Length; i++)
        {
            var host = alive[i % alive.Count];
            host.CachedPartitions.Add(partitions[i]);
            SendMessage(MessageKind.SparkLineageTask, "hs-client", host.Id, $"Cache {partitions[i]}", 105);
        }

        _lastActiveModuleId = "hs-dn2-spark";

        return LogEvent(
            SimulationEventType.SparkStageExecuted,
            EventCategory.Protocol,
            "hs-client",
            null,
            "hs-dn2-spark",
            null,
            "Spark Stage 1 (Narrow Lineage: HDFS → filter → map): cached Mapped(P0, P1, P2) in RAM with 0 Shuffle",
            "Because filter() and map() have Narrow 1-to-1 Dependencies (§5.3), Spark pipelines them inside each Executor's RAM without network Shuffle and records the deterministic Lineage recipe instead of 3x RAM replication.",
            new Dictionary<string, string>
            {
                ["lineageDag"] = "HDFS → filter(ERROR) → map(lower)",
                ["dependencyType"] = "Narrow (1-to-1, 0 Shuffle)",
                ["cachedPartitions"] = string.Join(", ", alive.Select(n => $"{n.Name}:[{string.Join(",", n.CachedPartitions)}]"))
            });
    }

    private EventRecord HandleCrashExecutor(CrashExecutorWork w)
    {
        var victim = _nodeMap[w.NodeId];
        victim.Alive = false;
        var lostPartitions = victim.CachedPartitions.ToList();
        victim.CachedPartitions.Clear();
        _lastActiveModuleId = $"{victim.Id}-spark";

        var healthyUntouched = _nodes.Where(n => n.Alive).Sum(n => n.CachedPartitions.Count);

        var evt = LogEvent(
            SimulationEventType.SparkPartitionLost,
            EventCategory.Faults,
            victim.Id,
            "hs-client",
            $"{victim.Id}-spark",
            null,
            lostPartitions.Count > 0
                ? $"{victim.Name} CRASHED — RAM lost [{string.Join(", ", lostPartitions)}]! ({healthyUntouched} other partitions stay intact)"
                : $"{victim.Name} CRASHED — HDFS replicas on other racks remain safe",
            lostPartitions.Count > 0
                ? $"Executor RAM evaporated [{string.Join(", ", lostPartitions)}]. Because filter()→map() is a Narrow Dependency (§5.2–5.3), Spark Driver will recompute ONLY the lost partition(s) from HDFS without touching the {healthyUntouched} healthy partition(s)!"
                : $"{victim.Name} went offline, while HDFS blocks remain replicated across surviving racks.",
            new Dictionary<string, string>
            {
                ["crashedNode"] = victim.Name,
                ["lostPartitions"] = lostPartitions.Count == 0 ? "none" : string.Join(", ", lostPartitions),
                ["healthyPartitionsUntouched"] = healthyUntouched.ToString()
            });

        if (lostPartitions.Count > 0)
        {
            var target = _nodes.Last(n => n.Alive); // e.g., Node 3 in Rack 2 takes over Node 2's P1!
            EnqueueWork(_currentTimeMs + 160, new RecomputeLineageWork(target.Id, lostPartitions, healthyUntouched, evt.Id));
        }

        return evt;
    }

    private EventRecord HandleRecomputeLineage(RecomputeLineageWork w)
    {
        var target = _nodeMap[w.TargetNodeId];
        foreach (var p in w.LostPartitions)
        {
            if (!target.CachedPartitions.Contains(p))
            {
                target.CachedPartitions.Add(p);
            }
        }

        _recomputedPartitionsCount += w.LostPartitions.Count;
        _untouchedHealthyPartitions = w.UntouchedCount;
        SendMessage(MessageKind.SparkLineageTask, "hs-client", target.Id, $"Recompute {string.Join(",", w.LostPartitions)}", 115);
        _lastActiveModuleId = $"{target.Id}-spark";

        return LogEvent(
            SimulationEventType.SparkLineageRecomputed,
            EventCategory.Protocol,
            "hs-client",
            target.Id,
            $"{target.Id}-spark",
            w.CauseEventId,
            $"Spark Lineage Recovery: recomputed ONLY [{string.Join(", ", w.LostPartitions)}] on {target.Name} ({w.UntouchedCount} healthy partitions skipped!)",
            $"Driver traced Narrow Lineage back to durable HDFS blocks and re-ran HDFS → filter → map exclusively for [{string.Join(", ", w.LostPartitions)}] on {target.Name}, achieving fault tolerance in RAM without 3x memory replication (§5.2 P207).",
            new Dictionary<string, string>
            {
                ["recomputed"] = string.Join(", ", w.LostPartitions),
                ["recomputedOn"] = target.Name,
                ["healthySkipped"] = w.UntouchedCount.ToString(),
                ["lineageRecipe"] = "HDFS(Pi) → filter → map"
            });
    }

    private EventRecord HandleRecoverExecutor(RecoverExecutorWork w)
    {
        var n = _nodeMap[w.NodeId];
        n.Alive = true;
        _lastActiveModuleId = $"{n.Id}-hdfs";
        return LogEvent(
            SimulationEventType.WorkerRecovered,
            EventCategory.Faults,
            n.Id,
            "hs-namenode",
            $"{n.Id}-hdfs",
            null,
            $"{n.Name} recovered and sent Block Report to NameNode",
            $"{n.Name} rejoined the HDFS & Spark cluster.",
            new Dictionary<string, string> { ["node"] = n.Name, ["rack"] = n.Rack });
    }

    private EventRecord HandleSmallFilesSpike(SmallFilesSpikeWork w)
    {
        // Exact P193 calculation: each small file adds ~150 bytes (file + block metadata objects) to NameNode RAM!
        _nameNodeObjects += w.FileCount;
        var deltaMb = (w.FileCount * (double)BytesPerNameNodeObject) / (1024.0 * 1024.0);
        SendMessage(MessageKind.HdfsMetadata, "hs-client", "hs-namenode", $"+{w.FileCount:N0} tiny files!", 100);
        _lastActiveModuleId = "hs-nn-ram";

        return LogEvent(
            SimulationEventType.NameNodeSmallFileSpike,
            EventCategory.Faults,
            "hs-client",
            "hs-namenode",
            "hs-nn-ram",
            null,
            $"Small File Problem: +{w.FileCount:N0} × 10 KB files added +{deltaMb:0.1} MB to NameNode RAM (Total: {FormatNameNodeRam(_nameNodeObjects)})",
            $"Every file/block consumes ~{BytesPerNameNodeObject} bytes in NameNode RAM (§2.3 P193). Millions of tiny files exhaust NameNode memory even while DataNodes still have terabytes of free disk — pack small files into SequenceFile/Parquet/HAR instead!",
            new Dictionary<string, string>
            {
                ["addedFiles"] = w.FileCount.ToString("N0"),
                ["bytesPerObject"] = $"{BytesPerNameNodeObject} B",
                ["nameNodeObjects"] = _nameNodeObjects.ToString("N0"),
                ["estimatedNameNodeRam"] = FormatNameNodeRam(_nameNodeObjects)
            });
    }

    private static string FormatNameNodeRam(long objects)
    {
        var bytes = objects * (double)BytesPerNameNodeObject;
        if (bytes >= 1024.0 * 1024.0) return $"{bytes / (1024.0 * 1024.0):0.1} MB";
        if (bytes >= 1024.0) return $"{bytes / 1024.0:0.1} KB";
        return $"{bytes:0} B";
    }

    private void SendMessage(MessageKind kind, string src, string dst, string label, int latencyMs)
    {
        var id = $"hs-msg-{++_nextMessageNum}";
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
            $"hs-evt-{seq:0000}",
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
        var nnRamWarning = _nameNodeObjects >= 100_000;

        var clientNode = new NodeState(
            Id: "hs-client",
            Name: "Client / Driver",
            Role: NodeRole.Client,
            Health: NodeHealthStatus.Healthy,
            Capacity: 1,
            ActiveTaskCount: _rddMaterialized ? 1 : 0,
            StatusSummary: _rddMaterialized
                ? $"RDD Cached · Recomputed: {_recomputedPartitionsCount}"
                : $"HDFS Blocks: {_blocksCommitted}",
            PlainDescription: "Acts as both HDFS Client (streaming 128 MB blocks down the 3-node DataNode pipeline) and Spark Driver (scheduling Narrow Lineage Stages and recomputing only lost partitions on crash).",
            GridX: -3.4,
            GridY: 0.0,
            Modules:
            [
                new ModuleState(
                    "hs-client-dag", "hs-client", "Spark DAGScheduler", "Lineage Graph",
                    "Tracks deterministic Narrow Dependencies (HDFS → filter → map) so a crashed Executor triggers localized recomputation of only its lost partition.",
                    _rddMaterialized ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    [
                        "Lineage: HDFS → filter(ERROR) → map(lower)",
                        $"Recomputed partitions: {_recomputedPartitionsCount}",
                        $"Untouched healthy partitions on last crash: {_untouchedHealthyPartitions}"
                    ],
                    new Dictionary<string, string>
                    {
                        ["HDFS Blocks Written"] = _blocksCommitted.ToString(),
                        ["Lineage Recomputations"] = _recomputedPartitionsCount.ToString()
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var nameNode = new NodeState(
            Id: "hs-namenode",
            Name: "NameNode (RAM)",
            Role: NodeRole.ZooKeeperNode,
            Health: nnRamWarning ? NodeHealthStatus.Suspected : NodeHealthStatus.Healthy,
            Capacity: 3,
            ActiveTaskCount: _blocksCommitted,
            StatusSummary: $"LEADER · RAM {FormatNameNodeRam(_nameNodeObjects)} ({_nameNodeObjects:N0} obj)",
            PlainDescription: $"HDFS Master storing all namespace & block metadata in RAM (~{BytesPerNameNodeObject} B/object, P193). Plans Rack-Aware 3-way placement (1 local rack + 2 on one remote rack) without touching bulk block bytes.",
            GridX: -0.2,
            GridY: -2.6,
            Modules:
            [
                new ModuleState(
                    "hs-nn-ram", "hs-namenode", "Metadata RAM", "150 B / Object",
                    "Holds every directory, file inode, and block-to-DataNode map in memory. Vulnerable to the Small File Problem (§2.3).",
                    nnRamWarning ? ModuleStatus.Suspected : (_lastActiveModuleId == "hs-nn-ram" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 0.0,
                    [
                        $"Objects in RAM: {_nameNodeObjects:N0} (~{FormatNameNodeRam(_nameNodeObjects)})",
                        $"Committed 128 MB blocks: {_blocksCommitted}",
                        nnRamWarning ? "⚠ Small-file RAM pressure detected!" : "RAM usage healthy"
                    ],
                    new Dictionary<string, string>
                    {
                        ["Metadata Objects"] = _nameNodeObjects.ToString("N0"),
                        ["NameNode RAM (Est.)"] = FormatNameNodeRam(_nameNodeObjects),
                        ["Placement Policy"] = "Rack 1 (R1) + Rack 2 (R2, R3)"
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var dnStates = _nodes.Select(BuildDataExecutorState).ToList();
        var allNodes = new List<NodeState> { clientNode, nameNode };
        allNodes.AddRange(dnStates);

        var links = new List<LinkState>
        {
            new("hs-e1", "hs-client", "hs-namenode", 85, "Metadata RPC"),
            new("hs-e2", "hs-client", "hs-dn1", 100, "Pipeline R1"),
            new("hs-e3", "hs-dn1", "hs-dn2", 105, "Cross-Rack R2"),
            new("hs-e4", "hs-dn2", "hs-dn3", 100, "Intra-Rack R3"),
            new("hs-e5", "hs-dn1", "hs-dn3", 115, "Lineage Failover", IsHeartbeatChannel: true)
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
            "Ch 07 · HDFS Pipeline & Spark RDD Lineage",
            IsPrototypeStub: false,
            _seed,
            _currentTimeMs,
            allNodes,
            links,
            activeMsgs,
            Jobs: [],
            Tasks: [],
            Attempts: [],
            EventLog: _eventLog.ToList(),
            Metrics: new SimulatedMetrics(
                SimulatedTimeMs: _currentTimeMs,
                QueueDepth: (int)Math.Min(int.MaxValue, _nameNodeObjects),
                PendingTasks: _nodes.Sum(n => n.CachedPartitions.Count),
                RunningTasks: _nodes.Count(n => n.Alive),
                CompletedTasks: _blocksCommitted,
                DispatchedTasks: _recomputedPartitionsCount,
                RetryCount: _recomputedPartitionsCount,
                MessagesSent: _messagesSent,
                MessagesDropped: 0,
                StaleResultsIgnored: _untouchedHealthyPartitions,
                LastJobDurationMs: null,
                ArmedDelayCount: 0,
                ArmedDropCount: 0));
    }

    private NodeState BuildDataExecutorState(DataExecutorNode n)
    {
        var partSummary = n.CachedPartitions.Count == 0
            ? "RAM Idle"
            : string.Join(", ", n.CachedPartitions);
        var summary = !n.Alive
            ? $"CRASHED · {n.Rack}"
            : $"{n.Rack} · {n.StoredBlocks.Count} blk · {partSummary}";

        return new NodeState(
            Id: n.Id,
            Name: n.Name,
            Role: NodeRole.StorageNode,
            Health: !n.Alive
                ? NodeHealthStatus.Failed
                : n.CachedPartitions.Count > 0
                    ? NodeHealthStatus.Processing
                    : NodeHealthStatus.Healthy,
            Capacity: 3,
            ActiveTaskCount: n.CachedPartitions.Count,
            StatusSummary: summary,
            PlainDescription: $"{n.Name} in {n.Rack}. Hosts both an HDFS DataNode (disk blocks) and a Spark Executor (in-memory RDD cache for Data Locality).",
            GridX: n.GridX,
            GridY: n.GridY,
            Modules:
            [
                new ModuleState(
                    $"{n.Id}-hdfs", n.Id, "HDFS DataNode", $"Disk Blocks ({n.Rack})",
                    "Stores replicated 128 MB HDFS blocks locally and forwards pipeline packets to the next DataNode.",
                    !n.Alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{n.Id}-hdfs" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 0.0,
                    n.StoredBlocks.Count == 0
                        ? ["No blocks stored yet"]
                        : n.StoredBlocks.Select(b => $"HDFS Block {b} (128 MB, {n.Rack})").ToList(),
                    new Dictionary<string, string>
                    {
                        ["Rack"] = n.Rack,
                        ["HDFS Blocks"] = n.StoredBlocks.Count.ToString()
                    }),
                new ModuleState(
                    $"{n.Id}-spark", n.Id, "Spark Executor", "RDD RAM Cache",
                    "Executes Narrow-Dependency tasks (filter → map) in RAM. If crashed, lost partitions are recomputed from HDFS via Lineage.",
                    !n.Alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{n.Id}-spark" ? ModuleStatus.Processing : (n.CachedPartitions.Count > 0 ? ModuleStatus.Processing : ModuleStatus.Healthy)),
                    2.8, 0.0,
                    !n.Alive
                        ? ["CRASHED — volatile RAM cache lost!"]
                        : n.CachedPartitions.Count == 0
                            ? ["No cached RDD partitions"]
                            : n.CachedPartitions.Select(p => $"Cached: {p}").ToList(),
                    new Dictionary<string, string>
                    {
                        ["Cached Partitions"] = n.CachedPartitions.Count.ToString()
                    })
            ],
            InternalLinks:
            [
                new ModuleLink($"{n.Id}-il1", $"{n.Id}-hdfs", $"{n.Id}-spark", "Local Read")
            ],
            InboxItems: [],
            OutboxItems: []);
    }

    private sealed class DataExecutorNode(string id, string name, string rack, double gx, double gy)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string Rack { get; } = rack;
        public double GridX { get; } = gx;
        public double GridY { get; } = gy;
        public bool Alive { get; set; } = true;
        public List<string> StoredBlocks { get; } = [];
        public List<string> CachedPartitions { get; } = [];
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

    private sealed record AllocateBlockWork : ScheduledWork;
    private sealed record PipelineHopWork(string BlockId, List<string> PipelineIds, int StepIndex, string CauseEventId) : ScheduledWork;
    private sealed record CommitBlockWork(string BlockId, string LastNodeId, int Replicas, string CauseEventId) : ScheduledWork;
    private sealed record RunSparkNarrowStageWork : ScheduledWork;
    private sealed record CrashExecutorWork(string NodeId) : ScheduledWork;
    private sealed record RecomputeLineageWork(string TargetNodeId, List<string> LostPartitions, int UntouchedCount, string CauseEventId) : ScheduledWork;
    private sealed record RecoverExecutorWork(string NodeId) : ScheduledWork;
    private sealed record SmallFilesSpikeWork(int FileCount) : ScheduledWork;
}
