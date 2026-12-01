using System.Security.Cryptography;
using System.Text;
using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Chapter 09 — Pure C# deterministic discrete-event simulation engine for Blockchain Foundations:
/// Real SHA-256 Proof-of-Work ("00" leading-zero target, asymmetric mining vs 1-hash verification),
/// Hash-linked chain propagation, simultaneous competing PoW Forks resolved by the Longest-Chain Rule,
/// and cryptographic rejection &amp; isolation of tampered blocks.
/// Follows Distributed-System notes/09-blockchain-foundations.md §3 (P251–P260).
/// </summary>
public sealed class BlockchainPowEngine : ISimulationEngine
{
    public const string ScenarioIdValue = "blockchain-pow-fork";
    public const string DifficultyPrefix = "00"; // Exact P252 teaching target ("00...")

    private readonly int _seed;
    private PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)> _queue = null!;
    private long _currentTimeMs;
    private long _nextQueueSeq;
    private long _nextEventSeq;
    private int _nextMessageNum;
    private int _nextTxNum;

    // Canonical block store (blockId -> Block)
    private readonly Dictionary<string, PowBlock> _blocks = new();
    private readonly List<ChainNodeEntity> _nodes = [];
    private readonly Dictionary<string, ChainNodeEntity> _nodeMap = new();

    // Metrics
    private int _blocksMinedCount;
    private int _forksDetectedCount;
    private int _reorgsCompletedCount;
    private int _tamperedRejectedCount;
    private int _messagesSent;
    private string? _lastActiveModuleId;

    private readonly Dictionary<string, MessageEntity> _inFlightMessages = new();
    private readonly List<EventRecord> _eventLog = [];
    private SimulationState _snapshot = null!;

    public BlockchainPowEngine(int seed = 42)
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
            case MinePowBlockAction mine:
                var minerId = _nodeMap.ContainsKey(mine.MinerId) ? mine.MinerId : "bc-miner-a";
                EnqueueWork(_currentTimeMs + 15, new MineBlockWork(minerId, BranchTag: minerId == "bc-miner-a" ? "A" : "B", PropagateToAll: true));
                break;

            case TriggerPowForkAction:
                // Simultaneously mine competing blocks at the same height on Miner A and Miner B!
                EnqueueWork(_currentTimeMs + 15, new CreateSimultaneousForkWork());
                break;

            case BroadcastTamperedBlockAction:
                EnqueueWork(_currentTimeMs + 15, new BroadcastTamperedWork());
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
                "Timeline finished. Try 'Mine Block (Miner A)', 'Trigger PoW Fork', 'Broadcast Tampered', or 'Extend Miner B'.");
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

        _blocks.Clear();
        _nodes.Clear();
        _nodeMap.Clear();

        var genesis = new PowBlock(
            Id: "B0",
            Height: 0,
            ParentId: null,
            PrevHash: "00000000",
            TxSummary: "Genesis",
            Nonce: 0,
            Hash: "0000gen0",
            MinerId: "genesis");
        _blocks[genesis.Id] = genesis;

        var defs = new (string Id, string Name, NodeRole Role, double Gx, double Gy)[]
        {
            ("bc-miner-a", "Miner A",         NodeRole.ZooKeeperNode, -3.0, -1.6),
            ("bc-miner-b", "Miner B",         NodeRole.ZooKeeperNode,  2.6, -1.6),
            ("bc-node-1",  "Full Node 1",     NodeRole.PeerNode,      -0.2,  0.4),
            ("bc-node-2",  "Full Node 2",     NodeRole.PeerNode,      -2.4,  2.8),
            ("bc-rogue",   "Node C (Tamper)", NodeRole.StorageNode,    2.6,  2.6)
        };

        foreach (var d in defs)
        {
            var n = new ChainNodeEntity(d.Id, d.Name, d.Role, d.Gx, d.Gy, genesis.Id);
            _nodes.Add(n);
            _nodeMap[n.Id] = n;
        }

        _blocksMinedCount = 0;
        _forksDetectedCount = 0;
        _reorgsCompletedCount = 0;
        _tamperedRejectedCount = 0;
        _messagesSent = 0;
        _lastActiveModuleId = null;

        _inFlightMessages.Clear();
        _eventLog.Clear();

        // Seed deterministic teaching timeline:
        // 1) Miner A mines real SHA-256 "00..." Block #1 and gossips to network
        // 2) Competing PoW Fork at Height 2 (Miner A mines B2A while Miner B mines B2B)
        // 3) Miner A extends B2A -> B3A (Height 3), resolving the fork via Longest-Chain Rule!
        EnqueueWork(0, new MineBlockWork("bc-miner-a", "A", PropagateToAll: true));
        EnqueueWork(340, new CreateSimultaneousForkWork());
        EnqueueWork(760, new MineBlockWork("bc-miner-a", "A", PropagateToAll: true));

        RebuildSnapshot();
    }

    public static string ComputeBlockHash(int height, string prevHash, string txSummary, int nonce)
    {
        var raw = $"{height}|{prevHash}|{txSummary}|{nonce}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes)[..12].ToLowerInvariant();
    }

    public static (int Nonce, string Hash, int Attempts) SolveProofOfWork(int height, string prevHash, string txSummary)
    {
        for (var nonce = 1; nonce < 100_000; nonce++)
        {
            var hash = ComputeBlockHash(height, prevHash, txSummary, nonce);
            if (hash.StartsWith(DifficultyPrefix, StringComparison.Ordinal))
            {
                return (nonce, hash, nonce);
            }
        }
        throw new InvalidOperationException("PoW search exhausted.");
    }

    public static bool VerifyBlockPow(PowBlock block, PowBlock? parent)
    {
        if (block.Height == 0) return true;
        if (parent is null) return false;
        if (block.PrevHash != parent.Hash) return false;
        var recomputed = ComputeBlockHash(block.Height, block.PrevHash, block.TxSummary, block.Nonce);
        return recomputed == block.Hash && block.Hash.StartsWith(DifficultyPrefix, StringComparison.Ordinal);
    }

    private EventRecord ExecuteWork(ScheduledWork work) => work switch
    {
        MineBlockWork w => HandleMineBlock(w),
        DeliverBlockWork w => HandleDeliverBlock(w),
        CreateSimultaneousForkWork => HandleSimultaneousFork(),
        BroadcastTamperedWork => HandleBroadcastTampered(),
        _ => throw new InvalidOperationException($"Unsupported Blockchain work: {work.GetType().Name}")
    };

    private EventRecord HandleMineBlock(MineBlockWork w)
    {
        var miner = _nodeMap[w.MinerId];
        var parent = _blocks[miner.TipBlockId];
        var nextHeight = parent.Height + 1;
        var tx = $"Tx#{++_nextTxNum} (5 ETH)";
        var (nonce, hash, attempts) = SolveProofOfWork(nextHeight, parent.Hash, tx);
        var blockId = $"B{nextHeight}{w.BranchTag}";
        if (_blocks.ContainsKey(blockId))
        {
            blockId = $"B{nextHeight}{w.BranchTag}_{_blocksMinedCount + 1}";
        }

        var block = new PowBlock(blockId, nextHeight, parent.Id, parent.Hash, tx, nonce, hash, miner.Id);
        _blocks[block.Id] = block;
        miner.TipBlockId = block.Id;
        _blocksMinedCount++;
        _lastActiveModuleId = $"{miner.Id}-pow";

        var evt = LogEvent(
            SimulationEventType.BlockMinedPow,
            EventCategory.Protocol,
            miner.Id,
            "bc-node-1",
            $"{miner.Id}-pow",
            null,
            $"{miner.Name} mined {block.Id} (Height {nextHeight}): Nonce={nonce} → SHA256={hash} ({attempts} tries)",
            $"{miner.Name} brute-forced {attempts} SHA-256 hashes until finding Nonce={nonce} whose hash '{hash}' starts with '{DifficultyPrefix}' (§3.1 P252). Peers can now verify it in just 1 hash!",
            new Dictionary<string, string>
            {
                ["blockId"] = block.Id,
                ["height"] = nextHeight.ToString(),
                ["prevHash"] = parent.Hash,
                ["nonce"] = nonce.ToString(),
                ["sha256"] = hash,
                ["tx"] = tx
            });

        if (w.PropagateToAll)
        {
            var targets = _nodes.Where(n => n.Id != miner.Id && n.Id != "bc-rogue").Select(n => n.Id).ToList();
            foreach (var t in targets)
            {
                SendMessage(MessageKind.BlockGossip, miner.Id, t, $"{block.Id} (h={nextHeight})", 115);
            }
            EnqueueWork(_currentTimeMs + 120, new DeliverBlockWork(miner.Id, block.Id, targets, evt.Id));
        }

        return evt;
    }

    private EventRecord HandleSimultaneousFork()
    {
        var minerA = _nodeMap["bc-miner-a"];
        var minerB = _nodeMap["bc-miner-b"];

        // Pick common highest tip so both miners create competing blocks at the exact same height!
        var baseTip = _blocks[minerA.TipBlockId].Height >= _blocks[minerB.TipBlockId].Height
            ? _blocks[minerA.TipBlockId]
            : _blocks[minerB.TipBlockId];

        var nextH = baseTip.Height + 1;
        var txA = $"Tx#{++_nextTxNum} (A→X)";
        var txB = $"Tx#{++_nextTxNum} (B→Y)";
        var (nonceA, hashA, _) = SolveProofOfWork(nextH, baseTip.Hash, txA);
        var (nonceB, hashB, _) = SolveProofOfWork(nextH, baseTip.Hash, txB);

        var idA = _blocks.ContainsKey($"B{nextH}A") ? $"B{nextH}A_{_blocksMinedCount + 1}" : $"B{nextH}A";
        var idB = _blocks.ContainsKey($"B{nextH}B") ? $"B{nextH}B_{_blocksMinedCount + 2}" : $"B{nextH}B";

        var blockA = new PowBlock(idA, nextH, baseTip.Id, baseTip.Hash, txA, nonceA, hashA, minerA.Id);
        var blockB = new PowBlock(idB, nextH, baseTip.Id, baseTip.Hash, txB, nonceB, hashB, minerB.Id);
        _blocks[blockA.Id] = blockA;
        _blocks[blockB.Id] = blockB;

        minerA.TipBlockId = blockA.Id;
        minerB.TipBlockId = blockB.Id;
        _nodeMap["bc-node-2"].TipBlockId = blockA.Id; // Half network sees A first
        _nodeMap["bc-node-1"].TipBlockId = blockB.Id; // Other half sees B first
        _blocksMinedCount += 2;
        _forksDetectedCount++;

        SendMessage(MessageKind.BlockGossip, minerA.Id, "bc-node-2", $"Fork {blockA.Id} (h={nextH})", 110);
        SendMessage(MessageKind.BlockGossip, minerB.Id, "bc-node-1", $"Fork {blockB.Id} (h={nextH})", 110);
        _lastActiveModuleId = "bc-node-1-chain";

        return LogEvent(
            SimulationEventType.ChainForkDetected,
            EventCategory.Faults,
            "bc-miner-a",
            "bc-miner-b",
            "bc-node-1-chain",
            null,
            $"PoW Fork at Height {nextH}! Miner A mined {blockA.Id} ({hashA[..6]}..) while Miner B mined {blockB.Id} ({hashB[..6]}..)",
            $"Both {blockA.Id} and {blockB.Id} have valid '{DifficultyPrefix}' PoW on parent {baseTip.Id}. The network temporarily splits (Node 2 holds {blockA.Id}, Node 1 holds {blockB.Id}) until one branch grows strictly longer (§3.3).",
            new Dictionary<string, string>
            {
                ["forkHeight"] = nextH.ToString(),
                ["branchA"] = $"{blockA.Id} (Nonce {nonceA}, {hashA})",
                ["branchB"] = $"{blockB.Id} (Nonce {nonceB}, {hashB})",
                ["resolutionRule"] = "Longest Valid Chain wins"
            });
    }

    private EventRecord HandleDeliverBlock(DeliverBlockWork w)
    {
        var block = _blocks[w.BlockId];
        var parent = block.ParentId is not null && _blocks.TryGetValue(block.ParentId, out var p) ? p : null;
        var valid = VerifyBlockPow(block, parent);
        if (!valid)
        {
            _tamperedRejectedCount++;
            return LogEvent(SimulationEventType.TamperedBlockRejected, EventCategory.Faults, "bc-node-1", w.SenderId, "bc-node-1-chain", w.CauseEventId,
                $"Rejected invalid block {block.Id}", "PoW or parent hash failed verification.", new Dictionary<string, string>());
        }

        var reorgedNodes = new List<string>();
        var orphanedTips = new List<string>();

        foreach (var targetId in w.TargetIds)
        {
            var node = _nodeMap[targetId];
            var currTip = _blocks[node.TipBlockId];

            // Longest-Chain Rule (§3.3): switch ONLY if incoming valid chain is strictly longer!
            if (block.Height > currTip.Height)
            {
                // Detect whether this was a fork reorg (currTip is not an ancestor of block)
                if (!IsAncestor(currTip.Id, block.Id))
                {
                    reorgedNodes.Add(node.Name);
                    if (!orphanedTips.Contains(currTip.Id)) orphanedTips.Add(currTip.Id);
                }
                node.TipBlockId = block.Id;
            }
        }

        _lastActiveModuleId = "bc-node-1-chain";

        if (reorgedNodes.Count > 0)
        {
            _reorgsCompletedCount++;
            return LogEvent(
                SimulationEventType.LongestChainReorg,
                EventCategory.Protocol,
                "bc-node-1",
                null,
                "bc-node-1-chain",
                w.CauseEventId,
                $"Longest-Chain Reorg to {block.Id} (Height {block.Height}): {string.Join(", ", reorgedNodes)} orphaned [{string.Join(", ", orphanedTips)}]",
                $"All honest peers verified {block.Id} in 1 SHA-256 hash and adopted the strictly longer chain (Height {block.Height}), resolving the fork and discarding shorter orphan block(s) [{string.Join(", ", orphanedTips)}] (§3.3).",
                new Dictionary<string, string>
                {
                    ["winningTip"] = $"{block.Id} (Height {block.Height})",
                    ["reorgedNodes"] = string.Join(", ", reorgedNodes),
                    ["orphanedBlocks"] = string.Join(", ", orphanedTips)
                });
        }

        return LogEvent(
            SimulationEventType.BlockAcceptedGossip,
            EventCategory.Protocol,
            "bc-node-1",
            null,
            "bc-node-1-chain",
            w.CauseEventId,
            $"Peers verified {block.Id} (1-hash SHA-256 OK) → Network synced at Height {block.Height}",
            $"Honest nodes confirmed SHA256(header + {block.Nonce}) = {block.Hash} starts with '{DifficultyPrefix}' and links to {block.ParentId}, advancing their local height to {block.Height}.",
            new Dictionary<string, string>
            {
                ["blockId"] = block.Id,
                ["height"] = block.Height.ToString(),
                ["verifiedHash"] = block.Hash
            });
    }

    private EventRecord HandleBroadcastTampered()
    {
        var honestTip = _blocks[_nodeMap["bc-node-1"].TipBlockId];
        var tamperedTx = "TAMPERED: Alice→Mallory 999 ETH";
        // Rogue Node C alters transaction WITHOUT re-solving PoW -> hash does NOT start with "00"!
        var brokenHash = ComputeBlockHash(honestTip.Height, honestTip.PrevHash, tamperedTx, nonce: 1);
        if (brokenHash.StartsWith(DifficultyPrefix, StringComparison.Ordinal))
        {
            brokenHash = "ff" + brokenHash[2..]; // Ensure tampered hash violates PoW target
        }

        _tamperedRejectedCount++;
        SendMessage(MessageKind.TamperedBlock, "bc-rogue", "bc-node-1", $"BAD {brokenHash[..6]}..", 110);
        _nodeMap["bc-rogue"].TamperStrikes++;
        _lastActiveModuleId = "bc-node-1-verify";

        return LogEvent(
            SimulationEventType.TamperedBlockRejected,
            EventCategory.Faults,
            "bc-node-1",
            "bc-rogue",
            "bc-node-1-verify",
            null,
            $"Cryptographically REJECTED tampered block from Node C: SHA256={brokenHash} (fails '{DifficultyPrefix}' target / breaks chain!)",
            $"Exact P258 tampering defense (§3.3): Node C modified a transaction ('{tamperedTx}'), changing its SHA-256 hash to '{brokenHash}'. Honest nodes immediately rejected the invalid block in 1 hash and isolated Node C — tampering never creates a valid fork!",
            new Dictionary<string, string>
            {
                ["attacker"] = "Node C (Tamper)",
                ["tamperedTx"] = tamperedTx,
                ["computedHash"] = brokenHash,
                ["requiredPrefix"] = $"'{DifficultyPrefix}' (FAILED)",
                ["action"] = "Rejected & Isolated"
            });
    }

    private bool IsAncestor(string candidateAncestorId, string descendantId)
    {
        var curr = descendantId;
        var guard = 0;
        while (curr is not null && guard++ < 200)
        {
            if (curr == candidateAncestorId) return true;
            curr = _blocks.TryGetValue(curr, out var b) ? b.ParentId : null;
        }
        return false;
    }

    private List<PowBlock> TraceChain(string tipId)
    {
        var chain = new List<PowBlock>();
        var curr = tipId;
        var guard = 0;
        while (curr is not null && _blocks.TryGetValue(curr, out var b) && guard++ < 200)
        {
            chain.Add(b);
            curr = b.ParentId;
        }
        chain.Reverse();
        return chain;
    }

    private void SendMessage(MessageKind kind, string src, string dst, string label, int latencyMs)
    {
        var id = $"bc-msg-{++_nextMessageNum}";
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
            $"bc-evt-{seq:0000}",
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
        var maxHeight = _nodes.Where(n => n.Id != "bc-rogue").Max(n => _blocks[n.TipBlockId].Height);
        var distinctTipsAtMax = _nodes
            .Where(n => n.Id != "bc-rogue" && _blocks[n.TipBlockId].Height == maxHeight)
            .Select(n => n.TipBlockId)
            .Distinct()
            .Count();
        var forkActive = distinctTipsAtMax > 1;

        var nodeStates = new List<NodeState>(_nodes.Count);
        foreach (var n in _nodes)
        {
            var tip = _blocks[n.TipBlockId];
            var chain = TraceChain(tip.Id);
            var isRogue = n.Id == "bc-rogue";
            var isMiner = n.Id is "bc-miner-a" or "bc-miner-b";

            var summary = isRogue
                ? (n.TamperStrikes > 0 ? $"ISOLATED · {n.TamperStrikes} rejected" : "Adversary · Ready")
                : forkActive
                    ? $"FORK h={tip.Height} · Tip {tip.Id}"
                    : isMiner
                        ? $"LEADER h={tip.Height} · {tip.Id} ({tip.Hash[..6]})"
                        : $"Height {tip.Height} · Tip {tip.Id}";

            var health = isRogue && n.TamperStrikes > 0
                ? NodeHealthStatus.Failed
                : forkActive && !isRogue
                    ? NodeHealthStatus.Suspected
                    : NodeHealthStatus.Healthy;

            var chainLines = chain
                .TakeLast(5)
                .Select(b => $"#{b.Height} {b.Id}: {b.Hash[..8]} (n={b.Nonce})")
                .ToList();

            var modules = isMiner
                ? new List<ModuleState>
                {
                    new(
                        $"{n.Id}-pow", n.Id, "PoW Nonce Solver", "SHA-256 ('00...')",
                        $"Brute-forces integer Nonce until SHA256(header + Nonce) begins with '{DifficultyPrefix}' (§3.1 P252).",
                        _lastActiveModuleId == $"{n.Id}-pow" ? ModuleStatus.Processing : ModuleStatus.Healthy,
                        0.0, 0.0,
                        [$"Difficulty target: starts with '{DifficultyPrefix}'", $"Tip: {tip.Id} (Nonce {tip.Nonce}, {tip.Hash})"],
                        new Dictionary<string, string>
                        {
                            ["Chain Height"] = tip.Height.ToString(),
                            ["Tip Hash"] = tip.Hash,
                            ["Last Nonce"] = tip.Nonce.ToString()
                        }),
                    new(
                        $"{n.Id}-chain", n.Id, "Local Chain", "Longest Valid Tip",
                        "Stores the miner's hash-linked blocks and automatically adopts any strictly longer valid chain.",
                        forkActive ? ModuleStatus.Suspected : ModuleStatus.Healthy,
                        2.8, 0.0,
                        chainLines,
                        new Dictionary<string, string> { ["Tip Block"] = tip.Id })
                }
                : new List<ModuleState>
                {
                    new(
                        $"{n.Id}-verify", n.Id, "SHA-256 Verifier", "1-Hash Guard",
                        "Verifies incoming blocks in 1 SHA-256 hash: checks PrevHash link and leading '00' target, rejecting tampered blocks immediately (§3.3 P258).",
                        isRogue && n.TamperStrikes > 0 ? ModuleStatus.Failed : (_lastActiveModuleId == $"{n.Id}-verify" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                        0.0, 0.0,
                        [$"Tampered blocks rejected: {_tamperedRejectedCount}", $"Forks resolved (reorgs): {_reorgsCompletedCount}"],
                        new Dictionary<string, string>
                        {
                            ["Chain Height"] = tip.Height.ToString(),
                            ["Tip Block"] = tip.Id,
                            ["Tamper Rejections"] = _tamperedRejectedCount.ToString()
                        }),
                    new(
                        $"{n.Id}-chain", n.Id, "Hash-Linked Ledger", "Longest-Chain Rule",
                        "Maintains hash pointers back to Genesis B0 and switches tips only when a strictly longer valid chain arrives.",
                        forkActive ? ModuleStatus.Suspected : (_lastActiveModuleId == $"{n.Id}-chain" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                        2.8, 0.0,
                        chainLines,
                        new Dictionary<string, string> { ["Tip Hash"] = tip.Hash })
                };

            var internalLinks = isMiner
                ? new List<ModuleLink> { new($"{n.Id}-il1", $"{n.Id}-pow", $"{n.Id}-chain", "Append Block") }
                : new List<ModuleLink> { new($"{n.Id}-il1", $"{n.Id}-verify", $"{n.Id}-chain", "1-Hash OK → Link") };

            nodeStates.Add(new NodeState(
                n.Id,
                n.Name,
                n.Role,
                health,
                Capacity: 1,
                ActiveTaskCount: tip.Height,
                summary,
                isRogue
                    ? "Adversarial node from P258 (圖 9.8). Broadcasts altered blocks without valid PoW to show why tampering is rejected cryptographically rather than causing a valid fork."
                    : $"{n.Name} verifies real SHA-256 '{DifficultyPrefix}' PoW in 1 hash and follows the Longest Valid Chain rule (Height {tip.Height}, Tip {tip.Id}).",
                n.GridX,
                n.GridY,
                modules,
                internalLinks,
                InboxItems: [],
                OutboxItems: []));
        }

        var links = new List<LinkState>
        {
            new("bc-e1", "bc-miner-a", "bc-node-1", 115, "PoW Gossip"),
            new("bc-e2", "bc-miner-b", "bc-node-1", 115, "PoW Gossip"),
            new("bc-e3", "bc-node-2", "bc-node-1", 115, "Height Sync"),
            new("bc-e4", "bc-rogue", "bc-node-1", 110, "Peer Link"),
            new("bc-e5", "bc-miner-a", "bc-node-2", 110, "Gossip"),
            new("bc-e6", "bc-miner-b", "bc-rogue", 110, "Gossip", IsHeartbeatChannel: true)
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
            "Ch 09 · Blockchain PoW, Forks & Tamper Guard",
            IsPrototypeStub: false,
            _seed,
            _currentTimeMs,
            nodeStates,
            links,
            activeMsgs,
            Jobs: [],
            Tasks: [],
            Attempts: [],
            EventLog: _eventLog.ToList(),
            Metrics: new SimulatedMetrics(
                SimulatedTimeMs: _currentTimeMs,
                QueueDepth: forkActive ? 2 : 1,
                PendingTasks: maxHeight,
                RunningTasks: _blocksMinedCount,
                CompletedTasks: _reorgsCompletedCount,
                DispatchedTasks: _forksDetectedCount,
                RetryCount: _reorgsCompletedCount,
                MessagesSent: _messagesSent,
                MessagesDropped: 0,
                StaleResultsIgnored: _tamperedRejectedCount,
                LastJobDurationMs: null,
                ArmedDelayCount: 0,
                ArmedDropCount: 0));
    }

    public sealed record PowBlock(
        string Id,
        int Height,
        string? ParentId,
        string PrevHash,
        string TxSummary,
        int Nonce,
        string Hash,
        string MinerId);

    private sealed class ChainNodeEntity(string id, string name, NodeRole role, double gx, double gy, string initialTipId)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public NodeRole Role { get; } = role;
        public double GridX { get; } = gx;
        public double GridY { get; } = gy;
        public string TipBlockId { get; set; } = initialTipId;
        public int TamperStrikes { get; set; }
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

    private sealed record MineBlockWork(string MinerId, string BranchTag, bool PropagateToAll) : ScheduledWork;
    private sealed record DeliverBlockWork(string SenderId, string BlockId, List<string> TargetIds, string CauseEventId) : ScheduledWork;
    private sealed record CreateSimultaneousForkWork : ScheduledWork;
    private sealed record BroadcastTamperedWork : ScheduledWork;
}
