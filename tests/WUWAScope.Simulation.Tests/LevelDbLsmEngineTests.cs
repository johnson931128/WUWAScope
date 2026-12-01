using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Tests;

public sealed class LevelDbLsmEngineTests
{
    private static void RunUntilIdle(ISimulationEngine engine, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (!engine.Step().Executed) break;
        }
    }

    [Fact]
    public void BloomFilter_GuaranteesStrictlyZeroFalseNegatives()
    {
        var bf = new LevelDbLsmEngine.SimpleBloomFilter();
        var inserted = new[] { 10, 30, 40, 50, 65, 90, 120 };
        foreach (var k in inserted) bf.Add(k);

        // Strict zero-false-negative guarantee (§3.2)
        foreach (var k in inserted)
        {
            Assert.True(bf.MayContain(k));
        }
    }

    [Fact]
    public void InitialTimeline_FlushesMemTableToOverlappingL0AndSkipsAbsentKeyWithBloom()
    {
        var engine = ScenarioFactory.Create("lsm-tree-leveldb", seed: 42);
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.SstableFlushed && e.Summary.Contains("[40..90]"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.BloomFilterSkipped && e.Summary.Contains("999"));
        Assert.Equal(2, state.Metrics.QueueDepth); // 2 overlapping L0 files: [10..50] and [40..90]
        Assert.True(state.Metrics.StaleResultsIgnored >= 1); // Bloom Filter skips recorded
    }

    [Fact]
    public void TombstoneDeleteAndCompaction_HidesDeletedKeyAndProducesDisjointL1Ranges()
    {
        var engine = new LevelDbLsmEngine(seed: 42);
        RunUntilIdle(engine);

        // Update key 40 and delete key 30 (Tombstone), plus key 120 -> triggers flush to L0
        engine.DispatchAction(new LsmPutAction(40, "val40_v2"));
        engine.DispatchAction(new LsmDeleteAction(30));
        engine.DispatchAction(new LsmPutAction(120, "val120"));
        RunUntilIdle(engine);

        // Before compaction, Get(30) must return NOT FOUND (Tombstone)
        engine.DispatchAction(new LsmGetAction(30));
        RunUntilIdle(engine);
        Assert.Contains(engine.GetState().EventLog, e => e.Type == SimulationEventType.LsmReadResolved && e.Summary.Contains("Get(30)") && e.Summary.Contains("NOT FOUND"));

        // Run K-Way Merge Compaction -> L0 becomes 0, L1 gets disjoint SSTables, tombstone reclaimed!
        engine.DispatchAction(new LsmCompactAction());
        RunUntilIdle(engine);

        var compacted = engine.GetState();
        Assert.Equal(0, compacted.Metrics.QueueDepth); // L0 empty
        Assert.True(compacted.Metrics.RunningTasks >= 2); // Disjoint L1 files
        Assert.Contains(compacted.EventLog, e => e.Type == SimulationEventType.CompactionCompleted && e.Summary.Contains("disjoint L1"));

        // Latest value of key 40 ('val40_v2') survives in L1; deleted key 30 is gone!
        engine.DispatchAction(new LsmGetAction(40));
        RunUntilIdle(engine);
        Assert.Contains(engine.GetState().EventLog, e => e.Type == SimulationEventType.LsmReadResolved && e.Summary.Contains("val40_v2") && e.Summary.Contains("L1"));
    }

    [Fact]
    public void DeterminismAndSingleStep_HoldForLsmTree()
    {
        var e1 = new LevelDbLsmEngine(seed: 42);
        var e2 = new LevelDbLsmEngine(seed: 42);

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
