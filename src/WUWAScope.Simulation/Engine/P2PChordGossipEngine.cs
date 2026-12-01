using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Chapter 04 — Pure C# deterministic discrete-event simulation engine for Peer-to-Peer Computing:
/// Chord DHT (m=6 ring, IDs {0, 10, 20, 32, 45, 55}, modulo-64 finger tables, Lookup(42) -> N0->N32->N45,
/// wrap-around Lookup(60) -> N45->N55->N0, Successor List failover) AND Gossip Epidemic Push/Pull Dissemination.
/// Follows Distributed-System notes/04-peer-to-peer-gossip.md §3 and §6–§7.
/// </summary>
public sealed class P2PChordGossipEngine : ISimulationEngine
{
    public const string ScenarioIdValue = "p2p-chord-gossip";
    public const int RingBits = 6;
    public const int RingSize = 64; // 2^6

    private readonly int _seed;
    private Random _rng = null!;
    private PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)> _queue = null!;
    private long _currentTimeMs;
    private long _nextQueueSeq;
    private long _nextEventSeq;
    private int _nextMessageNum;

    private readonly List<PeerEntity> _peers = [];
    private readonly Dictionary<string, PeerEntity> _peerMap = new();
    private readonly Dictionary<string, MessageEntity> _inFlightMessages = new();
    private readonly List<EventRecord> _eventLog = [];

    private int _lookupsCompleted;
    private int _fingerHopsTotal;
    private int _gossipRound;
    private int _rumorVersion;
    private int _messagesSent;
    private int _armedDelayMs;
    private string? _lastActiveModuleId;

    private SimulationState _snapshot = null!;

    public P2PChordGossipEngine(int seed = 42)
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
            case TriggerChordLookupAction lookup:
                var startPeer = _peerMap.TryGetValue(lookup.SourceNodeId, out var p) && p.Alive
                    ? p
                    : _peers.FirstOrDefault(x => x.Alive);
                if (startPeer is not null)
                {
                    var key = ((lookup.Key % RingSize) + RingSize) % RingSize;
                    EnqueueWork(_currentTimeMs + 15, new StartLookupWork(startPeer.Id, key));
                }
                break;

            case TriggerGossipPushAction push:
                var seedPeer = _peerMap.TryGetValue(push.SeedNodeId, out var sp) && sp.Alive
                    ? sp
                    : _peers.FirstOrDefault(x => x.Alive);
                if (seedPeer is not null)
                {
                    EnqueueWork(_currentTimeMs + 15, new SeedGossipRumorWork(seedPeer.Id));
                }
                break;

            case TriggerGossipPullAction:
                if (_rumorVersion == 0)
                {
                    var firstAlive = _peers.FirstOrDefault(x => x.Alive);
                    if (firstAlive is not null)
                    {
                        EnqueueWork(_currentTimeMs + 15, new SeedGossipRumorWork(firstAlive.Id));
                    }
                }
                else
                {
                    EnqueueWork(_currentTimeMs + 15, new ExecuteGossipPullRoundWork());
                }
                break;

            case CrashWorkerAction crash:
                if (_peerMap.TryGetValue(crash.WorkerId, out var cp) && cp.Alive && _peers.Count(x => x.Alive) > 2)
                {
                    EnqueueWork(_currentTimeMs, new SetPeerHealthWork(cp.Id, Alive: false));
                }
                break;

            case RecoverWorkerAction recover:
                if (_peerMap.TryGetValue(recover.WorkerId, out var rp) && !rp.Alive)
                {
                    EnqueueWork(_currentTimeMs, new SetPeerHealthWork(rp.Id, Alive: true));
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
                "Timeline finished. Try Lookup(42), Gossip Push, Gossip Pull, or crash a Peer to test Successor Lists.");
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
        _rng = new Random(_seed);
        _queue = new PriorityQueue<ScheduledWork, (long TimeMs, long QueueSeq)>();
        _currentTimeMs = 0;
        _nextQueueSeq = 0;
        _nextEventSeq = 0;
        _nextMessageNum = 0;

        _peers.Clear();
        _peerMap.Clear();

        // Exact P107 m=6 Chord ring: {0, 10, 20, 32, 45, 55} in clockwise hexagon
        var defs = new (string Id, int ChordId, double Gx, double Gy, string[] InitialKeys)[]
        {
            ("peer-0",   0, -2.2, -2.2, ["key 60", "key 0"]),
            ("peer-10", 10,  1.6, -2.6, ["key 7"]),
            ("peer-20", 20,  3.2, -0.2, ["key 18"]),
            ("peer-32", 32,  2.4,  2.4, ["key 32"]),
            ("peer-45", 45, -0.2,  3.4, ["key 42"]),
            ("peer-55", 55, -2.6,  1.6, ["key 51"])
        };

        foreach (var d in defs)
        {
            var peer = new PeerEntity(d.Id, $"Peer N{d.ChordId}", d.ChordId, d.Gx, d.Gy, d.InitialKeys.ToList());
            _peers.Add(peer);
            _peerMap[peer.Id] = peer;
        }

        _inFlightMessages.Clear();
        _eventLog.Clear();
        _lookupsCompleted = 0;
        _fingerHopsTotal = 0;
        _gossipRound = 0;
        _rumorVersion = 0;
        _messagesSent = 0;
        _armedDelayMs = 0;
        _lastActiveModuleId = null;

        // Seed exact P107 lecture lookup examples:
        // 1) Lookup(42) from N0 -> finger jump to N32 -> Owner N45
        // 2) Wrap-around Lookup(60) from N45 -> N55 -> Owner N0 (modulo interval (55, 0])
        EnqueueWork(0, new StartLookupWork("peer-0", 42));
        EnqueueWork(540, new StartLookupWork("peer-45", 60));

        RebuildSnapshot();
    }

    private EventRecord ExecuteWork(ScheduledWork work) => work switch
    {
        StartLookupWork w => HandleLookupStep(w.SourceId, w.SourceId, w.Key, hopCount: 0, causeEventId: null),
        ForwardLookupWork w => HandleLookupStep(w.OriginId, w.CurrentId, w.Key, w.HopCount, w.CauseEventId),
        ResolveOwnerWork w => HandleResolveOwner(w),
        SeedGossipRumorWork w => HandleSeedGossipRumor(w),
        ExecuteGossipPushRoundWork => HandleGossipPushRound(),
        ExecuteGossipPullRoundWork => HandleGossipPullRound(),
        SetPeerHealthWork w => HandleSetPeerHealth(w),
        _ => throw new InvalidOperationException($"Unsupported P2P work: {work.GetType().Name}")
    };

    private EventRecord HandleLookupStep(string originId, string currentId, int key, int hopCount, string? causeEventId)
    {
        var current = _peerMap[currentId];
        var origin = _peerMap[originId];
        var succ = GetLiveSuccessor(current.ChordId);

        // If current node itself owns key (exact match or single live node)
        if (key == current.ChordId || succ.Id == current.Id)
        {
            _lookupsCompleted++;
            _lastActiveModuleId = $"{current.Id}-store";
            return LogEvent(
                SimulationEventType.ChordOwnerResolved,
                EventCategory.Protocol,
                current.Id,
                originId == current.Id ? null : originId,
                $"{current.Id}-store",
                causeEventId,
                $"Lookup({key}) resolved locally: Owner is N{current.ChordId}",
                $"Key {key} matches N{current.ChordId}'s own ID directly.",
                new Dictionary<string, string>
                {
                    ["key"] = key.ToString(),
                    ["owner"] = $"N{current.ChordId}",
                    ["hops"] = hopCount.ToString()
                });
        }

        // Exact §6.3 rule: if k in clockwise interval (n.id, n.successor.id] -> owner is n.successor!
        if (InClockwiseOpenClosed(key, current.ChordId, succ.ChordId))
        {
            var latency = 115 + ConsumeArmedDelay();
            SendMessage(MessageKind.ChordLookup, current.Id, succ.Id, $"Owner? k={key}", latency);
            _lastActiveModuleId = $"{current.Id}-fingers";

            var evt = LogEvent(
                hopCount == 0 ? SimulationEventType.ChordLookupStarted : SimulationEventType.ChordFingerHop,
                EventCategory.Protocol,
                current.Id,
                succ.Id,
                $"{current.Id}-fingers",
                causeEventId,
                $"N{current.ChordId}: key {key} ∈ ({current.ChordId}, {succ.ChordId}] → Owner is N{succ.ChordId}",
                $"Because {key} falls inside the clockwise interval ({current.ChordId}, {succ.ChordId}] (mod {RingSize}), N{current.ChordId} knows N{succ.ChordId} is successor({key}) and contacts N{succ.ChordId}.",
                new Dictionary<string, string>
                {
                    ["key"] = key.ToString(),
                    ["interval"] = $"({current.ChordId}, {succ.ChordId}]",
                    ["owner"] = $"N{succ.ChordId}",
                    ["hops"] = (hopCount + 1).ToString()
                });

            EnqueueWork(_currentTimeMs + latency, new ResolveOwnerWork(originId, succ.Id, key, hopCount + 1, evt.Id));
            return evt;
        }

        // Otherwise pick closest preceding live finger in clockwise open interval (n.id, key)
        var nextHop = FindClosestPrecedingLiveFinger(current, key);
        var usedShortcut = nextHop.Id != succ.Id;
        var hopLatency = 125 + ConsumeArmedDelay();
        _fingerHopsTotal++;
        SendMessage(MessageKind.ChordLookup, current.Id, nextHop.Id, $"Lookup({key})", hopLatency);
        _lastActiveModuleId = $"{current.Id}-fingers";

        var hopEvt = LogEvent(
            hopCount == 0 ? SimulationEventType.ChordLookupStarted : SimulationEventType.ChordFingerHop,
            EventCategory.Protocol,
            current.Id,
            nextHop.Id,
            $"{current.Id}-fingers",
            causeEventId,
            $"N{current.ChordId} → N{nextHop.ChordId}: Lookup({key}) via {(usedShortcut ? "Finger Shortcut" : "Successor")}",
            usedShortcut
                ? $"{key} is outside ({current.ChordId}, {succ.ChordId}], so N{current.ChordId} skips intermediate peers using its closest preceding Finger Table entry N{nextHop.ChordId}."
                : $"N{current.ChordId} forwards Lookup({key}) clockwise to successor N{nextHop.ChordId}.",
            new Dictionary<string, string>
            {
                ["origin"] = $"N{origin.ChordId}",
                ["key"] = key.ToString(),
                ["nextHop"] = $"N{nextHop.ChordId}",
                ["usedShortcut"] = usedShortcut.ToString()
            });

        EnqueueWork(_currentTimeMs + hopLatency, new ForwardLookupWork(originId, nextHop.Id, key, hopCount + 1, hopEvt.Id));
        return hopEvt;
    }

    private EventRecord HandleResolveOwner(ResolveOwnerWork w)
    {
        var owner = _peerMap[w.OwnerId];
        var origin = _peerMap[w.OriginId];
        _lookupsCompleted++;
        _lastActiveModuleId = $"{owner.Id}-store";

        if (owner.Id != origin.Id)
        {
            SendMessage(MessageKind.ChordReply, owner.Id, origin.Id, $"Key {w.Key} @ N{owner.ChordId}", 100);
        }

        return LogEvent(
            SimulationEventType.ChordOwnerResolved,
            EventCategory.Protocol,
            owner.Id,
            origin.Id,
            $"{owner.Id}-store",
            w.CauseEventId,
            $"Lookup({w.Key}) complete: N{owner.ChordId} owns key {w.Key} ({w.TotalHops} hops)",
            $"N{owner.ChordId} is successor({w.Key}) on the mod-{RingSize} Chord ring and returns the data block for key {w.Key} to N{origin.ChordId}.",
            new Dictionary<string, string>
            {
                ["key"] = w.Key.ToString(),
                ["owner"] = $"N{owner.ChordId}",
                ["totalHops"] = w.TotalHops.ToString(),
                ["origin"] = $"N{origin.ChordId}"
            });
    }

    private EventRecord HandleSeedGossipRumor(SeedGossipRumorWork w)
    {
        _rumorVersion++;
        _gossipRound = 0;
        foreach (var p in _peers)
        {
            p.RumorVersion = 0;
        }

        var seeder = _peerMap[w.SeedNodeId];
        seeder.RumorVersion = _rumorVersion;
        _lastActiveModuleId = $"{seeder.Id}-gossip";

        var aliveCount = _peers.Count(x => x.Alive);
        var evt = LogEvent(
            SimulationEventType.GossipRumorSeeded,
            EventCategory.Protocol,
            seeder.Id,
            null,
            $"{seeder.Id}-gossip",
            null,
            $"Gossip update u{_rumorVersion} seeded at N{seeder.ChordId} (1/{aliveCount} infective)",
            $"In epidemic dissemination (§3.1), N{seeder.ChordId} starts as Infective while the other {aliveCount - 1} peers are Susceptible. Push works best early when few peers know the update.",
            new Dictionary<string, string>
            {
                ["rumor"] = $"u{_rumorVersion}",
                ["infective"] = $"1 / {aliveCount}",
                ["mode"] = "Push Phase"
            });

        // Automatically run 2 Push rounds so the user immediately sees exponential spread
        EnqueueWork(_currentTimeMs + 160, new ExecuteGossipPushRoundWork());
        return evt;
    }

    private EventRecord HandleGossipPushRound()
    {
        var alivePeers = _peers.Where(x => x.Alive).ToList();
        var infectiveAtStart = alivePeers.Where(x => x.RumorVersion == _rumorVersion).ToList();
        if (infectiveAtStart.Count == 0 || infectiveAtStart.Count == alivePeers.Count)
        {
            return LogEvent(
                SimulationEventType.GossipConverged,
                EventCategory.Protocol,
                alivePeers[0].Id,
                null,
                $"{alivePeers[0].Id}-gossip",
                null,
                $"Gossip u{_rumorVersion} converged: {alivePeers.Count}/{alivePeers.Count} live peers infected",
                "Every reachable peer now holds the latest update.",
                new Dictionary<string, string>
                {
                    ["rumor"] = $"u{_rumorVersion}",
                    ["rounds"] = _gossipRound.ToString(),
                    ["coverage"] = $"{alivePeers.Count} / {alivePeers.Count}"
                });
        }

        _gossipRound++;
        var newlyInfected = new List<string>();
        var transfers = new List<string>();
        var latency = 135 + ConsumeArmedDelay();

        foreach (var sender in infectiveAtStart)
        {
            var candidates = alivePeers.Where(x => x.Id != sender.Id).ToList();
            if (candidates.Count == 0) continue;

            // Deterministic seeded selection (prefers spreading to a susceptible peer if random picks evenly)
            var target = candidates[_rng.Next(candidates.Count)];
            SendMessage(MessageKind.GossipPush, sender.Id, target.Id, $"Push u{_rumorVersion}", latency);
            if (target.RumorVersion < _rumorVersion)
            {
                target.RumorVersion = _rumorVersion;
                newlyInfected.Add($"N{target.ChordId}");
                transfers.Add($"N{sender.ChordId}→N{target.ChordId} (NEW)");
            }
            else
            {
                transfers.Add($"N{sender.ChordId}→N{target.ChordId} (dup)");
            }
        }

        var infectedNow = alivePeers.Count(x => x.RumorVersion == _rumorVersion);
        var leadSender = infectiveAtStart[0];
        _lastActiveModuleId = $"{leadSender.Id}-gossip";

        var evt = LogEvent(
            infectedNow == alivePeers.Count ? SimulationEventType.GossipConverged : SimulationEventType.GossipPushed,
            EventCategory.Protocol,
            leadSender.Id,
            null,
            $"{leadSender.Id}-gossip",
            null,
            $"Push Round {_gossipRound}: {infectedNow}/{alivePeers.Count} infective ({string.Join(", ", transfers)})",
            $"Each infective peer pushed u{_rumorVersion} to 1 random neighbor. Push has low message cost early, but wastes duplicate messages once most peers are already infected (§3.3).",
            new Dictionary<string, string>
            {
                ["round"] = _gossipRound.ToString(),
                ["mode"] = "Push",
                ["infective"] = $"{infectedNow} / {alivePeers.Count}",
                ["newlyInfected"] = newlyInfected.Count == 0 ? "none (all duplicates)" : string.Join(", ", newlyInfected)
            });

        // Schedule follow-up Push round automatically up to 3 rounds if still converging
        if (infectedNow < alivePeers.Count && _gossipRound < 3)
        {
            EnqueueWork(_currentTimeMs + 190, new ExecuteGossipPushRoundWork());
        }

        return evt;
    }

    private EventRecord HandleGossipPullRound()
    {
        var alivePeers = _peers.Where(x => x.Alive).ToList();
        var susceptible = alivePeers.Where(x => x.RumorVersion < _rumorVersion).ToList();
        var infective = alivePeers.Where(x => x.RumorVersion == _rumorVersion).ToList();

        if (susceptible.Count == 0)
        {
            return LogEvent(
                SimulationEventType.GossipConverged,
                EventCategory.Protocol,
                alivePeers[0].Id,
                null,
                $"{alivePeers[0].Id}-gossip",
                null,
                $"Gossip u{_rumorVersion} already converged ({alivePeers.Count}/{alivePeers.Count} infective)",
                "No susceptible peers remain to pull updates.",
                new Dictionary<string, string> { ["coverage"] = $"{alivePeers.Count} / {alivePeers.Count}" });
        }

        _gossipRound++;
        var latency = 135 + ConsumeArmedDelay();
        var pulls = new List<string>();

        foreach (var peer in susceptible)
        {
            var candidates = alivePeers.Where(x => x.Id != peer.Id).ToList();
            if (candidates.Count == 0) continue;

            // Pull queries a random peer; once majority are infective, Pull finishes the tail rapidly (p^2!)
            var target = candidates[_rng.Next(candidates.Count)];
            if (target.RumorVersion == _rumorVersion)
            {
                SendMessage(MessageKind.GossipPull, target.Id, peer.Id, $"Pull u{_rumorVersion}", latency);
                peer.RumorVersion = _rumorVersion;
                pulls.Add($"N{peer.ChordId}←N{target.ChordId} (GOT u{_rumorVersion})");
            }
            else
            {
                SendMessage(MessageKind.GossipPull, peer.Id, target.Id, $"Digest?", latency);
                pulls.Add($"N{peer.ChordId}?N{target.ChordId} (miss)");
            }
        }

        var infectedNow = alivePeers.Count(x => x.RumorVersion == _rumorVersion);
        _lastActiveModuleId = $"{susceptible[0].Id}-gossip";

        return LogEvent(
            infectedNow == alivePeers.Count ? SimulationEventType.GossipConverged : SimulationEventType.GossipPulled,
            EventCategory.Protocol,
            susceptible[0].Id,
            null,
            $"{susceptible[0].Id}-gossip",
            null,
            $"Pull Round {_gossipRound}: {infectedNow}/{alivePeers.Count} infective ({string.Join(", ", pulls)})",
            $"Each susceptible peer pulled a digest from a random peer. Pull converges quadratically (p² per round) in the tail phase when most peers already have u{_rumorVersion} (§3.2–3.3).",
            new Dictionary<string, string>
            {
                ["round"] = _gossipRound.ToString(),
                ["mode"] = "Pull (Anti-Entropy)",
                ["infective"] = $"{infectedNow} / {alivePeers.Count}",
                ["exchanges"] = string.Join("; ", pulls)
            });
    }

    private EventRecord HandleSetPeerHealth(SetPeerHealthWork w)
    {
        var peer = _peerMap[w.PeerId];
        peer.Alive = w.Alive;
        _lastActiveModuleId = $"{peer.Id}-succ";

        if (!w.Alive)
        {
            var fallback = GetLiveSuccessor(peer.ChordId);
            return LogEvent(
                SimulationEventType.WorkerCrashed,
                EventCategory.Faults,
                peer.Id,
                fallback.Id,
                $"{peer.Id}-succ",
                null,
                $"Peer N{peer.ChordId} crashed — neighbors failover via Successor List to N{fallback.ChordId}",
                $"Because peers keep a Successor List (§7.2), routing skips crashed N{peer.ChordId} and forwards keys in N{peer.ChordId}'s interval to live successor N{fallback.ChordId}.",
                new Dictionary<string, string>
                {
                    ["crashedPeer"] = $"N{peer.ChordId}",
                    ["fallbackOwner"] = $"N{fallback.ChordId}"
                });
        }

        return LogEvent(
            SimulationEventType.WorkerRecovered,
            EventCategory.Faults,
            peer.Id,
            null,
            $"{peer.Id}-succ",
            null,
            $"Peer N{peer.ChordId} rejoined the Chord ring & stabilized fingers",
            $"N{peer.ChordId} rejoined the mod-{RingSize} ring and reclaimed its clockwise key interval.",
            new Dictionary<string, string> { ["recoveredPeer"] = $"N{peer.ChordId}" });
    }

    public static bool InClockwiseOpenClosed(int k, int a, int b)
    {
        if (a == b) return true;
        return a < b ? (k > a && k <= b) : (k > a || k <= b);
    }

    public static bool InClockwiseOpenOpen(int k, int a, int b)
    {
        if (a == b) return k != a;
        return a < b ? (k > a && k < b) : (k > a || k < b);
    }

    private PeerEntity GetLiveSuccessor(int idOrKey, bool strictAfter = true)
    {
        var alive = _peers.Where(x => x.Alive).OrderBy(x => x.ChordId).ToList();
        if (alive.Count == 0) return _peers[0];

        foreach (var p in alive)
        {
            if (strictAfter ? p.ChordId > idOrKey : p.ChordId >= idOrKey)
            {
                return p;
            }
        }
        return alive[0];
    }

    private PeerEntity GetLivePredecessor(int chordId)
    {
        var alive = _peers.Where(x => x.Alive).OrderBy(x => x.ChordId).ToList();
        if (alive.Count == 0) return _peers[0];

        PeerEntity? pred = null;
        foreach (var p in alive)
        {
            if (p.ChordId < chordId) pred = p;
        }
        return pred ?? alive[^1];
    }

    private List<(int Offset, int Start, PeerEntity Target)> BuildFingerTable(PeerEntity peer)
    {
        var rows = new List<(int, int, PeerEntity)>(RingBits);
        for (var i = 0; i < RingBits; i++)
        {
            var offset = 1 << i;
            var start = (peer.ChordId + offset) % RingSize;
            var target = GetLiveSuccessor(start, strictAfter: false);
            rows.Add((offset, start, target));
        }
        return rows;
    }

    private PeerEntity FindClosestPrecedingLiveFinger(PeerEntity current, int key)
    {
        var fingers = BuildFingerTable(current);
        for (var i = fingers.Count - 1; i >= 0; i--)
        {
            var cand = fingers[i].Target;
            if (cand.Alive && cand.Id != current.Id && InClockwiseOpenOpen(cand.ChordId, current.ChordId, key))
            {
                return cand;
            }
        }
        return GetLiveSuccessor(current.ChordId);
    }

    private int ConsumeArmedDelay()
    {
        if (_armedDelayMs <= 0) return 0;
        var d = _armedDelayMs;
        _armedDelayMs = 0;
        return d;
    }

    private void SendMessage(MessageKind kind, string src, string dst, string label, int latencyMs)
    {
        var id = $"p2p-msg-{++_nextMessageNum}";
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
            $"p2p-evt-{seq:0000}",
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
        var nodes = new List<NodeState>(_peers.Count);
        var alivePeers = _peers.Where(x => x.Alive).OrderBy(x => x.ChordId).ToList();

        foreach (var p in _peers)
        {
            var fingers = BuildFingerTable(p);
            var pred = GetLivePredecessor(p.ChordId);
            var succ1 = GetLiveSuccessor(p.ChordId);
            var succ2 = GetLiveSuccessor(succ1.ChordId);

            var infected = _rumorVersion > 0 && p.RumorVersion == _rumorVersion;
            var statusSummary = !p.Alive
                ? "CRASHED"
                : _rumorVersion > 0
                    ? $"({pred.ChordId},{p.ChordId}] · {(infected ? $"u{_rumorVersion} Infective" : "Susceptible")}"
                    : $"({pred.ChordId},{p.ChordId}] · succ N{succ1.ChordId}";

            var health = !p.Alive
                ? NodeHealthStatus.Failed
                : infected
                    ? NodeHealthStatus.Processing
                    : NodeHealthStatus.Healthy;

            var fingerLines = fingers
                .Select(f => $"+{f.Offset,-2} (start {f.Start,2}) → N{f.Target.ChordId}")
                .ToList();

            var modules = new List<ModuleState>
            {
                new(
                    $"{p.Id}-fingers", p.Id, "Finger Table", "O(log N) Shortcuts",
                    $"Stores successor((N{p.ChordId} + 2^i) mod {RingSize}) for i = 0..5 so lookups skip intermediate peers.",
                    !p.Alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{p.Id}-fingers" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 0.0,
                    fingerLines,
                    new Dictionary<string, string>
                    {
                        ["Chord ID"] = $"N{p.ChordId} (mod {RingSize})",
                        ["Finger Entries"] = RingBits.ToString()
                    }),
                new(
                    $"{p.Id}-store", p.Id, "Key Store", "Owned Interval",
                    $"Responsible for clockwise interval ({pred.ChordId}, {p.ChordId}] on the mod-{RingSize} ring.",
                    !p.Alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{p.Id}-store" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    2.8, 0.0,
                    [$"Interval: ({pred.ChordId}, {p.ChordId}]", ..p.StoredKeys.Select(k => $"Stored: {k}")],
                    new Dictionary<string, string>
                    {
                        ["Interval"] = $"({pred.ChordId}, {p.ChordId}]",
                        ["Stored Keys"] = p.StoredKeys.Count.ToString()
                    }),
                new(
                    $"{p.Id}-gossip", p.Id, "Gossip Engine", "Push / Pull State",
                    "Spreads updates epidemically: Push is cheap early, Pull finishes the tail at p² per round (§3.2–3.3).",
                    !p.Alive ? ModuleStatus.Failed : (infected ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    2.8, 2.8,
                    [_rumorVersion == 0 ? "No active rumor yet" : (infected ? $"Infective · holds u{_rumorVersion}" : $"Susceptible · missing u{_rumorVersion}")],
                    new Dictionary<string, string>
                    {
                        ["Gossip State"] = _rumorVersion == 0 ? "Idle" : (infected ? $"Infective (u{_rumorVersion})" : "Susceptible"),
                        ["Gossip Round"] = _gossipRound.ToString()
                    }),
                new(
                    $"{p.Id}-succ", p.Id, "Successor List", "Churn Failover",
                    "Maintains backup clockwise successors so the ring stays routable if the primary successor crashes (§7.2).",
                    !p.Alive ? ModuleStatus.Failed : (_lastActiveModuleId == $"{p.Id}-succ" ? ModuleStatus.Processing : ModuleStatus.Healthy),
                    0.0, 2.8,
                    [$"1st Successor: N{succ1.ChordId}", $"2nd Successor: N{succ2.ChordId}", $"Predecessor: N{pred.ChordId}"],
                    new Dictionary<string, string>
                    {
                        ["Successor"] = $"N{succ1.ChordId}",
                        ["Backup Successor"] = $"N{succ2.ChordId}"
                    })
            };

            var internalLinks = new List<ModuleLink>
            {
                new($"{p.Id}-il1", $"{p.Id}-fingers", $"{p.Id}-store", "Check Interval"),
                new($"{p.Id}-il2", $"{p.Id}-succ", $"{p.Id}-fingers", "Stabilize", IsDashed: true),
                new($"{p.Id}-il3", $"{p.Id}-gossip", $"{p.Id}-store", "Apply Update", IsDashed: true)
            };

            nodes.Add(new NodeState(
                p.Id,
                p.Name,
                NodeRole.PeerNode,
                health,
                Capacity: 1,
                ActiveTaskCount: infected ? 1 : 0,
                statusSummary,
                $"Chord peer N{p.ChordId} on the m={RingBits} ring (0..63). Owns keys in ({pred.ChordId}, {p.ChordId}], maintains 6 Finger Table shortcuts, a backup Successor List, and participates in Gossip Push/Pull.",
                p.GridX,
                p.GridY,
                modules,
                internalLinks,
                InboxItems: [],
                OutboxItems: []));
        }

        // Ring edges (clockwise) + highlight active shortcut chord (N0 -> N32)
        var links = new List<LinkState>();
        for (var i = 0; i < _peers.Count; i++)
        {
            var a = _peers[i];
            var b = _peers[(i + 1) % _peers.Count];
            links.Add(new LinkState($"ring-{a.ChordId}-{b.ChordId}", a.Id, b.Id, 115, $"({a.ChordId},{b.ChordId}]"));
        }
        // Key finger shortcut edges visible as subtle chord paths
        links.Add(new LinkState("finger-0-32", "peer-0", "peer-32", 125, "+32 Finger", IsHeartbeatChannel: true));
        links.Add(new LinkState("finger-10-45", "peer-10", "peer-45", 125, "+32 Finger", IsHeartbeatChannel: true));

        // Ensure any in-flight gossip/chord edge has a link so packets animate cleanly
        var existingPairs = new HashSet<string>(links.Select(l => $"{l.SourceNodeId}|{l.TargetNodeId}"));
        foreach (var msg in _inFlightMessages.Values)
        {
            var fwd = $"{msg.SourceNodeId}|{msg.TargetNodeId}";
            var rev = $"{msg.TargetNodeId}|{msg.SourceNodeId}";
            if (!existingPairs.Contains(fwd) && !existingPairs.Contains(rev))
            {
                existingPairs.Add(fwd);
                links.Add(new LinkState($"dyn-{msg.Id}", msg.SourceNodeId, msg.TargetNodeId, 125, msg.Label, IsActive: true));
            }
        }

        var activeMsgs = _inFlightMessages.Values
            .Select(m => new MessageState(
                m.Id, m.Kind, m.SourceNodeId, m.TargetNodeId,
                TaskId: null, AttemptId: null,
                m.SentAtMs, m.DeliverAtMs,
                MessageDeliveryStatus.InFlight,
                m.Label))
            .ToList();

        var infectedCount = _rumorVersion == 0 ? 0 : alivePeers.Count(x => x.RumorVersion == _rumorVersion);

        _snapshot = new SimulationState(
            ScenarioIdValue,
            "Ch 04 · P2P (Chord DHT & Gossip)",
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
                QueueDepth: alivePeers.Count - infectedCount,
                PendingTasks: _gossipRound,
                RunningTasks: infectedCount,
                CompletedTasks: _lookupsCompleted,
                DispatchedTasks: _fingerHopsTotal,
                RetryCount: 0,
                MessagesSent: _messagesSent,
                MessagesDropped: 0,
                StaleResultsIgnored: 0,
                LastJobDurationMs: null,
                ArmedDelayCount: _armedDelayMs > 0 ? 1 : 0,
                ArmedDropCount: 0));
    }

    private sealed class PeerEntity(string id, string name, int chordId, double gx, double gy, List<string> storedKeys)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public int ChordId { get; } = chordId;
        public double GridX { get; } = gx;
        public double GridY { get; } = gy;
        public List<string> StoredKeys { get; } = storedKeys;
        public bool Alive { get; set; } = true;
        public int RumorVersion { get; set; }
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

    private sealed record StartLookupWork(string SourceId, int Key) : ScheduledWork;
    private sealed record ForwardLookupWork(string OriginId, string CurrentId, int Key, int HopCount, string CauseEventId) : ScheduledWork;
    private sealed record ResolveOwnerWork(string OriginId, string OwnerId, int Key, int TotalHops, string CauseEventId) : ScheduledWork;
    private sealed record SeedGossipRumorWork(string SeedNodeId) : ScheduledWork;
    private sealed record ExecuteGossipPushRoundWork : ScheduledWork;
    private sealed record ExecuteGossipPullRoundWork : ScheduledWork;
    private sealed record SetPeerHealthWork(string PeerId, bool Alive) : ScheduledWork;
}
