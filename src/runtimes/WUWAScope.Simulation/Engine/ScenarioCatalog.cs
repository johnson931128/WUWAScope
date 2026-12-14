using WUWAScope.Simulation.Contracts;

namespace WUWAScope.Simulation.Engine;

public static class ScenarioCatalog
{
    public const string CourseIntroUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/00-course-introduction.md";

    public const string LogicalClocksUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/01-logical-clocks-checkpointing.md";

    public const string FaultToleranceUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/02-fault-tolerance-paxos-raft.md";

    public const string ZooKeeperUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/03-zookeeper.md";

    public const string P2PGossipUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/04-peer-to-peer-gossip.md";

    public const string ConsistencyTxUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/05-consistency-replication-transactions.md";

    public const string LevelDbHBaseUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/06-leveldb-hbase.md";

    public const string HdfsSparkUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/07-hdfs-mapreduce-yarn-spark.md";

    public const string KafkaStreamUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/08-kafka-stream-processing.md";

    public const string BlockchainUrl =
        "https://github.com/johnson931128/Distributed-System/blob/main/notes/09-blockchain-foundations.md";

    public static IReadOnlyList<ScenarioDescriptor> All { get; } =
    [
        new ScenarioDescriptor(
            Id: "task-scheduling",
            Title: "Distributed Task Scheduling",
            ShortSummary: "Watch 1 Client, 1 Coordinator, and 3 Workers schedule tasks, send heartbeats, and recover from crashes.",
            IsAvailable: true,
            TheoryNoteTitle: "Course Introduction & Fault Tolerance Notes",
            TheoryNoteUrl: FaultToleranceUrl,
            SimplificationsNote: "Teaching model: machines run inside one local simulator with predictable network delays instead of real OS processes or physical cables. Metrics are 100% simulated."),
        new ScenarioDescriptor(
            Id: "logical-clocks",
            Title: "Logical Clocks (Lamport & Vector)",
            ShortSummary: "Order events across 3 processes without synchronized wall clocks, and tell causality (a → b) apart from concurrency (a ∥ b).",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 01 — Logical Clocks & Vector Clocks",
            TheoryNoteUrl: LogicalClocksUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/01 §3–4: fixed 3-process group (P1, P2, P3), reliable FIFO links, no process restarts or hidden side channels."),
        new ScenarioDescriptor(
            Id: "global-snapshots",
            Title: "Global Snapshots (Chandy-Lamport)",
            ShortSummary: "Capture a consistent snapshot of 3 bank accounts ($1,000 total) using Marker messages while $50 transfers are still in flight.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 01 — Chandy-Lamport Distributed Snapshot",
            TheoryNoteUrl: LogicalClocksUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/01 §6: reliable FIFO channels with no node crashes during a snapshot. Demonstrates why recorded local balances + recorded in-flight channels conserve total money ($1,000)."),
        new ScenarioDescriptor(
            Id: "raft-leader-election",
            Title: "Leader Election (Teaching Raft)",
            ShortSummary: "Watch 5 voting servers elect a Leader with randomized timeouts, Terms, and majority quorums (3 of 5), and fail over when the Leader crashes.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 02 — Fault Tolerance & Raft Leader Election",
            TheoryNoteUrl: FaultToleranceUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/02 §11.1–11.2: focuses on Terms, randomized election timeouts, RequestVote, majority quorum (3/5), higher-term step-down, and crash/recovery. Full log replication and membership changes are intentionally omitted."),
        new ScenarioDescriptor(
            Id: "zookeeper-coordination",
            Title: "Ch 03 · ZooKeeper (ZAB, Watches & Fencing)",
            ShortSummary: "Watch a 3-server ZooKeeper ensemble commit zxid proposals via majority quorum (2/3), guard /app/config with version CAS, hand off locks via one-shot predecessor Watches, and block stale writes with Fencing Tokens.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 03 — ZooKeeper: ZAB, Sessions, Watches & Fencing",
            TheoryNoteUrl: ZooKeeperUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/03 §2–§8: fixed active Leader (Epoch 7) with 2 voting Followers (q=2/3), simplified session expiry & one-shot predecessor Watch delivery, and atomic External Storage fencing guard. Leader re-election recovery & sync() stale-leader edge cases are documented in the notes."),
        new ScenarioDescriptor(
            Id: "p2p-chord-gossip",
            Title: "Ch 04 · P2P (Chord DHT & Gossip)",
            ShortSummary: "Route Lookup(42) and wrap-around Lookup(60) across the m=6 Chord ring {0,10,20,32,45,55} using Finger Table shortcuts, test Successor List failover, and watch Push/Pull Gossip spread updates.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 04 — P2P, Gossip & Chord DHT",
            TheoryNoteUrl: P2PGossipUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/04 §3 & §6–§7: fixed m=6 ring (0..63) with exact lecture peers {0,10,20,32,45,55}, live finger tables recomputed cleanly on crash/recovery, and discrete Push/Pull gossip rounds. Concurrent multi-node churn edge cases (Zave) are noted in the lecture reference."),
        new ScenarioDescriptor(
            Id: "two-phase-commit-occ",
            Title: "Ch 05 · 2PC + OCC Distributed Transactions",
            ShortSummary: "Run an atomic $100 transfer across Server X (A=$500) and Server Y (B=$200) conserving $700: test unanimous 2PC + OCC validation, OCC conflict rollback, and Coordinator crash blocking.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 05 — Consistency, Replication & 2PC + OCC",
            TheoryNoteUrl: ConsistencyTxUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/05 §6.1–§6.3 (P153–P154): 2 sharded participants (Server X & Y) + 1 2PC Coordinator combining Phase 1 OCC backward validation with Phase 2 Update, plus Coordinator-crash Uncertain-State blocking. Real systems often replicate the coordinator via Raft/Paxos."),
        new ScenarioDescriptor(
            Id: "lsm-tree-leveldb",
            Title: "Ch 06 · LevelDB LSM-Tree (WAL, Bloom & Compaction)",
            ShortSummary: "Trace sequential WAL + MemTable writes (M=3), L0 SSTable flushes, Tombstone deletes, zero-false-negative Bloom Filter skips, and Min-Heap K-Way Merge Compaction into disjoint L1 files.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 06 — LevelDB LSM-Tree, Bloom Filters & Compaction",
            TheoryNoteUrl: LevelDbHBaseUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/06 §2–§4 (P162–P173): MemTable capacity M=3 keys, 64-bit k=3 Bloom Filters (strictly 0 false negatives), L0 overlapping runs, and single-step Min-Heap K-Way Merge into disjoint L1 ranges. Multi-level L2..L6 & HBase .META. caching are documented in the notes."),
        new ScenarioDescriptor(
            Id: "hdfs-spark-lineage",
            Title: "Ch 07 · HDFS Pipeline & Spark RDD Lineage",
            ShortSummary: "Stream 128 MB blocks through HDFS Rack-Aware 3-way pipelining (Rack 1 + 2× Rack 2), stress NameNode RAM with small files (150 B/obj), and watch Spark recompute only lost Narrow Lineage partitions.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 07 — HDFS, MapReduce, YARN & Spark RDD Lineage",
            TheoryNoteUrl: HdfsSparkUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/07 §2 & §5 (P189–P193, P207–P208): 1 NameNode + 3 co-located DataNode/Executor machines across 2 racks showing Rack-Aware RF=3 pipelining, NameNode 150 B/obj RAM accounting, and Narrow Dependency (filter→map) localized partition recovery."),
        new ScenarioDescriptor(
            Id: "kafka-streaming-isr",
            Title: "Ch 08 · Kafka Partitions, ISR & Consumer Groups",
            ShortSummary: "Route keyed events (Alice→P0, Bob→P1) for per-partition total order, replicate across ISR with acks=all & min.insync.replicas=2, fail over Leaders, and fetch via sendfile() Zero-Copy.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 08 — Apache Kafka, ISR, Zero-Copy & Stream Processing",
            TheoryNoteUrl: KafkaStreamUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/08 §2–§4 (P217–P230): 2 partitions (P0, P1) across 3 Brokers (min.insync.replicas=2) and 2 exclusive Group A Consumers. Kafka Streams RocksDB + Changelog topology recovery is covered in §5 of the notes."),
        new ScenarioDescriptor(
            Id: "blockchain-pow-fork",
            Title: "Ch 09 · Blockchain PoW, Forks & Tamper Guard",
            ShortSummary: "Mine real SHA-256 ('00...') Proof-of-Work blocks, trigger competing PoW forks resolved by the Longest-Chain Rule, and watch honest peers cryptographically reject tampered blocks.",
            IsAvailable: true,
            TheoryNoteTitle: "Chapter 09 — Blockchain PoW, Forks & Decentralized Ledgers",
            TheoryNoteUrl: BlockchainUrl,
            SimplificationsNote: "Teaching model based on Distributed-System notes/09 §3 (P251–P260): uses real SHA-256 with a fast 2-hex-zero ('00') difficulty target, 2 competing PoW miners, 2 honest full nodes, and 1 tampering adversary. PoS slashing & Smart Contract reactive EVM execution are covered in §3.1 & §4 of the notes.")
    ];
}
