using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Tests;

public sealed class HdfsSparkLineageEngineTests
{
    private static void RunUntilIdle(ISimulationEngine engine, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (!engine.Step().Executed) break;
        }
    }

    [Fact]
    public void InitialTimeline_StreamsRackAwareRf3PipelineAndCachesNarrowSparkPartitions()
    {
        var engine = ScenarioFactory.Create("hdfs-spark-lineage", seed: 42);
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.HdfsBlockAllocated && e.Summary.Contains("Node 1 (R1)"));
        Assert.Equal(3, state.EventLog.Count(e => e.Type == SimulationEventType.HdfsPipelineHop));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.HdfsBlockCommitted && e.Summary.Contains("3 replicas"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.SparkStageExecuted && e.Summary.Contains("Narrow Lineage"));

        Assert.Equal(1, state.Metrics.CompletedTasks); // Block B1 committed
        Assert.Equal(3, state.Metrics.PendingTasks);   // 3 cached partitions P0, P1, P2
    }

    [Fact]
    public void ExecutorCrash_RecomputesOnlyLostPartitionViaNarrowLineageWithoutTouchingHealthyOnes()
    {
        var engine = new HdfsSparkLineageEngine(seed: 42);
        RunUntilIdle(engine);

        // Crash Node 2 (Rack 2) holding Mapped(P1) -> P0 & P2 stay untouched, only P1 recomputes on Node 3!
        engine.DispatchAction(new CrashWorkerAction("hs-dn2"));
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.SparkPartitionLost && e.Summary.Contains("Mapped(P1)"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.SparkLineageRecomputed && e.Summary.Contains("Mapped(P1)") && e.Summary.Contains("2 healthy partitions skipped"));
        Assert.Equal(1, state.Metrics.DispatchedTasks); // Exactly 1 partition recomputed
        Assert.Equal(2, state.Metrics.StaleResultsIgnored); // 2 healthy partitions untouched
        Assert.Equal(3, state.Metrics.PendingTasks); // All 3 partitions restored in RAM!
    }

    [Fact]
    public void SmallFilesBurst_SpikesNameNodeRamAt150BytesPerObject()
    {
        var engine = new HdfsSparkLineageEngine(seed: 42);
        RunUntilIdle(engine);
        var beforeObj = engine.GetState().Metrics.QueueDepth;

        engine.DispatchAction(new HdfsSmallFilesBurstAction(100_000));
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Equal(beforeObj + 100_000, state.Metrics.QueueDepth);
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.NameNodeSmallFileSpike && e.Summary.Contains("100,000"));
        Assert.Equal(NodeHealthStatus.Suspected, state.Nodes.Single(n => n.Id == "hs-namenode").Health);
    }

    [Fact]
    public void DeterminismAndSingleStep_HoldForHdfsSpark()
    {
        var e1 = new HdfsSparkLineageEngine(seed: 42);
        var e2 = new HdfsSparkLineageEngine(seed: 42);

        while (true)
        {
            var prev = e1.GetState().EventLog.Count;
            var r1 = e1.Step();
            var r2 = e2.Step();
            Assert.Equal(r1.Executed, r2.Executed);
            if (!r1.Executed) break;

            Assert.Equal(prev + 1, e1.GetState().EventLog.Count);
            Assert.Equal(r1.Event!.Summary, r2.Event!.Summary);
        }

        Assert.Empty(e1.Reset().EventLog);
    }
}
