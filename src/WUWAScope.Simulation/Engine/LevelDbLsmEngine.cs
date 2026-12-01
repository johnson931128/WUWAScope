using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Chapter 06 — Pure C# deterministic discrete-event simulation engine for LevelDB LSM-Tree:
/// Sequential WAL + Sorted MemTable (M=3) -> Immutable Freeze -> L0 SSTable Flush (overlapping ranges)
/// -> Real Bit-Array Bloom Filter (zero false negatives) -> Min-Heap K-Way Merge Compaction into
/// strictly non-overlapping L1 SSTables with Tombstone reclamation.
/// Follows Distributed-System notes/06-leveldb-hbase.md §2–§4 (P162–P173).
/// </summary>
public sealed class LevelDbLsmEngine : ISimulationEngine
{
    public const string ScenarioIdValue = "lsm-tree-leveldb";
    public const int MemTableCapacity = 3;

    private readonly int _seed;
    private PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)> _queue = null!;
    private long _currentTimeMs;
    private long _nextQueueSeq;
    private long _nextEventSeq;
    private int _nextMessageNum;
    private int _nextLsmSeq;
    private int _nextSstableId;

    // Storage layers
    private readonly List<LsmEntry> _wal = [];
    private readonly SortedDictionary<int, LsmEntry> _memTable = new();
    private List<LsmEntry>? _immutableMemTable;
    private readonly List<SstableFile> _l0Files = [];
    private readonly List<SstableFile> _l1Files = [];

    // Sample cycling keys so interactive clicks showcase updates, overlaps, and Bloom skips cleanly
    private int _writeCursor;
    private int _readCursor;
    private static readonly (int Key, string Val)[] InteractiveWritePool =
    [
        (45, "val45"), (80, "val80"), (120, "val120"),
        (40, "val40_v2"), (15, "val15_v2"), (95, "val95"),
        (25, "val25"), (60, "val60"), (110, "val110")
    ];
    private static readonly int[] InteractiveReadPool = [999, 40, 777, 10, 555, 80];

    // Metrics
    private int _walAppends;
    private int _flushesCompleted;
    private int _compactionsCompleted;
    private int _bloomSkips;
    private int _diskReads;
    private int _tombstonesReclaimed;
    private int _messagesSent;
    private string? _lastActiveModuleId;

    private readonly Dictionary<string, MessageEntity> _inFlightMessages = new();
    private readonly List<EventRecord> _eventLog = [];
    private SimulationState _snapshot = null!;

    public LevelDbLsmEngine(int seed = 42)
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
            case LsmPutAction put:
            {
                int k;
                string v;
                if (put.ExplicitKey.HasValue)
                {
                    k = put.ExplicitKey.Value;
                    v = put.ExplicitValue ?? $"v{k}";
                }
                else
                {
                    var sample = InteractiveWritePool[_writeCursor % InteractiveWritePool.Length];
                    _writeCursor++;
                    k = sample.Key;
                    v = sample.Val;
                }
                EnqueueWork(_currentTimeMs + 15, new AppendWalWork(k, v, IsTombstone: false));
                break;
            }

            case LsmDeleteAction del:
            {
                var k = del.ExplicitKey ?? PickExistingKeyOrDefault();
                EnqueueWork(_currentTimeMs + 15, new AppendWalWork(k, "TOMBSTONE", IsTombstone: true));
                break;
            }

            case LsmGetAction get:
            {
                int k;
                if (get.ExplicitKey.HasValue)
                {
                    k = get.ExplicitKey.Value;
                }
                else
                {
                    k = InteractiveReadPool[_readCursor % InteractiveReadPool.Length];
                    _readCursor++;
                }
                EnqueueWork(_currentTimeMs + 15, new ReadKeyWork(k));
                break;
            }

            case LsmCompactAction:
                EnqueueWork(_currentTimeMs + 15, new RunCompactionWork());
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
                "Timeline finished. Try 'Put Key', 'Delete (Tombstone)', 'Get Key (Bloom Read)', or 'Compact L0 → L1'.");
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
        _nextLsmSeq = 0;
        _nextSstableId = 0;

        _wal.Clear();
        _memTable.Clear();
        _immutableMemTable = null;
        _l0Files.Clear();
        _l1Files.Clear();

        _writeCursor = 0;
        _readCursor = 0;
        _walAppends = 0;
        _flushesCompleted = 0;
        _compactionsCompleted = 0;
        _bloomSkips = 0;
        _diskReads = 0;
        _tombstonesReclaimed = 0;
        _messagesSent = 0;
        _lastActiveModuleId = null;

        _inFlightMessages.Clear();
        _eventLog.Clear();

        // Pre-populate 1 overlapping L0 SSTable [10..50] matching P172 example so user immediately sees L0 overlap on first flush!
        var seedEntries = new List<LsmEntry>
        {
            new(10, "val10", ++_nextLsmSeq, IsTombstone: false),
            new(30, "val30", ++_nextLsmSeq, IsTombstone: false),
            new(50, "val50", ++_nextLsmSeq, IsTombstone: false)
        };
        _l0Files.Add(CreateSstable(0, seedEntries));

        // Seed deterministic teaching timeline:
        // 3 sequential writes [40, 65, 90] -> triggers MemTable freeze & L0 flush ([40..90] overlaps [10..50]!)
        // followed by a Bloom-filtered Get(999) (zero disk I/O!) and Get(10) (disk hit)
        EnqueueWork(0, new AppendWalWork(40, "val40", IsTombstone: false));
        EnqueueWork(220, new AppendWalWork(65, "val65", IsTombstone: false));
        EnqueueWork(440, new AppendWalWork(90, "val90", IsTombstone: false));
        EnqueueWork(880, new ReadKeyWork(999));

        RebuildSnapshot();
    }

    private EventRecord ExecuteWork(ScheduledWork work) => work switch
    {
        AppendWalWork w => HandleAppendWal(w),
        InsertMemTableWork w => HandleInsertMemTable(w),
        FlushImmutableWork w => HandleFlushImmutable(w),
        ReadKeyWork w => HandleReadKey(w),
        RunCompactionWork => HandleRunCompaction(),
        _ => throw new InvalidOperationException($"Unsupported LSM work: {work.GetType().Name}")
    };

    private EventRecord HandleAppendWal(AppendWalWork w)
    {
        var seq = ++_nextLsmSeq;
        var entry = new LsmEntry(w.Key, w.Value, seq, w.IsTombstone);
        _wal.Add(entry);
        _walAppends++;

        SendMessage(MessageKind.WalWrite, "lsm-client", "lsm-wal", w.IsTombstone ? $"WAL DEL({w.Key})" : $"WAL Put({w.Key})", 75);
        _lastActiveModuleId = "lsm-wal-log";

        var op = w.IsTombstone ? $"Delete({w.Key}) [Tombstone]" : $"Put({w.Key}, {w.Value})";
        var evt = LogEvent(
            SimulationEventType.WalAppended,
            EventCategory.Protocol,
            "lsm-client",
            "lsm-wal",
            "lsm-wal-log",
            null,
            $"WAL O_APPEND seq#{seq}: {op} (0 random seeks)",
            $"LSM-Tree turns random updates into sequential disk appends (§2.1). {op} is logged sequentially in the WAL for crash durability before entering RAM.",
            new Dictionary<string, string>
            {
                ["seq"] = seq.ToString(),
                ["key"] = w.Key.ToString(),
                ["value"] = w.Value,
                ["walEntries"] = _wal.Count.ToString()
            });

        EnqueueWork(_currentTimeMs + 80, new InsertMemTableWork(entry, evt.Id));
        return evt;
    }

    private EventRecord HandleInsertMemTable(InsertMemTableWork w)
    {
        _memTable[w.Entry.Key] = w.Entry;
        SendMessage(MessageKind.ClientRequest, "lsm-client", "lsm-memtable", $"Mem k={w.Entry.Key}", 70);
        _lastActiveModuleId = "lsm-mem-active";

        var full = _memTable.Count >= MemTableCapacity;
        var evtType = w.Entry.IsTombstone ? SimulationEventType.TombstoneWritten : SimulationEventType.MemTableInserted;
        var summary = w.Entry.IsTombstone
            ? $"MemTable wrote TOMBSTONE for key {w.Entry.Key} (seq#{w.Entry.Sequence}, {_memTable.Count}/{MemTableCapacity})"
            : $"MemTable inserted key {w.Entry.Key}={w.Entry.Value} (seq#{w.Entry.Sequence}, {_memTable.Count}/{MemTableCapacity})";

        if (full)
        {
            _immutableMemTable = _memTable.Values.OrderBy(e => e.Key).ToList();
            _memTable.Clear();
            summary += " → FROZEN to Immutable MemTable!";
        }

        var evt = LogEvent(
            evtType,
            EventCategory.Protocol,
            "lsm-memtable",
            full ? "lsm-l0" : null,
            "lsm-mem-active",
            w.CauseEventId,
            summary,
            w.Entry.IsTombstone
                ? $"Because SSTables on disk are immutable, Delete({w.Entry.Key}) writes a Tombstone into MemTable instead of mutating old files. Compaction will reclaim old disk space later."
                : full
                    ? $"Active MemTable reached capacity ({MemTableCapacity} keys), froze instantly into Immutable MemTable, and allocated a fresh empty Active MemTable so foreground writes never block."
                    : $"Inserted key {w.Entry.Key} into the sorted in-memory Skip List MemTable without any disk seek.",
            new Dictionary<string, string>
            {
                ["key"] = w.Entry.Key.ToString(),
                ["seq"] = w.Entry.Sequence.ToString(),
                ["memTableFill"] = $"{_memTable.Count} / {MemTableCapacity}",
                ["frozeToImmutable"] = full.ToString()
            });

        if (full)
        {
            EnqueueWork(_currentTimeMs + 130, new FlushImmutableWork(evt.Id));
        }

        return evt;
    }

    private EventRecord HandleFlushImmutable(FlushImmutableWork w)
    {
        if (_immutableMemTable is null || _immutableMemTable.Count == 0)
        {
            return LogEvent(SimulationEventType.SstableFlushed, EventCategory.Protocol, "lsm-memtable", "lsm-l0", "lsm-mem-imm", w.CauseEventId,
                "No immutable MemTable pending flush", "", new Dictionary<string, string>());
        }

        var sst = CreateSstable(0, _immutableMemTable);
        _l0Files.Add(sst);
        _immutableMemTable = null;
        _wal.Clear(); // Old WAL segment safely truncated after flush!
        _flushesCompleted++;

        SendMessage(MessageKind.MemFlush, "lsm-memtable", "lsm-l0", $"Flush {sst.FileName} [{sst.MinKey}..{sst.MaxKey}]", 115);
        _lastActiveModuleId = "lsm-l0-files";

        return LogEvent(
            SimulationEventType.SstableFlushed,
            EventCategory.Protocol,
            "lsm-memtable",
            "lsm-l0",
            "lsm-l0-files",
            w.CauseEventId,
            $"Flushed Immutable MemTable → L0 {sst.FileName} [{sst.MinKey}..{sst.MaxKey}] + Bloom Filter (WAL truncated)",
            $"Background thread wrote a single sorted immutable SSTable ({sst.FileName}) sequentially to Level 0 with a bit-array Bloom Filter, then discarded the old WAL segment. Notice L0 files can have overlapping key ranges!",
            new Dictionary<string, string>
            {
                ["sstable"] = sst.FileName,
                ["range"] = $"[{sst.MinKey}..{sst.MaxKey}]",
                ["entries"] = sst.Entries.Count.ToString(),
                ["l0FileCount"] = _l0Files.Count.ToString()
            });
    }

    private EventRecord HandleReadKey(ReadKeyWork w)
    {
        // Step 1: Active MemTable (newest!)
        if (_memTable.TryGetValue(w.Key, out var memHit))
        {
            SendMessage(MessageKind.BloomRead, "lsm-client", "lsm-memtable", $"Get({w.Key}) RAM hit", 80);
            _lastActiveModuleId = "lsm-mem-active";
            return LogEvent(
                SimulationEventType.LsmReadResolved,
                EventCategory.Protocol,
                "lsm-memtable",
                "lsm-client",
                "lsm-mem-active",
                null,
                memHit.IsTombstone
                    ? $"Get({w.Key}) → NOT FOUND (Tombstone in Active MemTable · 0 Disk I/O)"
                    : $"Get({w.Key}) → '{memHit.Value}' (Hit in Active MemTable · 0 Disk I/O)",
                "Reads check newest-to-oldest: Active MemTable first, so hot recent writes and tombstones resolve immediately in RAM.",
                new Dictionary<string, string>
                {
                    ["key"] = w.Key.ToString(),
                    ["source"] = "Active MemTable (RAM)",
                    ["result"] = memHit.IsTombstone ? "NOT FOUND (Tombstone)" : memHit.Value,
                    ["diskReads"] = "0"
                });
        }

        // Step 2: Check L0 SSTables newest -> oldest using Bloom Filter first!
        var skippedByBloom = 0;
        var checkedDisk = 0;
        for (var i = _l0Files.Count - 1; i >= 0; i--)
        {
            var sst = _l0Files[i];
            if (!sst.Bloom.MayContain(w.Key))
            {
                skippedByBloom++;
                _bloomSkips++;
                continue;
            }

            // Bloom returned 1 -> must read SSTable from disk (could be true hit or rare false positive)
            checkedDisk++;
            _diskReads++;
            var found = sst.Entries.FirstOrDefault(e => e.Key == w.Key);
            if (found is not null)
            {
                SendMessage(MessageKind.BloomRead, "lsm-memtable", "lsm-l0", $"Get({w.Key}) → {sst.FileName}", 95);
                _lastActiveModuleId = "lsm-l0-bloom";
                return LogEvent(
                    SimulationEventType.LsmReadResolved,
                    EventCategory.Protocol,
                    "lsm-l0",
                    "lsm-client",
                    "lsm-l0-bloom",
                    null,
                    found.IsTombstone
                        ? $"Get({w.Key}) → NOT FOUND (Tombstone in {sst.FileName}; Bloom skipped {skippedByBloom} files)"
                        : $"Get({w.Key}) → '{found.Value}' (Found in L0 {sst.FileName}; Bloom skipped {skippedByBloom} files)",
                    $"Bloom Filter guaranteed zero false negatives: it skipped {skippedByBloom} irrelevant L0 SSTable(s) without disk I/O and located key {w.Key} in {sst.FileName}.",
                    new Dictionary<string, string>
                    {
                        ["key"] = w.Key.ToString(),
                        ["source"] = $"L0 {sst.FileName}",
                        ["result"] = found.IsTombstone ? "NOT FOUND (Tombstone)" : found.Value,
                        ["bloomSkipped"] = skippedByBloom.ToString(),
                        ["diskReads"] = checkedDisk.ToString()
                    });
            }
        }

        // Step 3: Check L1 non-overlapping SSTables (at most 1 range match!)
        foreach (var sst in _l1Files)
        {
            if (w.Key < sst.MinKey || w.Key > sst.MaxKey) continue;

            if (!sst.Bloom.MayContain(w.Key))
            {
                skippedByBloom++;
                _bloomSkips++;
                break;
            }

            checkedDisk++;
            _diskReads++;
            var found = sst.Entries.FirstOrDefault(e => e.Key == w.Key);
            if (found is not null)
            {
                SendMessage(MessageKind.BloomRead, "lsm-l0", "lsm-l1", $"Get({w.Key}) → {sst.FileName}", 95);
                _lastActiveModuleId = "lsm-l1-files";
                return LogEvent(
                    SimulationEventType.LsmReadResolved,
                    EventCategory.Protocol,
                    "lsm-l1",
                    "lsm-client",
                    "lsm-l1-files",
                    null,
                    $"Get({w.Key}) → '{found.Value}' (Found in disjoint L1 {sst.FileName}; Bloom skipped {skippedByBloom})",
                    $"Because L1 SSTables have strictly non-overlapping ranges, at most one L1 file ({sst.FileName}) ever needs to be checked.",
                    new Dictionary<string, string>
                    {
                        ["key"] = w.Key.ToString(),
                        ["source"] = $"L1 {sst.FileName}",
                        ["result"] = found.Value,
                        ["bloomSkipped"] = skippedByBloom.ToString(),
                        ["diskReads"] = checkedDisk.ToString()
                    });
            }
        }

        // Not found anywhere — highlight Bloom Filter zero-disk-I/O skip!
        SendMessage(MessageKind.BloomRead, "lsm-memtable", "lsm-l0", $"Bloom(k={w.Key}) = 0", 90);
        _lastActiveModuleId = "lsm-l0-bloom";

        return LogEvent(
            SimulationEventType.BloomFilterSkipped,
            EventCategory.Protocol,
            "lsm-l0",
            "lsm-client",
            "lsm-l0-bloom",
            null,
            $"Get({w.Key}) → NOT FOUND (Bloom Filter skipped {skippedByBloom} SSTable(s), {checkedDisk} disk read(s))",
            $"Bloom Filter bits returned 0 for key {w.Key}, proving with 100% certainty (zero false negatives, §3.2) that key {w.Key} is absent without wasting disk seeks.",
            new Dictionary<string, string>
            {
                ["key"] = w.Key.ToString(),
                ["result"] = "NOT FOUND",
                ["bloomSkipped"] = skippedByBloom.ToString(),
                ["diskReads"] = checkedDisk.ToString()
            });
    }

    private EventRecord HandleRunCompaction()
    {
        if (_l0Files.Count == 0)
        {
            _lastActiveModuleId = "lsm-comp-heap";
            return LogEvent(
                SimulationEventType.CompactionCompleted,
                EventCategory.Protocol,
                "lsm-compactor",
                "lsm-l1",
                "lsm-comp-heap",
                null,
                "Compaction skipped — L0 already empty (L1 ranges are already disjoint)",
                "Write more keys to flush new L0 SSTables before running L0 → L1 Compaction.",
                new Dictionary<string, string> { ["l0Files"] = "0", ["l1Files"] = _l1Files.Count.ToString() });
        }

        var inputCount = _l0Files.Count + _l1Files.Count;
        // Min-Heap K-Way Merge across all L0 + L1 sorted runs (§4.1 P173)
        var runs = _l0Files.Concat(_l1Files).Select(f => f.Entries).ToList();
        var heap = new PriorityQueue<(int RunIdx, int EntryIdx), (int Key, long NegSeq)>();
        for (var r = 0; r < runs.Count; r++)
        {
            if (runs[r].Count > 0)
            {
                heap.Enqueue((r, 0), (runs[r][0].Key, -runs[r][0].Sequence));
            }
        }

        var merged = new List<LsmEntry>();
        int? lastKey = null;
        var droppedStaleOrTomb = 0;

        while (heap.TryDequeue(out var item, out _))
        {
            var entry = runs[item.RunIdx][item.EntryIdx];
            if (item.EntryIdx + 1 < runs[item.RunIdx].Count)
            {
                var next = runs[item.RunIdx][item.EntryIdx + 1];
                heap.Enqueue((item.RunIdx, item.EntryIdx + 1), (next.Key, -next.Sequence));
            }

            if (lastKey == entry.Key)
            {
                // Older version shadowed by higher sequence number -> drop!
                droppedStaleOrTomb++;
                continue;
            }

            lastKey = entry.Key;
            if (entry.IsTombstone)
            {
                // Bottom-most level compaction reclaims Tombstone cleanly!
                _tombstonesReclaimed++;
                droppedStaleOrTomb++;
                continue;
            }

            merged.Add(entry);
        }

        // Partition merged sorted stream into strictly NON-OVERLAPPING L1 SSTables (chunk size 3)
        _l0Files.Clear();
        _l1Files.Clear();
        const int chunkSize = 3;
        for (var i = 0; i < merged.Count; i += chunkSize)
        {
            var slice = merged.Skip(i).Take(chunkSize).ToList();
            _l1Files.Add(CreateSstable(1, slice));
        }

        _compactionsCompleted++;
        SendMessage(MessageKind.CompactMerge, "lsm-l0", "lsm-compactor", $"K={inputCount} Merge", 90);
        SendMessage(MessageKind.CompactMerge, "lsm-compactor", "lsm-l1", $"{_l1Files.Count} Disjoint L1", 115);
        _lastActiveModuleId = "lsm-comp-heap";

        var rangesDesc = _l1Files.Count == 0
            ? "empty"
            : string.Join(", ", _l1Files.Select(f => $"[{f.MinKey}..{f.MaxKey}]"));

        return LogEvent(
            SimulationEventType.CompactionCompleted,
            EventCategory.Protocol,
            "lsm-compactor",
            "lsm-l1",
            "lsm-comp-heap",
            null,
            $"Min-Heap K-Way Compaction (K={inputCount}) → {_l1Files.Count} disjoint L1 files ({rangesDesc}); reclaimed {droppedStaleOrTomb} old/tombstone entries",
            $"Compaction merged {inputCount} overlapping SSTables via a K-way Min-Heap (O(log K) per key, §4.1), discarded {droppedStaleOrTomb} shadowed versions & tombstones, and produced strictly non-overlapping L1 ranges.",
            new Dictionary<string, string>
            {
                ["inputFiles"] = inputCount.ToString(),
                ["outputL1Files"] = _l1Files.Count.ToString(),
                ["l1Ranges"] = rangesDesc,
                ["reclaimedEntries"] = droppedStaleOrTomb.ToString()
            });
    }

    private int PickExistingKeyOrDefault()
    {
        if (_memTable.Count > 0) return _memTable.Keys.First();
        if (_l0Files.Count > 0 && _l0Files[0].Entries.Count > 0) return _l0Files[0].Entries[0].Key;
        if (_l1Files.Count > 0 && _l1Files[0].Entries.Count > 0) return _l1Files[0].Entries[0].Key;
        return 40;
    }

    private SstableFile CreateSstable(int level, List<LsmEntry> sortedEntries)
    {
        var ordered = sortedEntries.OrderBy(e => e.Key).ToList();
        var bloom = new SimpleBloomFilter();
        foreach (var e in ordered)
        {
            bloom.Add(e.Key);
        }

        var id = ++_nextSstableId;
        return new SstableFile($"L{level}-{id:00}.sst", level, ordered[0].Key, ordered[^1].Key, ordered, bloom);
    }

    private void SendMessage(MessageKind kind, string src, string dst, string label, int latencyMs)
    {
        var id = $"lsm-msg-{++_nextMessageNum}";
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
            $"lsm-evt-{seq:0000}",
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
            Id: "lsm-client",
            Name: "KV Client",
            Role: NodeRole.Client,
            Health: NodeHealthStatus.Healthy,
            Capacity: 1,
            ActiveTaskCount: 0,
            StatusSummary: $"Writes: {_walAppends} · Bloom Skips: {_bloomSkips}",
            PlainDescription: "Issues Put(k,v), Delete(k) tombstones, and Get(k) lookups against the LevelDB LSM-Tree.",
            GridX: -3.4,
            GridY: 0.0,
            Modules:
            [
                new ModuleState(
                    "lsm-client-api", "lsm-client", "KV API", "Put / Delete / Get",
                    "Sends foreground writes (sequential WAL + MemTable) and reads (MemTable → L0 Bloom → L1).",
                    ModuleStatus.Healthy,
                    0.0, 0.0,
                    [$"Total writes: {_walAppends}", $"Bloom Filter skips: {_bloomSkips}", $"Disk SSTable reads: {_diskReads}"],
                    new Dictionary<string, string>
                    {
                        ["Writes"] = _walAppends.ToString(),
                        ["Bloom Skips"] = _bloomSkips.ToString(),
                        ["Disk Reads"] = _diskReads.ToString()
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var walNode = new NodeState(
            Id: "lsm-wal",
            Name: "WAL (Append)",
            Role: NodeRole.StorageNode,
            Health: _lastActiveModuleId == "lsm-wal-log" ? NodeHealthStatus.Processing : NodeHealthStatus.Healthy,
            Capacity: MemTableCapacity,
            ActiveTaskCount: _wal.Count,
            StatusSummary: $"O_APPEND · {_wal.Count} rec",
            PlainDescription: "Sequential Write-Ahead Log on disk. Records every Put/Delete with zero random seeks and is truncated safely after Immutable MemTable flushes to L0 (§2.1–2.2).",
            GridX: -0.8,
            GridY: -2.6,
            Modules:
            [
                new ModuleState(
                    "lsm-wal-log", "lsm-wal", "Append Log", "Sequential Durability",
                    "Stores unflushed writes sequentially so MemTable can be reconstructed after a crash.",
                    _lastActiveModuleId == "lsm-wal-log" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    _wal.Count == 0
                        ? ["Truncated cleanly after L0 flush"]
                        : _wal.Select(e => $"seq#{e.Sequence}: k={e.Key} → {e.Value}").ToList(),
                    new Dictionary<string, string>
                    {
                        ["Buffered WAL Records"] = _wal.Count.ToString(),
                        ["Total Appends"] = _walAppends.ToString()
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var memNode = new NodeState(
            Id: "lsm-memtable",
            Name: "MemTable (RAM)",
            Role: NodeRole.Process,
            Health: _immutableMemTable is not null ? NodeHealthStatus.Processing : NodeHealthStatus.Healthy,
            Capacity: MemTableCapacity,
            ActiveTaskCount: _memTable.Count,
            StatusSummary: _immutableMemTable is not null
                ? $"Flushing Imm ({_immutableMemTable.Count}) · Mem {_memTable.Count}/{MemTableCapacity}"
                : $"Skip List {_memTable.Count}/{MemTableCapacity}",
            PlainDescription: "Sorted in-memory Skip List (capacity M=3). When full, instantly freezes into an Immutable MemTable for sequential background flush to L0 (§2.1, §2.3).",
            GridX: -0.4,
            GridY: 0.4,
            Modules:
            [
                new ModuleState(
                    "lsm-mem-active", "lsm-memtable", "Active MemTable", "Sorted Skip List",
                    "Accepts foreground Put/Delete writes in RAM sorted by key.",
                    _lastActiveModuleId == "lsm-mem-active" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    _memTable.Count == 0
                        ? ["Empty — ready for next Put/Delete"]
                        : _memTable.Values.Select(e => $"k={e.Key} → {(e.IsTombstone ? "🪦 TOMBSTONE" : e.Value)} (#{e.Sequence})").ToList(),
                    new Dictionary<string, string>
                    {
                        ["Active Fill"] = $"{_memTable.Count} / {MemTableCapacity}",
                        ["Flushes Completed"] = _flushesCompleted.ToString()
                    }),
                new ModuleState(
                    "lsm-mem-imm", "lsm-memtable", "Immutable Slot", "Freeze Buffer",
                    "Read-only snapshot waiting for sequential background flush to L0 SSTable.",
                    _immutableMemTable is not null ? ModuleStatus.Processing : ModuleStatus.Idle,
                    2.8, 0.0,
                    _immutableMemTable is null
                        ? ["Idle — no pending flush"]
                        : _immutableMemTable.Select(e => $"Frozen k={e.Key} → {e.Value}").ToList(),
                    new Dictionary<string, string> { ["Pending Flush"] = _immutableMemTable is not null ? "Yes" : "No" })
            ],
            InternalLinks:
            [
                new ModuleLink("lsm-ml1", "lsm-mem-active", "lsm-mem-imm", "Freeze at M=3")
            ],
            InboxItems: [],
            OutboxItems: []);

        var l0Node = new NodeState(
            Id: "lsm-l0",
            Name: "L0 SSTables",
            Role: NodeRole.StorageNode,
            Health: _l0Files.Count >= 2 ? NodeHealthStatus.Suspected : NodeHealthStatus.Healthy,
            Capacity: 4,
            ActiveTaskCount: _l0Files.Count,
            StatusSummary: $"{_l0Files.Count} file(s) · Overlap OK",
            PlainDescription: "Level 0 immutable SSTables flushed directly from MemTable. Key ranges can overlap across L0 files, so each file carries a Bloom Filter (zero false negatives) to skip irrelevant disk reads (§3.1–3.2).",
            GridX: 2.6,
            GridY: -1.6,
            Modules:
            [
                new ModuleState(
                    "lsm-l0-files", "lsm-l0", "L0 SSTable Files", "Overlapping Runs",
                    "Immutable sorted files on disk flushed sequentially from RAM.",
                    _lastActiveModuleId == "lsm-l0-files" ? ModuleStatus.Processing : (_l0Files.Count >= 2 ? ModuleStatus.Suspected : ModuleStatus.Healthy),
                    0.0, 0.0,
                    _l0Files.Count == 0
                        ? ["L0 empty — compacted to L1"]
                        : _l0Files.Select(f => $"{f.FileName}: [{f.MinKey}..{f.MaxKey}] ({f.Entries.Count} keys)").ToList(),
                    new Dictionary<string, string>
                    {
                        ["L0 File Count"] = _l0Files.Count.ToString(),
                        ["Overlap Rule"] = "Allowed (must check newest→oldest)"
                    }),
                new ModuleState(
                    "lsm-l0-bloom", "lsm-l0", "Bloom Filters", "Zero False Negatives",
                    "Per-SSTable 64-bit Bloom Filters (k=3 hashes): returning 0 proves a key is absent with zero disk I/O (§3.2).",
                    _lastActiveModuleId == "lsm-l0-bloom" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    2.8, 0.0,
                    [$"Disk reads saved by Bloom: {_bloomSkips}", $"False Negatives: 0 (Guaranteed)"],
                    new Dictionary<string, string>
                    {
                        ["Bloom Skips"] = _bloomSkips.ToString(),
                        ["False Negatives"] = "0 (Strict)"
                    })
            ],
            InternalLinks:
            [
                new ModuleLink("lsm-l0l1", "lsm-l0-bloom", "lsm-l0-files", "If 1 → Disk Read")
            ],
            InboxItems: [],
            OutboxItems: []);

        var compNode = new NodeState(
            Id: "lsm-compactor",
            Name: "Compactor",
            Role: NodeRole.ZooKeeperNode,
            Health: _lastActiveModuleId == "lsm-comp-heap" ? NodeHealthStatus.Processing : NodeHealthStatus.Healthy,
            Capacity: 1,
            ActiveTaskCount: _compactionsCompleted,
            StatusSummary: $"Min-Heap · {_compactionsCompleted} run(s)",
            PlainDescription: "Background Min-Heap K-Way Merge engine (§4.1 P172–P173). Merges overlapping L0 files into disjoint L1 ranges while discarding shadowed versions and reclaimed tombstones.",
            GridX: 2.6,
            GridY: 2.2,
            Modules:
            [
                new ModuleState(
                    "lsm-comp-heap", "lsm-compactor", "Min-Heap K-Way", "O(log K) Merge",
                    "Maintains one head element per SSTable stream in a Min-Heap to merge arbitrarily large files in bounded RAM.",
                    _lastActiveModuleId == "lsm-comp-heap" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    [$"Compactions run: {_compactionsCompleted}", $"Tombstones reclaimed: {_tombstonesReclaimed}"],
                    new Dictionary<string, string>
                    {
                        ["Compactions"] = _compactionsCompleted.ToString(),
                        ["Tombstones Reclaimed"] = _tombstonesReclaimed.ToString()
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var l1Node = new NodeState(
            Id: "lsm-l1",
            Name: "L1 SSTables",
            Role: NodeRole.StorageNode,
            Health: _lastActiveModuleId == "lsm-l1-files" ? NodeHealthStatus.Processing : NodeHealthStatus.Healthy,
            Capacity: 4,
            ActiveTaskCount: _l1Files.Count,
            StatusSummary: _l1Files.Count == 0
                ? "0 files · Run Compact"
                : $"{_l1Files.Count} disjoint file(s)",
            PlainDescription: "Level 1 compacted SSTables with strictly non-overlapping key ranges ([min..max]), so point lookups check at most one L1 file (§4.1).",
            GridX: 5.4,
            GridY: 0.2,
            Modules:
            [
                new ModuleState(
                    "lsm-l1-files", "lsm-l1", "Disjoint L1 Files", "Non-Overlapping",
                    "Every L1 SSTable covers a strictly disjoint key range produced by K-Way Merge Compaction.",
                    _lastActiveModuleId == "lsm-l1-files" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                    0.0, 0.0,
                    _l1Files.Count == 0
                        ? ["No L1 SSTables yet — click 'Compact L0 → L1'"]
                        : _l1Files.Select(f => $"{f.FileName}: [{f.MinKey}..{f.MaxKey}] ({string.Join(", ", f.Entries.Select(e => $"{e.Key}={e.Value}"))})").ToList(),
                    new Dictionary<string, string>
                    {
                        ["L1 File Count"] = _l1Files.Count.ToString(),
                        ["Overlap Guarantee"] = "Strictly Disjoint"
                    })
            ],
            InternalLinks: [],
            InboxItems: [],
            OutboxItems: []);

        var nodes = new List<NodeState> { clientNode, walNode, memNode, l0Node, compNode, l1Node };

        var links = new List<LinkState>
        {
            new("lsm-e1", "lsm-client", "lsm-wal", 75, "O_APPEND"),
            new("lsm-e2", "lsm-client", "lsm-memtable", 70, "Put / Get"),
            new("lsm-e3", "lsm-memtable", "lsm-l0", 115, "Flush L0"),
            new("lsm-e4", "lsm-l0", "lsm-compactor", 90, "K-Way In"),
            new("lsm-e5", "lsm-compactor", "lsm-l1", 115, "Disjoint L1"),
            new("lsm-e6", "lsm-l0", "lsm-l1", 95, "Read Path", IsHeartbeatChannel: true)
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
            "Ch 06 · LevelDB LSM-Tree (WAL, Bloom & Compaction)",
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
                QueueDepth: _l0Files.Count,
                PendingTasks: _memTable.Count,
                RunningTasks: _l1Files.Count,
                CompletedTasks: _compactionsCompleted,
                DispatchedTasks: _walAppends,
                RetryCount: _diskReads,
                MessagesSent: _messagesSent,
                MessagesDropped: 0,
                StaleResultsIgnored: _bloomSkips,
                LastJobDurationMs: null,
                ArmedDelayCount: 0,
                ArmedDropCount: 0));
    }

    public sealed class SimpleBloomFilter
    {
        private ulong _bits; // 64-bit array, k=3 deterministic hash functions -> 0 false negatives!

        public void Add(int key)
        {
            _bits |= 1UL << Hash(key, 17);
            _bits |= 1UL << Hash(key, 31);
            _bits |= 1UL << Hash(key, 73);
        }

        public bool MayContain(int key)
        {
            return ((_bits & (1UL << Hash(key, 17))) != 0)
                && ((_bits & (1UL << Hash(key, 31))) != 0)
                && ((_bits & (1UL << Hash(key, 73))) != 0);
        }

        private static int Hash(int key, int mult)
        {
            unchecked
            {
                var h = (uint)(key * mult ^ (key >> 3) ^ (mult * 2654435761u));
                return (int)(h % 64u);
            }
        }
    }

    private sealed record LsmEntry(int Key, string Value, long Sequence, bool IsTombstone);

    private sealed record SstableFile(
        string FileName,
        int Level,
        int MinKey,
        int MaxKey,
        List<LsmEntry> Entries,
        SimpleBloomFilter Bloom);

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

    private sealed record AppendWalWork(int Key, string Value, bool IsTombstone) : ScheduledWork;
    private sealed record InsertMemTableWork(LsmEntry Entry, string CauseEventId) : ScheduledWork;
    private sealed record FlushImmutableWork(string CauseEventId) : ScheduledWork;
    private sealed record ReadKeyWork(int Key) : ScheduledWork;
    private sealed record RunCompactionWork : ScheduledWork;
}
