using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Tests;

public sealed class TwoPhaseCommitOccEngineTests
{
    private static void RunUntilIdle(ISimulationEngine engine, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (!engine.Step().Executed) break;
        }
    }

    [Fact]
    public void HappyPath_CommitsT1AtomicallyAndConserves700Dollars()
    {
        var engine = ScenarioFactory.Create("two-phase-commit-occ", seed: 42);
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.TwoPcPrepareSent);
        Assert.Equal(2, state.EventLog.Count(e => e.Type == SimulationEventType.OccValidationPassed));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.TwoPcCommitted);

        var sx = state.Nodes.Single(n => n.Id == "tx-server-x");
        var sy = state.Nodes.Single(n => n.Id == "tx-server-y");
        Assert.Contains("$400", sx.StatusSummary);
        Assert.Contains("$300", sy.StatusSummary);
        Assert.Equal(1, state.Metrics.CompletedTasks);
    }

    [Fact]
    public void OccConflict_ServerYVotesNoAndCoordinatorAbortsPreservingAtomicity()
    {
        var engine = new TwoPhaseCommitOccEngine(seed: 42);
        RunUntilIdle(engine); // Now A=$400, B=$300

        engine.DispatchAction(new StartTwoPcTransferAction(100, InjectOccConflict: true, CrashCoordinatorMidPhase: false));
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.OccValidationFailed && e.SourceNodeId == "tx-server-y");
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.TwoPcAborted);

        // Balances MUST remain unchanged at A=$400, B=$300 (total $700 conserved!)
        var sx = state.Nodes.Single(n => n.Id == "tx-server-x");
        var sy = state.Nodes.Single(n => n.Id == "tx-server-y");
        Assert.Contains("$400", sx.StatusSummary);
        Assert.Contains("$300", sy.StatusSummary);
        Assert.Equal(1, state.Metrics.RetryCount); // 1 aborted tx
    }

    [Fact]
    public void CoordinatorCrashAfterYesVotes_BlocksParticipantsUntilRecovery()
    {
        var engine = new TwoPhaseCommitOccEngine(seed: 42);
        RunUntilIdle(engine); // Now A=$400, B=$300

        engine.DispatchAction(new StartTwoPcTransferAction(100, InjectOccConflict: false, CrashCoordinatorMidPhase: true));
        RunUntilIdle(engine);

        var blockedState = engine.GetState();
        Assert.Contains(blockedState.EventLog, e => e.Type == SimulationEventType.ParticipantUncertainBlocked);
        var sxBlocked = blockedState.Nodes.Single(n => n.Id == "tx-server-x");
        var syBlocked = blockedState.Nodes.Single(n => n.Id == "tx-server-y");
        Assert.Contains("BLOCKED", sxBlocked.StatusSummary);
        Assert.Contains("BLOCKED", syBlocked.StatusSummary);
        Assert.Equal(NodeHealthStatus.Failed, blockedState.Nodes.Single(n => n.Id == "tx-coord").Health);

        // Recover Coordinator -> unblocks participants and commits atomically ($300, $400)
        engine.DispatchAction(new RecoverWorkerAction("tx-coord"));
        RunUntilIdle(engine);

        var recovered = engine.GetState();
        Assert.Contains(recovered.EventLog, e => e.Type == SimulationEventType.CoordinatorRecoveredUnblocked);
        Assert.Contains("$300", recovered.Nodes.Single(n => n.Id == "tx-server-x").StatusSummary);
        Assert.Contains("$400", recovered.Nodes.Single(n => n.Id == "tx-server-y").StatusSummary);
    }

    [Fact]
    public void DeterminismAndSingleStep_HoldForTwoPcOcc()
    {
        var e1 = new TwoPhaseCommitOccEngine(seed: 42);
        var e2 = new TwoPhaseCommitOccEngine(seed: 42);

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
