using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WUWAScope.App.Workspace;
using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.ViewModels;

public enum NavigationLevel
{
    Cluster,
    Node,
    Module
}

public sealed record KeyValueItem(string Label, string Value);

public sealed record ScenarioListItem(
    ScenarioDescriptor Descriptor,
    bool IsSelected);

public sealed record ModuleListItem(
    string Id,
    string NodeId,
    string Name,
    string ShortRole,
    string StatusBadge,
    bool IsSelected);

public sealed record NodeOutlineItem(
    string Id,
    string Name,
    NodeRole Role,
    string RoleGlyph,
    string RoleTag,
    string StatusBadge,
    bool IsSelected,
    bool IsActiveInCanvas,
    bool IsExpanded,
    string ChevronIcon,
    IReadOnlyList<ModuleListItem> Modules);

public sealed record EventListItem(
    EventRecord Record,
    string TimeDisplay,
    string RouteDisplay,
    string CategoryDisplay,
    string FriendlyTag,
    string DotColorHex,
    bool IsSelected);

public partial class MainWindowViewModel : ViewModelBase
{
    private const double BaseSimMsPerRealSecond = 420.0;

    private ISimulationEngine _engine;
    private readonly HashSet<string> _expandedNodeIds = [];
    private bool _suppressScenarioChange;

    public event Action? LayoutResetRequested;

    [ObservableProperty]
    private SimulationState _currentState;

    [ObservableProperty]
    private ScenarioDescriptor _activeScenario;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private double _visualTimeMs;

    [ObservableProperty]
    private NavigationLevel _currentLevel = NavigationLevel.Cluster;

    [ObservableProperty]
    private string? _activeNodeId;

    [ObservableProperty]
    private string? _selectedNodeId;

    [ObservableProperty]
    private string? _selectedModuleId;

    [ObservableProperty]
    private string? _selectedEventId;

    [ObservableProperty]
    private bool _isLeftSidebarOpen = true;

    [ObservableProperty]
    private bool _isRightInspectorOpen;

    [ObservableProperty]
    private bool _isBottomTimelineOpen = true;

    [ObservableProperty]
    private int _selectedInspectorTabIndex;

    [ObservableProperty]
    private bool _hideHeartbeats = true;

    [ObservableProperty]
    private string _eventCategoryFilter = "All";

    [ObservableProperty]
    private string _eventNodeFilter = "All";

    [ObservableProperty]
    private string _eventSearchText = string.Empty;

    [ObservableProperty]
    private string _selectedSpeedLabel = "0.25x";

    [ObservableProperty]
    private string _statusBannerText = string.Empty;

    // Inspector display state
    [ObservableProperty]
    private string _inspectorKindLabel = "CLUSTER";

    [ObservableProperty]
    private string _inspectorTitle = "Distributed Task Scheduling";

    [ObservableProperty]
    private string _inspectorSubtitle = string.Empty;

    [ObservableProperty]
    private string _inspectorStatusLabel = "● Healthy";

    [ObservableProperty]
    private string _inspectorPlainDescription = string.Empty;

    [ObservableProperty]
    private string _inspectorQueueTitle = "WAITING QUEUE";

    [ObservableProperty]
    private string _inspectorSecondaryTitle = string.Empty;

    [ObservableProperty]
    private string _inspectorCountersTitle = "STATS (SIMULATED)";

    [ObservableProperty]
    private EventRecord? _selectedEvent;

    [ObservableProperty]
    private string _designMessage = string.Empty;

    public MainWindowViewModel(ISimulationEngine engine)
    {
        _engine = engine;
        _currentState = _engine.GetState();
        _visualTimeMs = _currentState.SimulatedTimeMs;
        _engine.StateChanged += OnEngineStateChanged;

        AppliedWorkerNumbers = CanEditDesign
            ? _currentState.Nodes.Where(n => n.Role == NodeRole.Worker)
                .Select(n => int.Parse(n.Id.AsSpan("worker-".Length))).ToArray()
            : Enumerable.Range(1, new ScenarioConfig().WorkerCount).ToArray();
        DraftWorkerNumbers = AppliedWorkerNumbers;

        Scenarios = ScenarioCatalog.All;
        _activeScenario = Scenarios.FirstOrDefault(s => s.Id == _currentState.ScenarioId) ?? Scenarios[0];
        SpeedOptions = ["0.1x", "0.25x", "0.5x", "1.0x", "2.0x", "4.0x"];
        EventCategoryOptions = ["All", "Protocol", "Jobs", "Network", "Heartbeats", "Faults"];

        InitializeSelectionForCurrentScenario();
        RefreshAllDerivedCollections();
    }

    public IReadOnlyList<ScenarioDescriptor> Scenarios { get; }

    public IReadOnlyList<string> SpeedOptions { get; }

    public IReadOnlyList<string> EventCategoryOptions { get; }

    public ObservableCollection<ScenarioListItem> ScenarioItems { get; } = [];

    public ObservableCollection<string> EventNodeOptions { get; } = [];

    public ObservableCollection<NodeOutlineItem> ClusterNodes { get; } = [];

    public ObservableCollection<string> InspectorQueueItems { get; } = [];

    public ObservableCollection<string> InspectorSecondaryItems { get; } = [];

    public ObservableCollection<KeyValueItem> InspectorCounters { get; } = [];

    public ObservableCollection<KeyValueItem> InspectorQuickStats { get; } = [];

    public ObservableCollection<ModuleListItem> InspectorChildModules { get; } = [];

    public bool HasSecondarySection => InspectorSecondaryItems.Count > 0;

    public string ModelFooterText => CurrentState.ScenarioId switch
    {
        "logical-clocks" => "ⓘ Teaching model · fixed 3 processes, reliable channels (hover for details)",
        "global-snapshots" => "ⓘ Teaching model · reliable FIFO channels, no crashes (hover for details)",
        "raft-leader-election" => "ⓘ Teaching Raft · election & quorum only (hover for details)",
        "zookeeper-coordination" => "ⓘ Teaching ZooKeeper · Epoch 7 ZAB, one-shot Watch & Fencing (hover for details)",
        "p2p-chord-gossip" => "ⓘ Teaching Chord & Gossip · m=6 ring {0,10,20,32,45,55} (hover for details)",
        "two-phase-commit-occ" => "ⓘ Teaching 2PC + OCC · A=$500 + B=$200 = $700 conserved (hover for details)",
        "lsm-tree-leveldb" => "ⓘ Teaching LevelDB LSM-Tree · M=3 MemTable, 64-bit Bloom & Min-Heap K-Way Merge (hover for details)",
        "hdfs-spark-lineage" => "ⓘ Teaching HDFS & Spark · Rack-Aware RF=3 Pipeline & Narrow Lineage Recovery (hover for details)",
        "kafka-streaming-isr" => "ⓘ Teaching Kafka · Keyed Partitions, ISR (min=2), acks & sendfile() Zero-Copy (hover for details)",
        "blockchain-pow-fork" => "ⓘ Teaching Blockchain · Real SHA-256 ('00') PoW, Longest-Chain Forks & Tamper Guard (hover for details)",
        _ => "ⓘ Teaching simulator · simulated metrics only (hover for details)"
    };

    public ObservableCollection<EventListItem> FilteredEvents { get; } = [];

    public ObservableCollection<KeyValueItem> SelectedEventPayload { get; } = [];

    public bool IsPrototypeStub => _engine.IsPrototypeStub;

    public bool CanRunLivePlayback => !_engine.IsPrototypeStub;

    // Task Scheduling design editing. The card is only useful while that scenario is active.
    public bool CanEditDesign => !IsPrototypeStub && CurrentState.ScenarioId == "task-scheduling";

    public int AppliedWorkerCount => AppliedWorkerNumbers.Count;
    public int DraftWorkerCount => DraftWorkerNumbers.Count;
    public bool HasPendingDesignChanges => DraftDurationMs != _appliedDurationMs ||
        DisconnectedWorkers.Count > 0 || !DraftWorkerNumbers.SequenceEqual(AppliedWorkerNumbers);

    public bool HasDesignMessage => !string.IsNullOrWhiteSpace(DesignMessage);

    public bool CanAddWorker => CanEditDesign && DraftWorkerCount < TaskSchedulingDesign.MaxWorkers;

    public bool CanRemoveWorker => CanEditDesign && DraftWorkerCount > TaskSchedulingDesign.MinWorkers;

    public string DesignStateText => HasPendingDesignChanges
        ? $"Active: {AppliedWorkerCount}  ·  Draft: {DraftWorkerCount}"
        : "Linked automatically";

    public string DesignHintText => DisconnectedWorkers.Count > 0
        ? $"Connect Worker {DisconnectedWorkers[0]} to the coordinator before applying."
        : DraftWorkerCount == 1
        ? "No spare worker if this one fails."
        : HasPendingDesignChanges ? "Applying starts a new run." : string.Empty;

    public bool HasDesignHint => DesignHintText.Length > 0;

    public bool CanPlay => CanRunLivePlayback && !IsPlaying;

    public bool CanPause => CanRunLivePlayback && IsPlaying;

    public string PlayPauseLabel => IsPlaying ? "⏸ Pause" : "▶ Play";

    public double SpeedMultiplier => SelectedSpeedLabel switch
    {
        "0.1x" => 0.1,
        "0.25x" => 0.25,
        "0.5x" => 0.5,
        "2.0x" => 2.0,
        "4.0x" => 4.0,
        _ => 1.0
    };

    public string SimulatedTimeDisplay => $"{Math.Round(VisualTimeMs):0} ms";

    public string TrafficSummary
    {
        get
        {
            var messages = CurrentState.InFlightMessages;
            if (messages.Count == 0) return "No messages in transit";
            var groups = messages.GroupBy(m => m.Kind).OrderByDescending(g => g.Count());
            return $"{messages.Count} in transit   ·   " +
                string.Join("   ·   ", groups.Select(g => $"{g.Key.DisplayName()} ×{g.Count()}"));
        }
    }

