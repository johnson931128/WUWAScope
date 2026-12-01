using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Tests;

public sealed class ZooKeeperEngineTests
{
    private static void RunUntilIdle(ISimulationEngine engine, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (!engine.Step().Executed) break;
        }
    }

    [Fact]
    public void InitialTimeline_AcquiresLockRegistersPredecessorWatchAndAcceptsToken41()
    {
        var engine = ScenarioFactory.Create("zookeeper-coordination", seed: 42);
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.LockAcquired && e.Summary.Contains("x-001") && e.Summary.Contains("41"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.WatchRegistered && e.Summary.Contains("x-001"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.StorageWriteAccepted && e.Summary.Contains("41"));

        var storage = state.Nodes.Single(n => n.Id == "zk-storage");
        Assert.Contains("MaxToken 41", storage.StatusSummary);
    }

    [Fact]
    public void ConfigCasRace_AllowsFirstWriterAndRejectsStaleExpectedVersionWithBadVersion()
    {
        var engine = new ZooKeeperEngine(seed: 42);
        RunUntilIdle(engine);

        engine.DispatchAction(new TriggerZkConfigCasRaceAction());
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.ZnodeUpdated && e.Summary.Contains("v5") && e.Summary.Contains("limit=11"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.CasRejected && e.Summary.Contains("BadVersion"));
        Assert.Equal(1, state.Metrics.RetryCount);
    }

    [Fact]
    public void LockRelease_FiresOneShotWatchAndHandsLockToSuccessor()
    {
        var engine = new ZooKeeperEngine(seed: 42);
        RunUntilIdle(engine);

        engine.DispatchAction(new ToggleZkLockAction());
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.WatchTriggered && e.Summary.Contains("Client 2") && e.Summary.Contains("x-001"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.LockAcquired && e.Summary.Contains("Client 2") && e.Summary.Contains("x-002"));

        // One-shot watch must be consumed (0 active watches remaining)
        Assert.Equal(0, state.Metrics.PendingTasks);
    }

    [Fact]
    public void SessionExpiryAndFencing_RejectsStaleToken41AfterToken42Accepted()
    {
        var engine = new ZooKeeperEngine(seed: 42);
        RunUntilIdle(engine);

        engine.DispatchAction(new SimulateZkSessionExpiryFencingAction());
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.SessionExpired && e.Summary.Contains("S1"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.StorageWriteAccepted && e.Summary.Contains("42"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.FencingRejected && e.Summary.Contains("41") && e.Summary.Contains("42"));
        Assert.Equal(1, state.Metrics.StaleResultsIgnored);

        var storage = state.Nodes.Single(n => n.Id == "zk-storage");
        Assert.Contains("MaxToken 42", storage.StatusSummary);
        Assert.Contains("write-B@T42", storage.StatusSummary);
    }

    [Fact]
    public void FollowerCrash_SurvivesSingleCrashAndBlocksWhenQuorumLost()
    {
        var engine = new ZooKeeperEngine(seed: 42);
        RunUntilIdle(engine);

        // Crash 1 follower (2/3 voting servers left -> quorum still holds)
        engine.DispatchAction(new CrashWorkerAction("zk-f1"));
        RunUntilIdle(engine);
        engine.DispatchAction(new TriggerZkConfigCasRaceAction());
        RunUntilIdle(engine);

        var afterOneCrash = engine.GetState();
        Assert.Contains(afterOneCrash.EventLog, e => e.Type == SimulationEventType.ZnodeUpdated && e.Summary.Contains("v5"));

        // Crash 2nd follower (1/3 voting servers left -> quorum lost, writes must block!)
        var committedBefore = afterOneCrash.EventLog.Count(e => e.Type == SimulationEventType.ZnodeUpdated);
        engine.DispatchAction(new CrashWorkerAction("zk-f2"));
        RunUntilIdle(engine);
        engine.DispatchAction(new TriggerZkConfigCasRaceAction());
        RunUntilIdle(engine);

        var afterTwoCrashes = engine.GetState();
        var committedAfter = afterTwoCrashes.EventLog.Count(e => e.Type == SimulationEventType.ZnodeUpdated);
        Assert.Equal(committedBefore, committedAfter);
        Assert.Contains(afterTwoCrashes.EventLog, e => e.Summary.Contains("Quorum lost"));

        // Recover one follower -> quorum restored
        engine.DispatchAction(new RecoverWorkerAction("zk-f1"));
        RunUntilIdle(engine);
        Assert.Contains(engine.GetState().EventLog, e => e.Type == SimulationEventType.WorkerRecovered && e.SourceNodeId == "zk-f1");
    }

    [Fact]
    public void DeterminismAndSingleStep_ProduceIdenticalLogsAndExactlyOneEventPerStep()
    {
        var e1 = new ZooKeeperEngine(seed: 42);
        var e2 = new ZooKeeperEngine(seed: 42);

        while (true)
        {
            var prevCount = e1.GetState().EventLog.Count;
            var r1 = e1.Step();
            var r2 = e2.Step();
            Assert.Equal(r1.Executed, r2.Executed);
            if (!r1.Executed) break;

            Assert.Equal(prevCount + 1, e1.GetState().EventLog.Count);
            Assert.NotNull(r1.Event);
            Assert.Equal(r1.Event!.Type, r2.Event!.Type);
            Assert.Equal(r1.Event.TimestampMs, r2.Event.TimestampMs);
            Assert.Equal(r1.Event.Summary, r2.Event.Summary);
        }

        // Reset restores exact starting state
        var reset = e1.Reset();
        Assert.Equal(0, reset.SimulatedTimeMs);
        Assert.Empty(reset.EventLog);
    }
}
