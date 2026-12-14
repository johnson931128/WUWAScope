using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Contracts;

public sealed record ScenarioConfig(
    string ScenarioId = "task-scheduling",
    int WorkerCount = 3,
    int DefaultNetworkLatencyMs = 120,
    int TaskExecutionDurationMs = 650,
    int HeartbeatIntervalMs = 500,
    int HeartbeatSuspectMs = 950,
    int HeartbeatTimeoutMs = 1500,
    int AttemptTimeoutMs = 2200,
    bool AutoSubmitInitialJob = true,
    // Optional explicit worker numbers in display order. When supplied they replace WorkerCount:
    // each number N becomes id "worker-N" and name "Worker N", placed at the index it appears in
    // this list. This keeps neighbouring workers unchanged when a middle worker is removed.
    IReadOnlyList<int>? WorkerNumbers = null);

public sealed record ScenarioDescriptor(
    string Id,
    string Title,
    string ShortSummary,
    bool IsAvailable,
    string TheoryNoteTitle,
    string TheoryNoteUrl,
    string SimplificationsNote);

public abstract record UserAction;

public sealed record SubmitJobAction(string JobLabel, int TaskCount = 1) : UserAction;

public sealed record CrashWorkerAction(string WorkerId) : UserAction;

public sealed record RecoverWorkerAction(string WorkerId) : UserAction;

public sealed record DelayNextMessageAction(int ExtraDelayMs = 600) : UserAction;

public sealed record DropNextMessageAction : UserAction;

// Logical Clocks actions
public sealed record TriggerLocalEventAction(string ProcessId) : UserAction;

public sealed record SendPeerMessageAction(string SourceId, string TargetId) : UserAction;

// Global Snapshot (Chandy-Lamport) actions
public sealed record InitiateSnapshotAction(string InitiatorId) : UserAction;

public sealed record SendTransferAction(string SourceId, string TargetId, int Amount = 50) : UserAction;

// Raft Leader Election actions
public sealed record TriggerElectionTimeoutAction(string NodeId) : UserAction;

// Chapter 03: ZooKeeper Coordination actions
public sealed record TriggerZkConfigCasRaceAction : UserAction;

public sealed record ToggleZkLockAction : UserAction;

public sealed record SimulateZkSessionExpiryFencingAction : UserAction;

// Chapter 04: P2P Chord DHT & Gossip actions
public sealed record TriggerChordLookupAction(string SourceNodeId, int Key) : UserAction;

public sealed record TriggerGossipPushAction(string SeedNodeId) : UserAction;

public sealed record TriggerGossipPullAction : UserAction;

// Chapter 05: 2PC + OCC Distributed Transactions actions
public sealed record StartTwoPcTransferAction(int Amount = 100, bool InjectOccConflict = false, bool CrashCoordinatorMidPhase = false) : UserAction;

// Chapter 06: LevelDB LSM-Tree actions
public sealed record LsmPutAction(int? ExplicitKey = null, string? ExplicitValue = null) : UserAction;

public sealed record LsmDeleteAction(int? ExplicitKey = null) : UserAction;

public sealed record LsmGetAction(int? ExplicitKey = null) : UserAction;

public sealed record LsmCompactAction : UserAction;

// Chapter 07: HDFS & Spark Lineage actions
public sealed record HdfsWriteBlockAction : UserAction;

public sealed record RunSparkLineageAction : UserAction;

public sealed record HdfsSmallFilesBurstAction(int FileCount = 100000) : UserAction;

// Chapter 08: Kafka & Stream Processing actions
public sealed record KafkaProduceRecordAction(string Key, string Value) : UserAction;

public sealed record KafkaToggleAcksModeAction : UserAction;

// Chapter 09: Blockchain PoW & Forks actions
public sealed record MinePowBlockAction(string MinerId) : UserAction;

public sealed record TriggerPowForkAction : UserAction;

public sealed record BroadcastTamperedBlockAction : UserAction;

public sealed record StepResult(
    bool Executed,
    EventRecord? Event,
    SimulationState State,
    string? Note = null);

/// <summary>
/// Simulation-only contract for scenario engines and the fixed test snapshot.
/// Completely independent of Avalonia, UI threads, and wall-clock time.
/// </summary>
public interface ISimulationEngine
{
    bool IsPrototypeStub { get; }

    SimulationState GetState();

    long? PeekNextEventTimeMs();

    StepResult Step();

    SimulationState Reset();

    void DispatchAction(UserAction action);

    event EventHandler<SimulationState>? StateChanged;
}