    partial void OnCurrentStateChanged(SimulationState value)
    {
        OnPropertyChanged(nameof(TrafficSummary));
        OnPropertyChanged(nameof(CurrentStepNumber));
        OnPropertyChanged(nameof(CurrentStepNarrative));
        OnPropertyChanged(nameof(CurrentStepRoute));
        OnPropertyChanged(nameof(CurrentStepTime));
        OnPropertyChanged(nameof(HasCurrentStepRoute));
    }

    public int CurrentStepNumber => CurrentState.EventLog.Count;

    private EventRecord? CurrentStepEvent => CurrentState.EventLog.LastOrDefault();

    public string CurrentStepNarrative => CurrentStepEvent?.Summary
        ?? "Ready to begin. Press Step or Play to follow the algorithm.";

    public string CurrentStepRoute
    {
        get
        {
            if (CurrentStepEvent is not { } evt)
            {
                return string.Empty;
            }

            if (evt.TargetNodeId is not null)
            {
                return FormatEventRoute(evt);
            }

            return FormatMatchingMessages(evt);
        }
    }

    public string CurrentStepTime => CurrentStepEvent is { } evt ? $"{evt.TimestampMs} ms" : "0 ms";

    public bool HasCurrentStepRoute => !string.IsNullOrWhiteSpace(CurrentStepRoute);

    private string FormatMessageGroup(EventRecord evt, IGrouping<MessageKind, MessageState> group)
    {
        var targets = group.Select(message => message.TargetNodeId).Distinct().ToList();
        var destination = targets.Count == 1
            ? FormatNodeName(targets[0])
            : $"{targets.Count} peers";
        return $"{FormatNodeName(evt.SourceNodeId)} → {destination} · {group.Key} ×{group.Count()}";
    }

    private string FormatMatchingMessages(EventRecord evt)
    {
        // MessageState does not expose CauseEventId, so only associate messages
        // when both their source and exact send time match this event.
        var matchingMessages = CurrentState.InFlightMessages
            .Where(message => message.SourceNodeId == evt.SourceNodeId &&
                              message.SentAtMs == evt.TimestampMs)
            .ToList();
        return string.Join("  ·  ", matchingMessages
            .GroupBy(message => message.Kind)
            .Select(group => FormatMessageGroup(evt, group)));
    }

    private string FormatEventSource(EventRecord evt)
    {
        var messages = FormatMatchingMessages(evt);
        return string.IsNullOrEmpty(messages) ? FormatNodeName(evt.SourceNodeId) : messages;
    }

    private string FormatEventRoute(EventRecord evt)
    {
        var source = FormatNodeName(evt.SourceNodeId);
        var target = FormatNodeName(evt.TargetNodeId!);
        if (CurrentState.ScenarioId != "raft-leader-election")
        {
            return $"{source} → {target}";
        }

        return evt.Type switch
        {
            // These records describe the receiver/actor first, while the RPC arrived
            // from the other endpoint.
            SimulationEventType.VoteRequested or SimulationEventType.LeaderSteppedDown =>
                $"{target} → {source}",
            SimulationEventType.VoteGranted or SimulationEventType.VoteDenied =>
                $"{source} → {target}",
            _ => $"{source} · {target}"
        };
    }

    public string HeartbeatToggleLabel => HideHeartbeats ? "♡ Heartbeats: Off" : "♥ Heartbeats: On";

    public bool IsAllCategoryActive => EventCategoryFilter == "All";

    public bool IsFaultsCategoryActive => EventCategoryFilter == "Faults";

    public bool IsProtocolCategoryActive => EventCategoryFilter == "Protocol";

    public bool HasFilteredEvents => FilteredEvents.Count > 0;

    public string EmptyFlowHint => CurrentState.EventLog.Count == 0
        ? "Press Play (Space) or Step (N) to watch packets move."
        : HideHeartbeats
            ? "Only background heartbeats occurred so far. Keep stepping or turn on Heartbeats."
            : "No events match your current filter.";

    // Backwards-compatible properties for Task Scheduling + dynamic labels for all 4 scenarios
    public string TargetWorkerActionLabel
    {
        get
        {
            var target = ResolveCrashableTargetNode();
            if (target is null)
            {
                return "⚡ Crash Node";
            }

            return target.Health == NodeHealthStatus.Failed
                ? $"↻ Recover {target.Name}"
                : $"⚡ Crash {target.Name}";
        }
    }

    public string DelayActionLabel => CurrentState.Metrics.ArmedDelayCount > 0
        ? $"⏱ Delay ({CurrentState.Metrics.ArmedDelayCount})"
        : "⏱ Delay Msg";

    public string DropActionLabel => CurrentState.Metrics.ArmedDropCount > 0
        ? $"✕ Drop ({CurrentState.Metrics.ArmedDropCount})"
        : "✕ Drop Msg";

    // Context-aware floating dock actions for all scenarios
    public string Action1Label => CurrentState.ScenarioId switch
    {
        "logical-clocks" => $"+ Local Event ({GetSelectedOrFirstNode()?.Name ?? "P1"})",
        "global-snapshots" => $"📸 Snapshot ({GetSelectedOrFirstNode()?.Name ?? "Account B"})",
        "raft-leader-election" => TargetWorkerActionLabel,
        "zookeeper-coordination" => "📝 Config CAS Race",
        "p2p-chord-gossip" => $"🔍 Lookup(42) ({ShortName(GetSelectedOrFirstNode())})",
        "two-phase-commit-occ" => "💸 Transfer $100 (2PC)",
        "lsm-tree-leveldb" => "✍ Put Key (WAL+Mem)",
        "hdfs-spark-lineage" => "📦 Write HDFS Block",
        "kafka-streaming-isr" => "📤 Produce (Alice→P0)",
        "blockchain-pow-fork" => "⛏ Mine (Miner A)",
        _ => "+ Submit Job"
    };

    public string Action2Label => CurrentState.ScenarioId switch
    {
        "logical-clocks" => $"✉ Send ({ShortName(GetSelectedOrFirstNode())} → {ShortName(GetNextPeerNode())})",
        "global-snapshots" => $"💸 Send $50 ({ShortName(GetSelectedOrFirstNode())} → {ShortName(GetNextPeerNode())})",
        "raft-leader-election" => $"⏱ Timeout ({ResolveTimeoutTargetRaftNode()?.Name ?? "Node 1"})",
        "zookeeper-coordination" => "🔒 Release / Acquire",
        "p2p-chord-gossip" => $"📢 Gossip Push ({ShortName(GetSelectedOrFirstNode())})",
        "two-phase-commit-occ" => "⚔ OCC Conflict (Abort)",
        "lsm-tree-leveldb" => "🪦 Delete (Tombstone)",
        "hdfs-spark-lineage" => "⚡ Spark RDD Stage",
        "kafka-streaming-isr" => "📤 Produce (Bob→P1)",
        "blockchain-pow-fork" => "🔀 Trigger PoW Fork",
        _ => TargetWorkerActionLabel
    };

    public string Action3Label => CurrentState.ScenarioId switch
    {
        "zookeeper-coordination" => "🛡 Session Expire + Fence",
        "p2p-chord-gossip" => "🧲 Gossip Pull Round",
        "two-phase-commit-occ" => "💥 Crash Mid-2PC (Block)",
        "lsm-tree-leveldb" => "🔍 Get Key (Bloom)",
        "hdfs-spark-lineage" => TargetWorkerActionLabel,
        "kafka-streaming-isr" => "⚙ Toggle acks=all/1",
        "blockchain-pow-fork" => "🏴‍☠️ Tamper Block",
        _ => DelayActionLabel
    };

    public string Action4Label => CurrentState.ScenarioId switch
    {
        "zookeeper-coordination" or "p2p-chord-gossip" or "two-phase-commit-occ" or "kafka-streaming-isr" => TargetWorkerActionLabel,
        "lsm-tree-leveldb" => "🗜 Compact L0 → L1",
        "hdfs-spark-lineage" => "🗂 +100k Small Files",
        "blockchain-pow-fork" => "⛏ Extend (Miner B)",
        _ => DropActionLabel
    };

    public bool ShowAction4 => CurrentState.ScenarioId is "task-scheduling" or "raft-leader-election" or "zookeeper-coordination" or "p2p-chord-gossip" or "two-phase-commit-occ" or "lsm-tree-leveldb" or "hdfs-spark-lineage" or "kafka-streaming-isr" or "blockchain-pow-fork";

    public string BreadcrumbText => CurrentLevel switch
    {
        NavigationLevel.Cluster => "Cluster",
        NavigationLevel.Node => $"Cluster / {FindNode(ActiveNodeId)?.Name ?? "Machine"}",
        NavigationLevel.Module => $"Cluster / {FindNode(ActiveNodeId)?.Name ?? "Machine"} / {FindModule(ActiveNodeId, SelectedModuleId)?.Name ?? "Module"}",
        _ => "Cluster"
    };

    public bool CanGoBack => CurrentLevel != NavigationLevel.Cluster;

    public bool IsInNodeOrModuleView => CurrentLevel != NavigationLevel.Cluster;

    public bool CanOpenSelectedNodeInternals =>
        CurrentLevel == NavigationLevel.Cluster && !string.IsNullOrEmpty(SelectedNodeId);

    public bool HasChildModules => InspectorChildModules.Count > 0;

    public bool HasSelectedEvent => SelectedEvent is not null;

    public string SelectedEventRoute => SelectedEvent is null
        ? string.Empty
        : SelectedEvent.TargetNodeId is null
            ? FormatNodeName(SelectedEvent.SourceNodeId)
            : $"{FormatNodeName(SelectedEvent.SourceNodeId)} → {FormatNodeName(SelectedEvent.TargetNodeId)}";

