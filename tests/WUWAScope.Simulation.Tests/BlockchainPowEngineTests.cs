using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Tests;

public sealed class BlockchainPowEngineTests
{
    private static void RunUntilIdle(ISimulationEngine engine, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (!engine.Step().Executed) break;
        }
    }

    [Fact]
    public void ProofOfWork_FindsGenuineSha256LeadingZerosAndDetectsAnyTampering()
    {
        var (nonce, hash, attempts) = BlockchainPowEngine.SolveProofOfWork(1, "0000gen0", "Alice->Bob 5 ETH");
        Assert.StartsWith("00", hash);
        Assert.True(attempts >= 1);

        var parent = new BlockchainPowEngine.PowBlock("B0", 0, null, "00000000", "Genesis", 0, "0000gen0", "genesis");
        var validBlock = new BlockchainPowEngine.PowBlock("B1", 1, "B0", "0000gen0", "Alice->Bob 5 ETH", nonce, hash, "bc-miner-a");
        Assert.True(BlockchainPowEngine.VerifyBlockPow(validBlock, parent));

        // Altering a single character in transaction invalidates SHA-256 hash immediately!
        var tamperedBlock = validBlock with { TxSummary = "Alice->Mallory 5 ETH" };
        Assert.False(BlockchainPowEngine.VerifyBlockPow(tamperedBlock, parent));
    }

    [Fact]
    public void InitialTimeline_MinesBlockTriggersForkAndResolvesViaLongestChainReorg()
    {
        var engine = ScenarioFactory.Create("blockchain-pow-fork", seed: 42);
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.BlockMinedPow && e.Summary.Contains("B1A"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.ChainForkDetected && e.Summary.Contains("Height 2"));
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.LongestChainReorg && e.Summary.Contains("B3A") && e.Summary.Contains("B2B"));

        // All honest nodes converge to Height 3 (B3A), fork resolved (QueueDepth == 1)
        Assert.Equal(3, state.Metrics.PendingTasks);
        Assert.Equal(1, state.Metrics.QueueDepth);
        Assert.Equal(1, state.Metrics.CompletedTasks); // 1 longest-chain reorg completed
    }

    [Fact]
    public void TamperedBroadcast_IsCryptographicallyRejectedAndIsolatesNodeC()
    {
        var engine = new BlockchainPowEngine(seed: 42);
        RunUntilIdle(engine);

        engine.DispatchAction(new BroadcastTamperedBlockAction());
        RunUntilIdle(engine);

        var state = engine.GetState();
        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.TamperedBlockRejected && e.Summary.Contains("Node C"));
        Assert.Equal(1, state.Metrics.StaleResultsIgnored);

        var rogue = state.Nodes.Single(n => n.Id == "bc-rogue");
        Assert.Equal(NodeHealthStatus.Failed, rogue.Health);
        Assert.Contains("ISOLATED", rogue.StatusSummary);
    }

    [Fact]
    public void DeterminismAndSingleStep_HoldForBlockchainPow()
    {
        var e1 = new BlockchainPowEngine(seed: 42);
        var e2 = new BlockchainPowEngine(seed: 42);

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
