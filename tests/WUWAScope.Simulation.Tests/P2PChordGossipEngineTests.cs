using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Tests;

public sealed class P2PChordGossipEngineTests
{
    private static void RunUntilIdle(ISimulationEngine engine, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (!engine.Step().Executed) break;
        }
    }

    [Fact]
    public void InitialTimeline_ReplaysExactP107Lookup42AndWrapAroundLookup60()
    {
        var engine = ScenarioFactory.Create("p2p-chord-gossip", seed: 42);
        RunUntilIdle(engine);

        var state = engine.GetState();

        // Lookup(42) from N0 jumps via Finger Shortcut to N32, then resolves Owner N45
        Assert.Contains(state.EventLog, e => e.Summary.Contains("N0 → N32") && e.Summary.Contains("Lookup(42)") && e.Summary.Contains("Finger Shortcut"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.ChordOwnerResolved && e.Summary.Contains("Lookup(42)") && e.Summary.Contains("N45"));

        // Wrap-around Lookup(60) from N45 -> N55 -> Owner N0 via modulo interval (55, 0]
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.ChordOwnerResolved && e.Summary.Contains("Lookup(60)") && e.Summary.Contains("N0"));
        Assert.Equal(2, state.Metrics.CompletedTasks);
    }

    [Fact]
    public void ModuloIntervals_HandleWrapAroundAcrossZeroAccurately()
    {
        Assert.True(P2PChordGossipEngine.InClockwiseOpenClosed(42, 32, 45));
        Assert.True(P2PChordGossipEngine.InClockwiseOpenClosed(32, 20, 32));
        Assert.False(P2PChordGossipEngine.InClockwiseOpenClosed(42, 0, 10));
        // Wrap-around (55, 0] includes 56..63 and 0
        Assert.True(P2PChordGossipEngine.InClockwiseOpenClosed(60, 55, 0));
        Assert.True(P2PChordGossipEngine.InClockwiseOpenClosed(0, 55, 0));
        Assert.False(P2PChordGossipEngine.InClockwiseOpenClosed(55, 55, 0));
        Assert.False(P2PChordGossipEngine.InClockwiseOpenClosed(10, 55, 0));
    }

    [Fact]
    public void PeerCrash_RoutesLookup42ViaSuccessorListToN55AndRestoresOnRecovery()
    {
        var engine = new P2PChordGossipEngine(seed: 42);
        RunUntilIdle(engine);

        engine.DispatchAction(new CrashWorkerAction("peer-45"));
        RunUntilIdle(engine);
        engine.DispatchAction(new TriggerChordLookupAction("peer-0", 42));
        RunUntilIdle(engine);

        var afterCrash = engine.GetState();
        Assert.Contains(afterCrash.EventLog, e => e.Type == SimulationEventType.ChordOwnerResolved && e.Summary.Contains("Lookup(42)") && e.Summary.Contains("N55"));

        // Recover N45 -> owns key 42 again
        engine.DispatchAction(new RecoverWorkerAction("peer-45"));
        RunUntilIdle(engine);
        engine.DispatchAction(new TriggerChordLookupAction("peer-0", 42));
        RunUntilIdle(engine);

        var lastResolved = engine.GetState().EventLog.Last(e => e.Type == SimulationEventType.ChordOwnerResolved);
        Assert.Contains("N45", lastResolved.Summary);
    }

    [Fact]
    public void GossipPushThenPull_ConvergesToAllLivePeersDeterministically()
    {
        var engine = new P2PChordGossipEngine(seed: 42);
        RunUntilIdle(engine);

        engine.DispatchAction(new TriggerGossipPushAction("peer-0"));
        RunUntilIdle(engine);

        // Finish any remaining tail with Pull rounds
        for (var i = 0; i < 8 && engine.GetState().Metrics.RunningTasks < 6; i++)
        {
            engine.DispatchAction(new TriggerGossipPullAction());
            RunUntilIdle(engine);
        }

        var state = engine.GetState();
        Assert.Equal(6, state.Metrics.RunningTasks);
        Assert.Equal(0, state.Metrics.QueueDepth);
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.GossipConverged);
    }

    [Fact]
    public void DeterminismAndSingleStep_HoldForChordAndGossip()
    {
        var e1 = new P2PChordGossipEngine(seed: 99);
        var e2 = new P2PChordGossipEngine(seed: 99);

        e1.DispatchAction(new TriggerGossipPushAction("peer-10"));
        e2.DispatchAction(new TriggerGossipPushAction("peer-10"));

        while (true)
        {
            var prev = e1.GetState().EventLog.Count;
            var r1 = e1.Step();
            var r2 = e2.Step();
            Assert.Equal(r1.Executed, r2.Executed);
            if (!r1.Executed) break;

            Assert.Equal(prev + 1, e1.GetState().EventLog.Count);
            Assert.Equal(r1.Event!.Summary, r2.Event!.Summary);
            Assert.Equal(r1.Event.TimestampMs, r2.Event.TimestampMs);
        }

        Assert.Empty(e1.Reset().EventLog);
    }
}