    // Tab 0 = Packet Flow (Story), Tab 1 = Details & Why (keeps compatibility with existing tests)
    public bool IsStatusTabSelected => SelectedInspectorTabIndex == 0;

    public bool IsExplainTabSelected => SelectedInspectorTabIndex == 1;

    public string LeftToggleLabel => IsLeftSidebarOpen ? "◧" : "◧";

    public string RightToggleLabel => IsRightInspectorOpen ? "◨" : "◨";

    public string BottomToggleLabel => IsBottomTimelineOpen ? "Hide Timeline" : "Show Timeline";

    public NodeState? ActiveNode => FindNode(ActiveNodeId);

    private void InitializeSelectionForCurrentScenario()
    {
        _expandedNodeIds.Clear();
        CurrentLevel = NavigationLevel.Cluster;
        ActiveNodeId = null;
        SelectedModuleId = null;
        SelectedEventId = null;
        SelectedEvent = null;
        SelectedEventPayload.Clear();
        EventCategoryFilter = "All";
        EventNodeFilter = "All";
        EventSearchText = string.Empty;

        EventNodeOptions.Clear();
        EventNodeOptions.Add("All");
        foreach (var n in CurrentState.Nodes)
        {
            EventNodeOptions.Add(n.Id);
        }

        SelectedNodeId = CurrentState.ScenarioId switch
        {
            "task-scheduling" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "coordinator")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            "global-snapshots" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "acct-b")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            "zookeeper-coordination" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "zk-leader")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            "two-phase-commit-occ" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "tx-coord")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            "lsm-tree-leveldb" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "lsm-l0")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            "hdfs-spark-lineage" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "hs-namenode")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            "kafka-streaming-isr" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "kf-b1")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            "blockchain-pow-fork" => CurrentState.Nodes.FirstOrDefault(n => n.Id == "bc-node-1")?.Id ?? CurrentState.Nodes.FirstOrDefault()?.Id,
            _ => CurrentState.Nodes.FirstOrDefault()?.Id
        };

        if (SelectedNodeId is not null)
        {
            _expandedNodeIds.Add(SelectedNodeId);
        }

        StatusBannerText = IsPrototypeStub
            ? "Prototype — showing a fixed sample snapshot."
            : CurrentState.ScenarioId switch
            {
                "logical-clocks" => "Press Play (Space) or Step (N) to replay Lamport & Vector Clocks.",
                "global-snapshots" => "Press Play (Space) or Step (N) to watch Markers conserve $1,000.",
                "raft-leader-election" => "Press Play (Space) to elect a Leader — then crash it to test failover.",
                "zookeeper-coordination" => "Press Play (Space) to watch ZAB Quorum locks & Watches — then test Config CAS or Session Expire + Fence.",
                "p2p-chord-gossip" => "Press Play (Space) to trace Lookup(42) & wrap-around Lookup(60) — then try Gossip Push/Pull or crash Peer N45.",
                "two-phase-commit-occ" => "Press Play (Space) to run T1 ($100 A→B) via 2PC + OCC — then test OCC Conflict or Crash Mid-2PC Blocking.",
                "lsm-tree-leveldb" => "Press Play (Space) to flush MemTable → L0 & test Bloom Filter — then click 'Compact L0 → L1' for Min-Heap K-Way Merge.",
                "hdfs-spark-lineage" => "Press Play (Space) to watch HDFS RF=3 Pipeline & Spark RDD Stage — then crash Node 2 (R2) to trigger Narrow Lineage recovery!",
                "kafka-streaming-isr" => "Press Play (Space) to watch Alice→P0 & Bob→P1 replicate across ISR & stream via sendfile() — then crash a Broker or toggle acks!",
                "blockchain-pow-fork" => "Press Play (Space) to watch real SHA-256 PoW mining & Longest-Chain fork resolution — then broadcast a Tampered Block!",
                _ => "Press Play (Space) or Step (N) to trace Job J1 through the cluster."
            };
    }

    private void OnEngineStateChanged(object? sender, SimulationState newState)
    {
        CurrentState = newState;
        RefreshAllDerivedCollections();
    }

    partial void OnActiveScenarioChanged(ScenarioDescriptor value)
    {
        if (_suppressScenarioChange || value is null || value.Id == CurrentState.ScenarioId)
        {
            return;
        }

        SelectScenario(value.Id);
    }

    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(PlayPauseLabel));
    }

    partial void OnVisualTimeMsChanged(double value)
    {
        OnPropertyChanged(nameof(SimulatedTimeDisplay));
    }

    partial void OnSelectedInspectorTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsStatusTabSelected));
        OnPropertyChanged(nameof(IsExplainTabSelected));
    }

    partial void OnDesignMessageChanged(string value) => OnPropertyChanged(nameof(HasDesignMessage));

    partial void OnHideHeartbeatsChanged(bool value)
    {
        OnPropertyChanged(nameof(HeartbeatToggleLabel));
        RefreshFilteredEvents();
    }

    partial void OnIsLeftSidebarOpenChanged(bool value) => OnPropertyChanged(nameof(LeftToggleLabel));

    partial void OnIsRightInspectorOpenChanged(bool value) => OnPropertyChanged(nameof(RightToggleLabel));

    partial void OnIsBottomTimelineOpenChanged(bool value) => OnPropertyChanged(nameof(BottomToggleLabel));

    partial void OnEventCategoryFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsAllCategoryActive));
        OnPropertyChanged(nameof(IsFaultsCategoryActive));
        OnPropertyChanged(nameof(IsProtocolCategoryActive));
        RefreshFilteredEvents();
    }

    partial void OnEventNodeFilterChanged(string value) => RefreshFilteredEvents();

    partial void OnEventSearchTextChanged(string value) => RefreshFilteredEvents();

    public void AdvancePlaybackFrame(double deltaRealSeconds)
    {
        if (!IsPlaying || !CanRunLivePlayback || deltaRealSeconds <= 0)
        {
            return;
        }

        var nextEventTime = _engine.PeekNextEventTimeMs();
        if (nextEventTime is null)
        {
            IsPlaying = false;
            StatusBannerText = "Simulation idle — use the bottom dock to send work or inject faults.";
            return;
        }

        var deltaSimMs = Math.Min(deltaRealSeconds, 0.1) * BaseSimMsPerRealSecond * SpeedMultiplier;
        VisualTimeMs += deltaSimMs;

        var executedThisFrame = 0;
        while (executedThisFrame < 12 &&
               _engine.PeekNextEventTimeMs() is long scheduledMs &&
               VisualTimeMs >= scheduledMs)
        {
            var result = _engine.Step();
            if (!result.Executed)
            {
                IsPlaying = false;
                break;
            }

            if (result.Event is not null && (!HideHeartbeats || result.Event.Category != EventCategory.Heartbeats))
            {
                StatusBannerText = $"{result.Event.Summary}";
            }

            executedThisFrame++;
        }
    }

    [RelayCommand]
    public void SelectScenario(string? scenarioId)
    {
        if (string.IsNullOrWhiteSpace(scenarioId)) return;

        var descriptor = Scenarios.FirstOrDefault(s => s.Id == scenarioId);
        if (descriptor is null || !descriptor.IsAvailable) return;

        IsPlaying = false;
        _engine.StateChanged -= OnEngineStateChanged;
        _engine = CreateScenarioEngine(scenarioId);
        _engine.StateChanged += OnEngineStateChanged;

        // Leaving a scenario drops any pending design edits.
        RestoreAppliedWorkers();

        _suppressScenarioChange = true;
        ActiveScenario = descriptor;
        _suppressScenarioChange = false;

        CurrentState = _engine.GetState();
        VisualTimeMs = CurrentState.SimulatedTimeMs;

        InitializeSelectionForCurrentScenario();
        OnPropertyChanged(nameof(IsPrototypeStub));
        OnPropertyChanged(nameof(CanRunLivePlayback));
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(PlayPauseLabel));
        OnPropertyChanged(nameof(HasSelectedEvent));
        OnPropertyChanged(nameof(SelectedEventRoute));
        NotifyDesignChanged();
        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
        LayoutResetRequested?.Invoke();
    }

    [RelayCommand]
    public void ToggleHideHeartbeats() => HideHeartbeats = !HideHeartbeats;

    [RelayCommand]
    public void PlaySimulation()
    {
        if (!CanRunLivePlayback) return;

        if (_engine.PeekNextEventTimeMs() is null && CurrentState.ScenarioId == "task-scheduling")
        {
            _engine.DispatchAction(new SubmitJobAction("New Job", TaskCount: 1));
        }

        IsPlaying = true;
    }

    [RelayCommand]
    public void PauseSimulation() => IsPlaying = false;

    [RelayCommand]
    public void TogglePlayPause()
    {
        if (IsPlaying) PauseSimulation();
        else PlaySimulation();
    }

    [RelayCommand]
    public void StepSimulation()
    {
        IsPlaying = false;
        var result = _engine.Step();
        CurrentState = result.State;
        VisualTimeMs = CurrentState.SimulatedTimeMs;

        if (result.Executed && result.Event is not null)
        {
            StatusBannerText = $"{result.Event.Summary}";
        }
        else if (!string.IsNullOrWhiteSpace(result.Note))
        {
            StatusBannerText = result.Note;
        }

        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void ResetSimulation()
    {
        IsPlaying = false;
        CurrentState = _engine.Reset();
        VisualTimeMs = CurrentState.SimulatedTimeMs;
        SelectedEventId = null;
        SelectedEvent = null;
        SelectedEventPayload.Clear();
        StatusBannerText = IsPrototypeStub
            ? "Prototype snapshot reset."
            : "Reset to t = 0 ms (same seed and starting state).";

        LayoutResetRequested?.Invoke();
        OnPropertyChanged(nameof(HasSelectedEvent));
        OnPropertyChanged(nameof(SelectedEventRoute));
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void AddWorker() => AppendWorker(null);

    [RelayCommand]
    public void RemoveWorker()
    {
        if (!CanRemoveWorker) return;

        RemoveWorkerByNumber(DraftWorkerNumbers[^1]);
    }

    [RelayCommand]
    public void DiscardDesign()
    {
        RestoreAppliedWorkers();
        NotifyDesignChanged();
    }

    [RelayCommand]
    public void ApplyDesign()
    {
        if (!CanApplyDesign || !HasPendingDesignChanges) return;
        AppliedWorkerNumbers = DraftWorkerNumbers;
        _appliedDurationMs = DraftDurationMs;
        SelectScenario(CurrentState.ScenarioId);
    }

    [RelayCommand]
    public void ExecuteAction1()
    {
        if (!CanRunLivePlayback) return;

        switch (CurrentState.ScenarioId)
        {
            case "logical-clocks":
                var proc = GetSelectedOrFirstNode();
                if (proc is not null)
                {
                    _engine.DispatchAction(new TriggerLocalEventAction(proc.Id));
                    if (!IsPlaying) StepSimulation();
                }
                break;

            case "global-snapshots":
                var init = GetSelectedOrFirstNode();
                if (init is not null)
                {
                    _engine.DispatchAction(new InitiateSnapshotAction(init.Id));
                    if (!IsPlaying) StepSimulation();
                }
                break;

            case "raft-leader-election":
                ToggleCrashTargetWorker();
                break;

            case "zookeeper-coordination":
                _engine.DispatchAction(new TriggerZkConfigCasRaceAction());
                if (!IsPlaying) StepSimulation();
                break;

            case "p2p-chord-gossip":
                var startPeer = GetSelectedOrFirstNode();
                if (startPeer is not null)
                {
                    _engine.DispatchAction(new TriggerChordLookupAction(startPeer.Id, 42));
                    if (!IsPlaying) StepSimulation();
                }
                break;

            case "two-phase-commit-occ":
                _engine.DispatchAction(new StartTwoPcTransferAction(100, InjectOccConflict: false, CrashCoordinatorMidPhase: false));
                if (!IsPlaying) StepSimulation();
                break;

            case "lsm-tree-leveldb":
                _engine.DispatchAction(new LsmPutAction());
                if (!IsPlaying) StepSimulation();
                break;

            case "hdfs-spark-lineage":
                _engine.DispatchAction(new HdfsWriteBlockAction());
                if (!IsPlaying) StepSimulation();
                break;

            case "kafka-streaming-isr":
                _engine.DispatchAction(new KafkaProduceRecordAction("Alice", string.Empty));
                if (!IsPlaying) StepSimulation();
                break;

            case "blockchain-pow-fork":
                _engine.DispatchAction(new MinePowBlockAction("bc-miner-a"));
                if (!IsPlaying) StepSimulation();
                break;

            default:
                SubmitJob();
                break;
        }
    }

    [RelayCommand]
    public void ExecuteAction2()
    {
        if (!CanRunLivePlayback) return;

        switch (CurrentState.ScenarioId)
        {
            case "logical-clocks":
                var srcP = GetSelectedOrFirstNode();
                var dstP = GetNextPeerNode();
                if (srcP is not null && dstP is not null)
                {
                    _engine.DispatchAction(new SendPeerMessageAction(srcP.Id, dstP.Id));
                    if (!IsPlaying) StepSimulation();
                }
                break;

            case "global-snapshots":
                var srcA = GetSelectedOrFirstNode();
                var dstA = GetNextPeerNode();
                if (srcA is not null && dstA is not null)
                {
                    _engine.DispatchAction(new SendTransferAction(srcA.Id, dstA.Id, 50));
                    if (!IsPlaying) StepSimulation();
                }
                break;

            case "raft-leader-election":
                var target = ResolveTimeoutTargetRaftNode();
                if (target is not null)
                {
                    _engine.DispatchAction(new TriggerElectionTimeoutAction(target.Id));
                    if (!IsPlaying) StepSimulation();
                }
                break;

            case "zookeeper-coordination":
                _engine.DispatchAction(new ToggleZkLockAction());
                if (!IsPlaying) StepSimulation();
                break;

            case "p2p-chord-gossip":
                var seedPeer = GetSelectedOrFirstNode();
                if (seedPeer is not null)
                {
                    _engine.DispatchAction(new TriggerGossipPushAction(seedPeer.Id));
                    if (!IsPlaying) StepSimulation();
                }
                break;

            case "two-phase-commit-occ":
                _engine.DispatchAction(new StartTwoPcTransferAction(100, InjectOccConflict: true, CrashCoordinatorMidPhase: false));
                if (!IsPlaying) StepSimulation();
                break;

            case "lsm-tree-leveldb":
                _engine.DispatchAction(new LsmDeleteAction());
                if (!IsPlaying) StepSimulation();
                break;

            case "hdfs-spark-lineage":
                _engine.DispatchAction(new RunSparkLineageAction());
                if (!IsPlaying) StepSimulation();
                break;

            case "kafka-streaming-isr":
                _engine.DispatchAction(new KafkaProduceRecordAction("Bob", string.Empty));
                if (!IsPlaying) StepSimulation();
                break;

            case "blockchain-pow-fork":
                _engine.DispatchAction(new TriggerPowForkAction());
                if (!IsPlaying) StepSimulation();
                break;

            default:
                ToggleCrashTargetWorker();
                break;
        }
    }

    [RelayCommand]
    public void ExecuteAction3()
    {
        if (!CanRunLivePlayback) return;

        if (CurrentState.ScenarioId == "zookeeper-coordination")
        {
            _engine.DispatchAction(new SimulateZkSessionExpiryFencingAction());
            if (!IsPlaying) StepSimulation();
            return;
        }

        if (CurrentState.ScenarioId == "p2p-chord-gossip")
        {
            _engine.DispatchAction(new TriggerGossipPullAction());
            if (!IsPlaying) StepSimulation();
            return;
        }

        if (CurrentState.ScenarioId == "two-phase-commit-occ")
        {
            _engine.DispatchAction(new StartTwoPcTransferAction(100, InjectOccConflict: false, CrashCoordinatorMidPhase: true));
            if (!IsPlaying) StepSimulation();
            return;
        }

        if (CurrentState.ScenarioId == "lsm-tree-leveldb")
        {
            _engine.DispatchAction(new LsmGetAction());
            if (!IsPlaying) StepSimulation();
            return;
        }

        if (CurrentState.ScenarioId == "hdfs-spark-lineage")
        {
            ToggleCrashTargetWorker();
            return;
        }

        if (CurrentState.ScenarioId == "kafka-streaming-isr")
        {
            _engine.DispatchAction(new KafkaToggleAcksModeAction());
            if (!IsPlaying) StepSimulation();
            return;
        }

        if (CurrentState.ScenarioId == "blockchain-pow-fork")
        {
            _engine.DispatchAction(new BroadcastTamperedBlockAction());
            if (!IsPlaying) StepSimulation();
            return;
        }

        DelayNextMessage();
    }

    [RelayCommand]
    public void ExecuteAction4()
    {
        if (!CanRunLivePlayback) return;

        if (CurrentState.ScenarioId is "zookeeper-coordination" or "p2p-chord-gossip" or "two-phase-commit-occ" or "kafka-streaming-isr")
        {
            ToggleCrashTargetWorker();
            return;
        }

        if (CurrentState.ScenarioId == "lsm-tree-leveldb")
        {
            _engine.DispatchAction(new LsmCompactAction());
            if (!IsPlaying) StepSimulation();
            return;
        }

        if (CurrentState.ScenarioId == "hdfs-spark-lineage")
        {
            _engine.DispatchAction(new HdfsSmallFilesBurstAction(100_000));
            if (!IsPlaying) StepSimulation();
            return;
        }

        if (CurrentState.ScenarioId == "blockchain-pow-fork")
        {
            _engine.DispatchAction(new MinePowBlockAction("bc-miner-b"));
            if (!IsPlaying) StepSimulation();
            return;
        }

        DropNextMessage();
    }

    [RelayCommand]
    public void SubmitJob()
    {
        if (!CanRunLivePlayback) return;

        _engine.DispatchAction(new SubmitJobAction("User Job", TaskCount: 1));
        if (!IsPlaying) StepSimulation();
        else StatusBannerText = "Submitted a new job from Client.";
    }

    [RelayCommand]
    public void ToggleCrashTargetWorker()
    {
        if (!CanRunLivePlayback) return;

        var target = ResolveCrashableTargetNode();
        if (target is null) return;

        if (target.Health == NodeHealthStatus.Failed)
        {
            _engine.DispatchAction(new RecoverWorkerAction(target.Id));
        }
        else
        {
            _engine.DispatchAction(new CrashWorkerAction(target.Id));
        }

        if (!IsPlaying) StepSimulation();
    }

    [RelayCommand]
    public void DelayNextMessage()
    {
        if (!CanRunLivePlayback) return;

        var extraMs = CurrentState.ScenarioId == "task-scheduling" ? 2600 : 650;
        _engine.DispatchAction(new DelayNextMessageAction(ExtraDelayMs: extraMs));
        StatusBannerText = $"Armed +{extraMs} ms delay on the next message.";
    }

    [RelayCommand]
    public void DropNextMessage()
    {
        if (!CanRunLivePlayback) return;

        _engine.DispatchAction(new DropNextMessageAction());
        StatusBannerText = "Armed packet drop on the next message.";
    }

    [RelayCommand]
    public void ToggleLeftSidebar() => IsLeftSidebarOpen = !IsLeftSidebarOpen;

    [RelayCommand]
    public void ToggleRightInspector() => IsRightInspectorOpen = !IsRightInspectorOpen;

    [RelayCommand]
    public void ToggleBottomTimeline() => IsBottomTimelineOpen = !IsBottomTimelineOpen;

    [RelayCommand]
    public void ShowStatusTab() => SelectedInspectorTabIndex = 0;

    [RelayCommand]
    public void ShowExplainTab() => SelectedInspectorTabIndex = 1;

    [RelayCommand]
    public void SelectClusterOverview()
    {
        CurrentLevel = NavigationLevel.Cluster;
        ActiveNodeId = null;
        SelectedNodeId = null;
        SelectedModuleId = null;
        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void NavigateToCluster()
    {
        CurrentLevel = NavigationLevel.Cluster;
        ActiveNodeId = null;
        SelectedModuleId = null;
        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void SelectNode(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            SelectedNodeId = null;
            SelectedModuleId = null;
            if (CurrentLevel == NavigationLevel.Module)
            {
                CurrentLevel = NavigationLevel.Node;
            }
        }
        else if (FindNode(nodeId) is not null)
        {
            SelectedNodeId = nodeId;
            if (CurrentLevel == NavigationLevel.Cluster)
            {
                SelectedModuleId = null;
            }
            else if (ActiveNodeId != nodeId)
            {
                ActiveNodeId = nodeId;
                SelectedModuleId = null;
                CurrentLevel = NavigationLevel.Node;
            }
        }

        if (SelectedNodeId is not null) IsRightInspectorOpen = true;
        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void ToggleNodeExpanded(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;

        if (!_expandedNodeIds.Add(nodeId))
        {
            _expandedNodeIds.Remove(nodeId);
        }

        RefreshClusterOutline();
    }

    [RelayCommand]
    public void OpenNode(string? nodeId)
    {
        var targetId = nodeId ?? SelectedNodeId;
        if (string.IsNullOrWhiteSpace(targetId) || FindNode(targetId) is null)
        {
            return;
        }

        _expandedNodeIds.Add(targetId);
        ActiveNodeId = targetId;
        SelectedNodeId = targetId;
        SelectedModuleId = null;
        CurrentLevel = NavigationLevel.Node;
        IsRightInspectorOpen = true;
        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void SelectModule(string? moduleId)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            if (CurrentLevel == NavigationLevel.Module)
            {
                SelectedModuleId = null;
                CurrentLevel = NavigationLevel.Node;
                NotifyNavigationChanged();
                RefreshAllDerivedCollections();
            }
            return;
        }

        var owner = CurrentState.Nodes.FirstOrDefault(n => n.Modules.Any(m => m.Id == moduleId));
        if (owner is null) return;

        _expandedNodeIds.Add(owner.Id);
        ActiveNodeId = owner.Id;
        SelectedNodeId = owner.Id;
        SelectedModuleId = moduleId;
        CurrentLevel = NavigationLevel.Module;
        IsRightInspectorOpen = true;
        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void GoBack()
    {
        if (CurrentLevel == NavigationLevel.Module)
        {
            SelectedModuleId = null;
            CurrentLevel = NavigationLevel.Node;
        }
        else if (CurrentLevel == NavigationLevel.Node)
        {
            ActiveNodeId = null;
            SelectedModuleId = null;
            CurrentLevel = NavigationLevel.Cluster;
        }

        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void SetEventCategoryFilter(string category) => EventCategoryFilter = category;

    [RelayCommand]
    public void SelectEvent(EventListItem? item)
    {
        if (item is null || item.Record.Id == SelectedEventId)
        {
            SelectedEventId = null;
            SelectedEvent = null;
            SelectedEventPayload.Clear();
            OnPropertyChanged(nameof(HasSelectedEvent));
            OnPropertyChanged(nameof(SelectedEventRoute));
            RefreshFilteredEvents();
            return;
        }

        SelectedEventId = item.Record.Id;
        SelectedEvent = item.Record;
        SelectedEventPayload.Clear();
        foreach (var pair in item.Record.Payload)
        {
            SelectedEventPayload.Add(new KeyValueItem(pair.Key, pair.Value));
        }

        if (CurrentLevel == NavigationLevel.Cluster)
        {
            SelectedNodeId = item.Record.SourceNodeId;
        }
        else if (ActiveNodeId == item.Record.SourceNodeId && item.Record.ModuleId is not null)
        {
            SelectedModuleId = item.Record.ModuleId;
            CurrentLevel = NavigationLevel.Module;
        }

        IsRightInspectorOpen = true;
        OnPropertyChanged(nameof(HasSelectedEvent));
        OnPropertyChanged(nameof(SelectedEventRoute));
        NotifyNavigationChanged();
        RefreshAllDerivedCollections();
    }

    [RelayCommand]
    public void OpenTheoryNotes()
    {
        try
        {
            Process.Start(new ProcessStartInfo(ActiveScenario.TheoryNoteUrl) { UseShellExecute = true });
        }
        catch
        {
            StatusBannerText = $"Theory notes URL: {ActiveScenario.TheoryNoteUrl}";
        }
    }

    private NodeState? GetSelectedOrFirstNode() =>
        FindNode(SelectedNodeId) ?? CurrentState.Nodes.FirstOrDefault();

    private NodeState? GetNextPeerNode()
    {
        if (CurrentState.Nodes.Count < 2) return null;
        var current = GetSelectedOrFirstNode();
        if (current is null) return CurrentState.Nodes[0];

        var idx = -1;
        for (var i = 0; i < CurrentState.Nodes.Count; i++)
        {
            if (CurrentState.Nodes[i].Id == current.Id)
            {
                idx = i;
                break;
            }
        }

        return CurrentState.Nodes[(idx + 1) % CurrentState.Nodes.Count];
    }

    private static string ShortName(NodeState? node)
    {
        if (node is null) return "?";
        return node.Name
            .Replace("Process ", string.Empty)
            .Replace("Account ", string.Empty)
            .Replace("Peer ", string.Empty);
    }

    private NodeState? ResolveCrashableTargetNode()
    {
        if (CurrentState.ScenarioId == "raft-leader-election")
        {
            if (FindNode(SelectedNodeId) is { Role: NodeRole.RaftServer } selectedRaft)
            {
                return selectedRaft;
            }

            return CurrentState.Nodes.FirstOrDefault(n => n.StatusSummary.StartsWith("LEADER", StringComparison.Ordinal))
                   ?? CurrentState.Nodes.FirstOrDefault(n => n.Health != NodeHealthStatus.Failed)
                   ?? CurrentState.Nodes.FirstOrDefault();
        }

        if (CurrentState.ScenarioId == "zookeeper-coordination")
        {
            if (FindNode(SelectedNodeId) is { Id: "zk-f1" or "zk-f2" } selectedZkFollower)
            {
                return selectedZkFollower;
            }

            return CurrentState.Nodes.FirstOrDefault(n => n.Id is "zk-f1" or "zk-f2" && n.Health != NodeHealthStatus.Failed)
                   ?? CurrentState.Nodes.FirstOrDefault(n => n.Id is "zk-f1" or "zk-f2");
        }

        if (CurrentState.ScenarioId == "p2p-chord-gossip")
        {
            if (FindNode(SelectedNodeId) is { Role: NodeRole.PeerNode } selectedPeer)
            {
                return selectedPeer;
            }

            return CurrentState.Nodes.FirstOrDefault(n => n.Id == "peer-45")
                   ?? CurrentState.Nodes.FirstOrDefault(n => n.Role == NodeRole.PeerNode);
        }

        if (CurrentState.ScenarioId == "two-phase-commit-occ")
        {
            return CurrentState.Nodes.FirstOrDefault(n => n.Id == "tx-coord");
        }

        if (CurrentState.ScenarioId == "hdfs-spark-lineage")
        {
            if (FindNode(SelectedNodeId) is { Role: NodeRole.StorageNode } selectedDn)
            {
                return selectedDn;
            }

            return CurrentState.Nodes.FirstOrDefault(n => n.Id == "hs-dn2")
                   ?? CurrentState.Nodes.FirstOrDefault(n => n.Role == NodeRole.StorageNode);
        }

        if (CurrentState.ScenarioId == "kafka-streaming-isr")
        {
            if (FindNode(SelectedNodeId) is { Id: "kf-b1" or "kf-b2" or "kf-b3" } selectedBroker)
            {
                return selectedBroker;
            }

            return CurrentState.Nodes.FirstOrDefault(n => n.Id == "kf-b1" && n.Health != NodeHealthStatus.Failed)
                   ?? CurrentState.Nodes.FirstOrDefault(n => n.Id is "kf-b1" or "kf-b2" or "kf-b3");
        }

        if (FindNode(SelectedNodeId) is { Role: NodeRole.Worker } selectedWorker)
        {
            return selectedWorker;
        }

        return CurrentState.Nodes.FirstOrDefault(n => n.Role == NodeRole.Worker && n.ActiveTaskCount > 0)
               ?? CurrentState.Nodes.FirstOrDefault(n => n.Role == NodeRole.Worker && n.Health != NodeHealthStatus.Failed)
               ?? CurrentState.Nodes.FirstOrDefault(n => n.Role == NodeRole.Worker);
    }

    private NodeState? ResolveTimeoutTargetRaftNode()
    {
        if (FindNode(SelectedNodeId) is { Role: NodeRole.RaftServer, Health: not NodeHealthStatus.Failed } sel &&
            !sel.StatusSummary.StartsWith("LEADER", StringComparison.Ordinal))
        {
            return sel;
        }

        return CurrentState.Nodes.FirstOrDefault(n =>
            n.Role == NodeRole.RaftServer &&
            n.Health != NodeHealthStatus.Failed &&
            !n.StatusSummary.StartsWith("LEADER", StringComparison.Ordinal))
            ?? CurrentState.Nodes.FirstOrDefault(n => n.Health != NodeHealthStatus.Failed);
    }

    private void NotifyNavigationChanged()
    {
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(IsInNodeOrModuleView));
        OnPropertyChanged(nameof(CanOpenSelectedNodeInternals));
        OnPropertyChanged(nameof(ActiveNode));
        OnPropertyChanged(nameof(SimulatedTimeDisplay));
        NotifyActionLabelsChanged();
    }

    private void NotifyDesignChanged()
    {
        OnPropertyChanged(nameof(CanEditDesign));
        OnPropertyChanged(nameof(CanApplyDesign));
        OnPropertyChanged(nameof(DisconnectedWorkers));
        OnPropertyChanged(nameof(AppliedWorkerNumbers));
        OnPropertyChanged(nameof(DraftWorkerNumbers));
        OnPropertyChanged(nameof(DraftWorkerCount));
        OnPropertyChanged(nameof(AppliedWorkerCount));
        OnPropertyChanged(nameof(HasPendingDesignChanges));
        OnPropertyChanged(nameof(DesignStateText));
        OnPropertyChanged(nameof(DesignHintText));
        OnPropertyChanged(nameof(HasDesignHint));
        OnPropertyChanged(nameof(CanAddWorker));
        OnPropertyChanged(nameof(CanRemoveWorker));
    }

    private ISimulationEngine CreateScenarioEngine(string scenarioId) =>
        scenarioId == "task-scheduling"
            ? new DiscreteEventSimulationEngine(new ScenarioConfig(WorkerNumbers: AppliedWorkerNumbers,
                TaskExecutionDurationMs: _appliedDurationMs), seed: 42)
            : ScenarioFactory.Create(scenarioId, seed: 42);

    private void NotifyActionLabelsChanged()
    {
        OnPropertyChanged(nameof(TargetWorkerActionLabel));
        OnPropertyChanged(nameof(DelayActionLabel));
        OnPropertyChanged(nameof(DropActionLabel));
        OnPropertyChanged(nameof(Action1Label));
        OnPropertyChanged(nameof(Action2Label));
        OnPropertyChanged(nameof(Action3Label));
        OnPropertyChanged(nameof(Action4Label));
        OnPropertyChanged(nameof(ShowAction4));
    }

    private void RefreshAllDerivedCollections()
    {
        RefreshScenarioItems();
        RefreshClusterOutline();
        RefreshInspector();
        RefreshFilteredEvents();
        OnPropertyChanged(nameof(SimulatedTimeDisplay));
        OnPropertyChanged(nameof(HasChildModules));
        OnPropertyChanged(nameof(CanOpenSelectedNodeInternals));
        OnPropertyChanged(nameof(ActiveNode));
        NotifyActionLabelsChanged();
    }

    private void RefreshScenarioItems()
    {
        ScenarioItems.Clear();
        foreach (var s in Scenarios)
        {
            ScenarioItems.Add(new ScenarioListItem(s, s.Id == CurrentState.ScenarioId));
        }
    }

    private void RefreshClusterOutline()
    {
        ClusterNodes.Clear();
        foreach (var node in CurrentState.Nodes)
        {
            var isExpanded = _expandedNodeIds.Contains(node.Id);
            var modules = node.Modules
                .Select(m => new ModuleListItem(
                    m.Id,
                    m.NodeId,
                    m.Name,
                    m.ShortRole,
                    FormatModuleStatus(m.Status),
                    m.Id == SelectedModuleId))
                .ToList();

            var glyph = node.Role switch
            {
                NodeRole.Client => "◰",
                NodeRole.Coordinator => "◈",
                NodeRole.Process => "◷",
                NodeRole.Account => "$",
                NodeRole.RaftServer => node.StatusSummary.StartsWith("LEADER", StringComparison.Ordinal) ? "★" : "◈",
                NodeRole.ZooKeeperNode => node.StatusSummary.StartsWith("LEADER", StringComparison.Ordinal) ? "★" : "◈",
                NodeRole.StorageNode => "⛁",
                NodeRole.PeerNode => "◎",
                _ => "▤"
            };

            ClusterNodes.Add(new NodeOutlineItem(
                node.Id,
                node.Name,
                node.Role,
                glyph,
                node.Role.ToString().ToUpperInvariant(),
                FormatNodeHealth(node.Health),
                node.Id == SelectedNodeId,
                node.Id == ActiveNodeId,
                isExpanded,
                isExpanded ? "▾" : "▸",
                modules));
        }
    }

    private void RefreshInspector()
    {
        InspectorQueueItems.Clear();
        InspectorSecondaryItems.Clear();
        InspectorSecondaryTitle = string.Empty;
        InspectorCounters.Clear();
        InspectorQuickStats.Clear();
        InspectorChildModules.Clear();

        if (CurrentLevel == NavigationLevel.Module && FindModule(ActiveNodeId, SelectedModuleId) is { } module)
        {
            var parentNode = FindNode(module.NodeId);
            InspectorKindLabel = "MODULE";
            InspectorTitle = module.Name;
            InspectorSubtitle = $"{parentNode?.Name ?? module.NodeId} · {module.ShortRole}";
            InspectorStatusLabel = FormatModuleStatus(module.Status);
            InspectorPlainDescription = module.PlainDescription;
            InspectorQueueTitle = "LOCAL STATE & QUEUE";
            InspectorCountersTitle = "MODULE COUNTERS (SIMULATED)";

            if (module.QueueItems.Count == 0)
            {
                InspectorQueueItems.Add("Empty right now");
            }
            else
            {
                foreach (var q in module.QueueItems)
                {
                    InspectorQueueItems.Add(q);
                }
            }

            foreach (var c in module.Counters)
            {
                InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
            }
        }
        else if (FindNode(ActiveNodeId ?? SelectedNodeId) is { } node)
        {
            InspectorKindLabel = node.Role.ToString().ToUpperInvariant();
            InspectorTitle = node.Name;
            InspectorSubtitle = node.StatusSummary;
            InspectorStatusLabel = node.Role == NodeRole.RaftServer && node.StatusSummary.StartsWith("LEADER", StringComparison.Ordinal)
                ? "👑 Leader"
                : FormatNodeHealth(node.Health);
            InspectorPlainDescription = node.PlainDescription;

            PopulateRoleSpecificNodeInfo(node);

            foreach (var m in node.Modules)
            {
                InspectorChildModules.Add(new ModuleListItem(
                    m.Id,
                    m.NodeId,
                    m.Name,
                    m.ShortRole,
                    FormatModuleStatus(m.Status),
                    m.Id == SelectedModuleId));
            }
        }
        else
        {
            var metrics = CurrentState.Metrics;
            InspectorKindLabel = "CLUSTER";
            InspectorTitle = CurrentState.ScenarioTitle;
            InspectorSubtitle = $"{CurrentState.Nodes.Count} machines · Seed #{CurrentState.Seed}";
            InspectorStatusLabel = "● Active";
            InspectorPlainDescription = ActiveScenario.ShortSummary;
            InspectorQueueTitle = "MACHINES STATUS";
            InspectorCountersTitle = "CLUSTER COUNTERS (SIMULATED)";

            foreach (var n in CurrentState.Nodes)
            {
                InspectorQueueItems.Add($"{n.Name} — {n.StatusSummary}");
            }

            if (CurrentState.ScenarioId == "task-scheduling")
            {
                InspectorCounters.Add(new KeyValueItem("Queued / Running / Done", $"{metrics.PendingTasks} / {metrics.RunningTasks} / {metrics.CompletedTasks}"));
                InspectorCounters.Add(new KeyValueItem("Retries", metrics.RetryCount.ToString()));
                InspectorCounters.Add(new KeyValueItem("Stale Replies Ignored", metrics.StaleResultsIgnored.ToString()));
                InspectorCounters.Add(new KeyValueItem("Messages Sent / Dropped", $"{metrics.MessagesSent} / {metrics.MessagesDropped}"));
            }
            else if (CurrentState.ScenarioId == "global-snapshots")
            {
                InspectorCounters.Add(new KeyValueItem("Completed Snapshots", metrics.CompletedTasks.ToString()));
                InspectorCounters.Add(new KeyValueItem("Last Conserved Total", metrics.LastJobDurationMs.HasValue ? $"${metrics.LastJobDurationMs.Value}" : "Pending"));
                InspectorCounters.Add(new KeyValueItem("FIFO Messages Sent", metrics.MessagesSent.ToString()));
            }
            else if (CurrentState.ScenarioId == "raft-leader-election")
            {
                InspectorCounters.Add(new KeyValueItem("Alive Servers", $"{metrics.QueueDepth} / {CurrentState.Nodes.Count}"));
                InspectorCounters.Add(new KeyValueItem("Highest Term", metrics.DispatchedTasks.ToString()));
                InspectorCounters.Add(new KeyValueItem("Elections / Leaders", $"{metrics.PendingTasks} / {metrics.CompletedTasks}"));
            }
            else
            {
                InspectorCounters.Add(new KeyValueItem("Total Events", metrics.CompletedTasks.ToString()));
                InspectorCounters.Add(new KeyValueItem("Messages Sent", metrics.MessagesSent.ToString()));
            }
        }

        OnPropertyChanged(nameof(HasSecondarySection));
        OnPropertyChanged(nameof(ModelFooterText));
        OnPropertyChanged(nameof(HasChildModules));
        OnPropertyChanged(nameof(CanOpenSelectedNodeInternals));
    }

    private void PopulateRoleSpecificNodeInfo(NodeState node)
    {
        switch (node.Role)
        {
            case NodeRole.Coordinator:
            {
                var queueMod = node.Modules.FirstOrDefault(m => m.Id == "coord-job-queue");
                var regMod = node.Modules.FirstOrDefault(m => m.Id == "coord-registry");
                var m = CurrentState.Metrics;

                InspectorQueueTitle = $"WAITING QUEUE ({m.QueueDepth})";
                if (queueMod is not null && queueMod.QueueItems.Count > 0)
                {
                    foreach (var item in queueMod.QueueItems) InspectorQueueItems.Add(item);
                }
                else
                {
                    InspectorQueueItems.Add("Queue is empty — no tasks waiting");
                }

                InspectorSecondaryTitle = "WORKERS STATUS";
                if (regMod is not null)
                {
                    foreach (var line in regMod.QueueItems) InspectorSecondaryItems.Add(line);
                }

                InspectorCountersTitle = "COUNTERS (SIMULATED)";
                InspectorCounters.Add(new KeyValueItem("Completed Tasks", m.CompletedTasks.ToString()));
                InspectorCounters.Add(new KeyValueItem("Task Retries", m.RetryCount.ToString()));
                InspectorCounters.Add(new KeyValueItem("Stale Results Ignored", m.StaleResultsIgnored.ToString()));
                InspectorCounters.Add(new KeyValueItem("Messages Sent / Dropped", $"{m.MessagesSent} / {m.MessagesDropped}"));
                break;
            }

            case NodeRole.Worker:
            {
                var execMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-executor", StringComparison.Ordinal));
                var hbMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-heartbeat", StringComparison.Ordinal));
                var stateMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-local-state", StringComparison.Ordinal));

                InspectorQueueTitle = "CURRENT WORK";
                if (execMod is not null && execMod.QueueItems.Count > 0)
                {
                    foreach (var item in execMod.QueueItems) InspectorQueueItems.Add(item);
                }
                else
                {
                    InspectorQueueItems.Add("Idle — ready for next task");
                }

                InspectorCountersTitle = "STATS (SIMULATED)";
                if (execMod is not null)
                {
                    foreach (var c in execMod.Counters)
                    {
                        if (!c.Key.Equals("Active Task", StringComparison.OrdinalIgnoreCase))
                        {
                            InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
                        }
                    }
                }
                if (hbMod is not null && hbMod.QueueItems.Count > 0)
                {
                    InspectorCounters.Add(new KeyValueItem("Heartbeat", hbMod.QueueItems[0]));
                }
                if (stateMod is not null && stateMod.Counters.TryGetValue("Boot Generation", out var gen))
                {
                    InspectorCounters.Add(new KeyValueItem("Boot Generation", gen));
                }
                break;
            }

            case NodeRole.Client:
            {
                var trackerMod = node.Modules.FirstOrDefault(m => m.Id == "client-tracker") ?? node.Modules.FirstOrDefault();
                InspectorQueueTitle = trackerMod is not null && trackerMod.Id != "client-tracker"
                    ? trackerMod.Name.ToUpperInvariant()
                    : "JOBS";
                if (trackerMod is not null && trackerMod.QueueItems.Count > 0)
                {
                    foreach (var item in trackerMod.QueueItems) InspectorQueueItems.Add(item);
                }
                else
                {
                    InspectorQueueItems.Add("No jobs submitted yet");
                }

                InspectorCountersTitle = "STATS (SIMULATED)";
                foreach (var mod in node.Modules)
                {
                    if (trackerMod is not null && trackerMod.Id == "client-tracker" && mod != trackerMod) continue;
                    foreach (var c in mod.Counters)
                    {
                        if (!InspectorCounters.Any(k => k.Label == c.Key))
                        {
                            InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
                        }
                    }
                }
                break;
            }

            case NodeRole.Process:
            {
                var clockMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-clock", StringComparison.Ordinal));
                var histMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-history", StringComparison.Ordinal));
                var inMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-inbox", StringComparison.Ordinal));
                var outMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-outbox", StringComparison.Ordinal));

                InspectorQueueTitle = "RECENT EVENTS";
                if (histMod is not null && histMod.QueueItems.Count > 0)
                {
                    foreach (var item in histMod.QueueItems) InspectorQueueItems.Add(item);
                }
                else
                {
                    InspectorQueueItems.Add("No events yet — press Play or Step");
                }

                InspectorCountersTitle = "CLOCK STATE";
                if (clockMod is not null)
                {
                    foreach (var c in clockMod.Counters) InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
                }
                if (outMod is not null && outMod.Counters.TryGetValue("Messages Sent", out var sent) &&
                    inMod is not null && inMod.Counters.TryGetValue("Messages Received", out var recv))
                {
                    InspectorCounters.Add(new KeyValueItem("Messages Sent / Recv", $"{sent} / {recv}"));
                }
                break;
            }

            case NodeRole.Account:
            {
                var ledgerMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-ledger", StringComparison.Ordinal));
                var recMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-recorder", StringComparison.Ordinal));
                var chMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-channels", StringComparison.Ordinal));

                InspectorQueueTitle = "INCOMING CHANNELS (SC)";
                if (chMod is not null && chMod.QueueItems.Count > 0)
                {
                    foreach (var item in chMod.QueueItems) InspectorQueueItems.Add(item);
                }
                else
                {
                    InspectorQueueItems.Add("No active snapshot recording");
                }

                InspectorCountersTitle = "ACCOUNT & SNAPSHOT";
                if (ledgerMod is not null)
                {
                    foreach (var c in ledgerMod.Counters) InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
                }
                if (recMod is not null)
                {
                    foreach (var c in recMod.Counters) InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
                }
                break;
            }

            case NodeRole.RaftServer:
            {
                var stateMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-state", StringComparison.Ordinal));
                var timerMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-timer", StringComparison.Ordinal));
                var voteMod = node.Modules.FirstOrDefault(m => m.Id.EndsWith("-votes", StringComparison.Ordinal));

                InspectorQueueTitle = "VOTING & QUORUM";
                if (voteMod is not null && voteMod.QueueItems.Count > 0)
                {
                    foreach (var item in voteMod.QueueItems) InspectorQueueItems.Add(item);
                }

                InspectorCountersTitle = "RAFT STATE";
                if (stateMod is not null)
                {
                    foreach (var c in stateMod.Counters) InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
                }
                if (timerMod is not null && timerMod.Counters.TryGetValue("Timer State", out var tState))
                {
                    InspectorCounters.Add(new KeyValueItem("Election Timer", tState));
                }
                if (voteMod is not null && voteMod.Counters.TryGetValue("Quorum Required", out var qReq))
                {
                    InspectorCounters.Add(new KeyValueItem("Majority Quorum", qReq));
                }
                break;
            }

            default:
            {
                // Clean role-agnostic Node Info for ZooKeeper, Storage, and future chapter roles
                var primaryMod = node.Modules.FirstOrDefault(m => m.QueueItems.Count > 0) ?? node.Modules.FirstOrDefault();
                InspectorQueueTitle = primaryMod is not null ? primaryMod.Name.ToUpperInvariant() : "LIVE STATE";
                if (primaryMod is not null && primaryMod.QueueItems.Count > 0)
                {
                    foreach (var item in primaryMod.QueueItems) InspectorQueueItems.Add(item);
                }
                else
                {
                    InspectorQueueItems.Add(node.StatusSummary);
                }

                var secondaryMod = node.Modules.Skip(1).FirstOrDefault(m => m.QueueItems.Count > 0);
                if (secondaryMod is not null)
                {
                    InspectorSecondaryTitle = secondaryMod.Name.ToUpperInvariant();
                    foreach (var item in secondaryMod.QueueItems) InspectorSecondaryItems.Add(item);
                }

                InspectorCountersTitle = "STATE & METRICS (SIMULATED)";
                foreach (var mod in node.Modules)
                {
                    foreach (var c in mod.Counters)
                    {
                        if (!InspectorCounters.Any(k => k.Label == c.Key))
                        {
                            InspectorCounters.Add(new KeyValueItem(c.Key, c.Value));
                        }
                    }
                }
                break;
            }
        }
    }

    private void RefreshFilteredEvents()
    {
        FilteredEvents.Clear();

        foreach (var evt in CurrentState.EventLog.OrderByDescending(e => e.Sequence))
        {
            // Hide noisy background heartbeats by default unless user explicitly enables them or picks Heartbeats category
            if (HideHeartbeats &&
                evt.Category == EventCategory.Heartbeats &&
                !string.Equals(EventCategoryFilter, "Heartbeats", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (EventCategoryFilter != "All" &&
                !string.Equals(evt.Category.ToString(), EventCategoryFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (EventNodeFilter != "All" &&
                !string.Equals(evt.SourceNodeId, EventNodeFilter, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(evt.TargetNodeId, EventNodeFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(EventSearchText))
            {
                var q = EventSearchText.Trim();
                var matches = evt.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                              evt.Type.ToString().Contains(q, StringComparison.OrdinalIgnoreCase) ||
                              evt.SourceNodeId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                              (evt.TargetNodeId?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!matches)
                {
                    continue;
                }
            }

            var route = evt.TargetNodeId is null
                ? FormatEventSource(evt)
                : FormatEventRoute(evt);

            var (friendlyTag, dotColor) = FormatEventPresentation(evt.Type);

            FilteredEvents.Add(new EventListItem(
                evt,
                $"{evt.TimestampMs} ms",
                route,
                evt.Category.ToString(),
                RemoveDecorativeSymbols(friendlyTag),
                dotColor,
                evt.Id == SelectedEventId));
        }

        OnPropertyChanged(nameof(HasFilteredEvents));
        OnPropertyChanged(nameof(EmptyFlowHint));
    }

    private static string RemoveDecorativeSymbols(string value)
    {
        var result = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.OtherSymbol && rune.Value != 0xFE0F)
            {
                result.Append(rune);
            }
        }

        return result.ToString().Trim();
    }

    public static (string Tag, string DotColorHex) FormatEventPresentation(SimulationEventType type) => type switch
    {
        SimulationEventType.JobSubmitted => ("📥 Submit Job", "#2E9E63"),
        SimulationEventType.JobReceived => ("📨 Job Received", "#2B7DE9"),
        SimulationEventType.TaskEnqueued => ("◷ Queued", "#D9822B"),
        SimulationEventType.TaskDispatched => ("📤 Dispatch", "#2B7DE9"),
        SimulationEventType.TaskStarted => ("▶ Running", "#2E9E63"),
        SimulationEventType.TaskExecutionFinished => ("✔ Executed", "#2E9E63"),
        SimulationEventType.ResultReceived => ("✅ Accepted", "#2E9E63"),
        SimulationEventType.JobFinished => ("🏁 Job Done", "#2E9E63"),
        SimulationEventType.ClientResponded => ("🎉 Replied", "#2E9E63"),
        SimulationEventType.WorkerCrashed => ("⚡ Crashed", "#D9534F"),
        SimulationEventType.WorkerTimedOut => ("⚠ Timed Out", "#D9534F"),
        SimulationEventType.TaskRequeued => ("↻ Requeued", "#D9822B"),
        SimulationEventType.WorkerRecovered => ("💚 Recovered", "#2E9E63"),
        SimulationEventType.MessageDropped => ("✕ Dropped", "#D9534F"),
        SimulationEventType.StaleResultIgnored => ("🛡 Stale Ignored", "#7C4DFF"),
        SimulationEventType.HeartbeatSent or SimulationEventType.HeartbeatReceived or
            SimulationEventType.AppendEntriesSent or SimulationEventType.AppendEntriesReceived => ("♡ Heartbeat", "#8B929E"),
        SimulationEventType.LocalEvent => ("◷ Local Step", "#2B7DE9"),
        SimulationEventType.LogicalMessageSent => ("📤 Send Msg", "#2E9E63"),
        SimulationEventType.LogicalMessageReceived => ("📥 Merge Clock", "#7C4DFF"),
        SimulationEventType.TransferSent => ("💸 Transfer Out", "#2E9E63"),
        SimulationEventType.TransferReceived => ("💰 Transfer In", "#2E9E63"),
        SimulationEventType.SnapshotInitiated => ("📸 Start Cut", "#7C4DFF"),
        SimulationEventType.MarkerReceived => ("⚑ Marker", "#7C4DFF"),
        SimulationEventType.ChannelClosed => ("🔒 Channel Closed", "#2B7DE9"),
        SimulationEventType.SnapshotCompleted => ("✅ Conserved", "#2E9E63"),
        SimulationEventType.CandidateStartedElection => ("🗳 Candidate", "#D9822B"),
        SimulationEventType.VoteRequested => ("🗳 Vote +1", "#7C4DFF"),
        SimulationEventType.VoteGranted => ("✓ Voted", "#2E9E63"),
        SimulationEventType.VoteDenied => ("✕ Denied", "#D9534F"),
        SimulationEventType.LeaderElected => ("👑 Leader", "#D9822B"),
        SimulationEventType.LeaderSteppedDown => ("↓ Step Down", "#8B929E"),
        SimulationEventType.ZabProposed => ("📤 ZAB Propose", "#7C4DFF"),
        SimulationEventType.ZabAcked => ("✓ ZAB ACK", "#2B7DE9"),
        SimulationEventType.ZabCommitted => ("✅ ZAB Commit", "#2E9E63"),
        SimulationEventType.ZnodeUpdated => ("📝 Znode CAS", "#2E9E63"),
        SimulationEventType.CasRejected => ("✕ BadVersion", "#D9534F"),
        SimulationEventType.WatchRegistered => ("👁 Set Watch", "#2B7DE9"),
        SimulationEventType.WatchTriggered => ("🔔 Watch Fired", "#D9822B"),
        SimulationEventType.LockAcquired => ("🔒 Lock Owned", "#2E9E63"),
        SimulationEventType.SessionExpired => ("💀 Session Exp", "#D9534F"),
        SimulationEventType.StorageWriteAccepted => ("💾 Write OK", "#2E9E63"),
        SimulationEventType.FencingRejected => ("🛡 Fence Block", "#7C4DFF"),
        SimulationEventType.ChordLookupStarted => ("🔍 Lookup", "#2B7DE9"),
        SimulationEventType.ChordFingerHop => ("⚡ Finger Hop", "#7C4DFF"),
        SimulationEventType.ChordOwnerResolved => ("🎯 Owner Found", "#2E9E63"),
        SimulationEventType.GossipRumorSeeded => ("📢 Seed Rumor", "#D9822B"),
        SimulationEventType.GossipPushed => ("📤 Gossip Push", "#2B7DE9"),
        SimulationEventType.GossipPulled => ("🧲 Gossip Pull", "#7C4DFF"),
        SimulationEventType.GossipConverged => ("✅ Converged", "#2E9E63"),
        SimulationEventType.TxStarted => ("💸 Start Tx", "#2B7DE9"),
        SimulationEventType.TwoPcPrepareSent => ("📋 Prepare?", "#7C4DFF"),
        SimulationEventType.OccValidationPassed => ("✓ OCC Vote YES", "#2E9E63"),
        SimulationEventType.OccValidationFailed => ("✕ OCC Vote NO", "#D9534F"),
        SimulationEventType.TwoPcCommitted => ("✅ 2PC Commit", "#2E9E63"),
        SimulationEventType.TwoPcAborted => ("↩ 2PC Abort", "#D9534F"),
        SimulationEventType.ParticipantUncertainBlocked => ("⛔ 2PC Blocked", "#D9822B"),
        SimulationEventType.CoordinatorRecoveredUnblocked => ("💚 Unblocked", "#2E9E63"),
        SimulationEventType.WalAppended => ("📜 WAL Append", "#2B7DE9"),
        SimulationEventType.MemTableInserted => ("⚡ MemTable", "#2E9E63"),
        SimulationEventType.TombstoneWritten => ("🪦 Tombstone", "#D9534F"),
        SimulationEventType.SstableFlushed => ("💾 Flush L0", "#D9822B"),
        SimulationEventType.BloomFilterSkipped => ("🛡 Bloom Skip", "#7C4DFF"),
        SimulationEventType.LsmReadResolved => ("🔍 Read Hit", "#2E9E63"),
        SimulationEventType.CompactionCompleted => ("🗜 Compacted", "#2E9E63"),
        SimulationEventType.HdfsBlockAllocated => ("📋 Alloc Block", "#7C4DFF"),
        SimulationEventType.HdfsPipelineHop => ("📦 Pipe Block", "#2B7DE9"),
        SimulationEventType.HdfsBlockCommitted => ("✅ RF=3 Saved", "#2E9E63"),
        SimulationEventType.NameNodeSmallFileSpike => ("⚠ RAM Spike", "#D9822B"),
        SimulationEventType.SparkStageExecuted => ("⚡ Spark Stage", "#2E9E63"),
        SimulationEventType.SparkPartitionLost => ("💥 RAM Lost", "#D9534F"),
        SimulationEventType.SparkLineageRecomputed => ("↻ Lineage OK", "#7C4DFF"),
        SimulationEventType.KafkaRecordProduced => ("📤 Produce", "#2B7DE9"),
        SimulationEventType.KafkaIsrReplicated => ("✓ ISR Sync", "#7C4DFF"),
        SimulationEventType.KafkaWriteRejectedMinIsr => ("✕ MinISR Block", "#D9534F"),
        SimulationEventType.KafkaLeaderFailover => ("👑 ISR Failover", "#D9822B"),
        SimulationEventType.KafkaConsumerFetched => ("⚡ Zero-Copy", "#2E9E63"),
        SimulationEventType.KafkaAcksModeChanged => ("⚙ acks Mode", "#8B929E"),
        SimulationEventType.BlockMinedPow => ("⛏ Mined PoW", "#D9822B"),
        SimulationEventType.BlockAcceptedGossip => ("✅ Verified", "#2E9E63"),
        SimulationEventType.ChainForkDetected => ("🔀 PoW Fork!", "#7C4DFF"),
        SimulationEventType.LongestChainReorg => ("👑 Longest Reorg", "#2E9E63"),
        SimulationEventType.TamperedBlockRejected => ("🛡 Tamper Denied", "#D9534F"),
        _ => (type.ToString(), "#646D7C")
    };

    private NodeState? FindNode(string? nodeId) =>
        string.IsNullOrWhiteSpace(nodeId)
            ? null
            : CurrentState.Nodes.FirstOrDefault(n => n.Id == nodeId);

    private ModuleState? FindModule(string? nodeId, string? moduleId) =>
        string.IsNullOrWhiteSpace(moduleId)
            ? null
            : FindNode(nodeId)?.Modules.FirstOrDefault(m => m.Id == moduleId);

    private string FormatNodeName(string nodeId) =>
        FindNode(nodeId)?.Name ?? nodeId;

    public static string FormatNodeHealth(NodeHealthStatus health) => health switch
    {
        NodeHealthStatus.Healthy => "● Healthy",
        NodeHealthStatus.Processing => "▶ Processing",
        NodeHealthStatus.Suspected => "⚠ Suspected",
        NodeHealthStatus.Failed => "✕ Failed",
        NodeHealthStatus.Recovering => "↻ Recovering",
        _ => "○ Idle"
    };

    public static string FormatModuleStatus(ModuleStatus status) => status switch
    {
        ModuleStatus.Healthy => "● Healthy",
        ModuleStatus.Processing => "▶ Processing",
        ModuleStatus.Queued => "◷ Queued",
        ModuleStatus.Suspected => "⚠ Suspected",
        ModuleStatus.Failed => "✕ Failed",
        ModuleStatus.Recovering => "↻ Recovering",
        _ => "○ Idle"
    };
}
