namespace WUWAScope.Simulation.Models;

public enum NodeRole
{
    Client,
    Coordinator,
    Worker,
    Process,
    Account,
    RaftServer,
    ZooKeeperNode,
    StorageNode,
    PeerNode
}

public enum NodeHealthStatus
{
    Idle,
    Healthy,
    Processing,
    Suspected,
    Failed,
    Recovering
}

public enum ModuleStatus
{
    Idle,
    Queued,
    Processing,
    Healthy,
    Suspected,
    Failed,
    Recovering
}

public enum SimulationTaskStatus
{
    Queued,
    Dispatched,
    Running,
    Completed,
    Failed
}

public enum AttemptStatus
{
    Dispatched,
    Running,
    Completed,
    Lost,
    StaleIgnored
}

public enum MessageKind
{
    JobSubmit,
    TaskDispatch,
    TaskResult,
    Heartbeat,
    ClientResponse,
    PeerMessage,
    Transfer,
    SnapshotMarker,
    RequestVote,
    VoteGranted,
    VoteDenied,
    AppendEntries,
    ClientRequest,
    ZabProposal,
    ZabAck,
    ZabCommit,
    WatchNotify,
    StorageWrite,
    ChordLookup,
    ChordReply,
    GossipPush,
    GossipPull,
    TwoPcPrepare,
    TwoPcVoteYes,
    TwoPcVoteNo,
    TwoPcCommit,
    TwoPcAbort,
    TwoPcAck,
    WalWrite,
    MemFlush,
    BloomRead,
    CompactMerge,
    HdfsMetadata,
    HdfsBlockPipe,
    SparkLineageTask,
    KafkaProduce,
    KafkaIsrSync,
    KafkaZeroCopyFetch,
    BlockGossip,
    TamperedBlock
}

public enum MessageDeliveryStatus
{
    InFlight,
    Delivered,
    Dropped
}

public enum EventCategory
{
    Jobs,
    Network,
    Heartbeats,
    Faults,
    Protocol
}

public enum SimulationEventType
{
    // Task Scheduling
    JobSubmitted,
    JobReceived,
    TaskEnqueued,
    TaskDispatched,
    MessageSent,
    MessageDelivered,
    MessageDropped,
    TaskStarted,
    TaskExecutionFinished,
    ResultReceived,
    HeartbeatSent,
    HeartbeatReceived,
    WorkerTimedOut,
    WorkerCrashed,
    WorkerRecovered,
    TaskRequeued,
    StaleResultIgnored,
    JobFinished,
    ClientResponded,

    // Logical Clocks (Lamport & Vector)
    LocalEvent,
    LogicalMessageSent,
    LogicalMessageReceived,

    // Global Snapshots (Chandy-Lamport)
    TransferSent,
    TransferReceived,
    SnapshotInitiated,
    LocalStateRecorded,
    MarkerSent,
    MarkerReceived,
    ChannelClosed,
    SnapshotCompleted,

    // Raft Leader Election
    ElectionTimeoutFired,
    CandidateStartedElection,
    VoteRequested,
    VoteGranted,
    VoteDenied,
    LeaderElected,
    LeaderSteppedDown,
    AppendEntriesSent,
    AppendEntriesReceived,

    // Chapter 03: ZooKeeper Coordination, Watches & Fencing
    ZabProposed,
    ZabAcked,
    ZabCommitted,
    ZnodeUpdated,
    CasRejected,
    WatchRegistered,
    WatchTriggered,
    LockAcquired,
    SessionExpired,
    StorageWriteAccepted,
    FencingRejected,

    // Chapter 04: P2P (Chord DHT & Gossip)
    ChordLookupStarted,
    ChordFingerHop,
    ChordOwnerResolved,
    GossipRumorSeeded,
    GossipPushed,
    GossipPulled,
    GossipConverged,

    // Chapter 05: Consistency, 2PC + OCC Transactions
    TxStarted,
    TwoPcPrepareSent,
    OccValidationPassed,
    OccValidationFailed,
    TwoPcCommitted,
    TwoPcAborted,
    ParticipantUncertainBlocked,
    CoordinatorRecoveredUnblocked,

    // Chapter 06: LevelDB LSM-Tree (WAL, MemTable, Bloom Filter & Compaction)
    WalAppended,
    MemTableInserted,
    TombstoneWritten,
    SstableFlushed,
    BloomFilterSkipped,
    LsmReadResolved,
    CompactionCompleted,

    // Chapter 07: HDFS Rack-Aware Pipeline & Spark RDD Lineage
    HdfsBlockAllocated,
    HdfsPipelineHop,
    HdfsBlockCommitted,
    NameNodeSmallFileSpike,
    SparkStageExecuted,
    SparkPartitionLost,
    SparkLineageRecomputed,

    // Chapter 08: Kafka Partitions, ISR, acks & Consumer Groups
    KafkaRecordProduced,
    KafkaIsrReplicated,
    KafkaWriteRejectedMinIsr,
    KafkaLeaderFailover,
    KafkaConsumerFetched,
    KafkaAcksModeChanged,

    // Chapter 09: Blockchain PoW, Forks & Tampering Rejection
    BlockMinedPow,
    BlockAcceptedGossip,
    ChainForkDetected,
    LongestChainReorg,
    TamperedBlockRejected
}
