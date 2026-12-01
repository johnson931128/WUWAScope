using WUWAScope.Simulation.Contracts;

namespace WUWAScope.Simulation.Engine;

/// <summary>
/// Creates pure C# deterministic simulation engines for each verified scenario.
/// </summary>
public static class ScenarioFactory
{
    public static ISimulationEngine Create(string scenarioId, int seed = 42) => scenarioId switch
    {
        "task-scheduling" => new DiscreteEventSimulationEngine(new ScenarioConfig(), seed),
        "logical-clocks" => new LogicalClocksEngine(seed),
        "global-snapshots" => new GlobalSnapshotEngine(seed),
        "raft-leader-election" => new RaftElectionEngine(seed),
        "zookeeper-coordination" => new ZooKeeperEngine(seed),
        "p2p-chord-gossip" => new P2PChordGossipEngine(seed),
        "two-phase-commit-occ" => new TwoPhaseCommitOccEngine(seed),
        "lsm-tree-leveldb" => new LevelDbLsmEngine(seed),
        "hdfs-spark-lineage" => new HdfsSparkLineageEngine(seed),
        "kafka-streaming-isr" => new KafkaStreamingEngine(seed),
        "blockchain-pow-fork" => new BlockchainPowEngine(seed),
        _ => throw new ArgumentException($"Unknown scenario ID: '{scenarioId}'.", nameof(scenarioId))
    };
}
