using WUWAScope.Simulation.Contracts;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.Simulation.Tests;

public sealed class KafkaStreamingEngineTests
{
    private static void RunUntilIdle(ISimulationEngine engine, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (!engine.Step().Executed) break;
        }
    }

    [Fact]
    public void InitialTimeline_PreservesAliceCausalOrderOnP0AndBobParallelOnP1WithZeroCopy()
    {
        var engine = ScenarioFactory.Create("kafka-streaming-isr", seed: 42);
        RunUntilIdle(engine);

        var state = engine.GetState();
        var aliceFetches = state.EventLog
            .Where(e => e.Type == SimulationEventType.KafkaConsumerFetched && e.Summary.Contains("Alice:"))
            .ToList();
        Assert.Equal(2, aliceFetches.Count);
        Assert.Contains("OrderCreate", aliceFetches[0].Summary);
        Assert.Contains("OrderCancel", aliceFetches[1].Summary);
        Assert.All(aliceFetches, e => Assert.Contains("P0", e.Summary));

        Assert.Contains(state.EventLog, e => e.Type == SimulationEventType.KafkaConsumerFetched && e.Summary.Contains("Bob:Checkout") && e.Summary.Contains("P1"));
        Assert.Equal(3, state.Metrics.CompletedTasks);
        Assert.Equal(3, state.Metrics.DispatchedTasks); // 3 sendfile() Zero-Copy fetches
    }

    [Fact]
    public void BrokerCrash_FailsOverLeaderAndBlocksAcksAllWhenBelowMinInSyncReplicas()
    {
        var engine = new KafkaStreamingEngine(seed: 42);
        RunUntilIdle(engine);

        // Crash Broker 1 (P0 Leader) -> ISR=2/3 (>= min=2), P0 fails over cleanly and acks=all still works!
        engine.DispatchAction(new CrashWorkerAction("kf-b1"));
        RunUntilIdle(engine);
        Assert.Contains(engine.GetState().EventLog, e => e.Type == SimulationEventType.KafkaLeaderFailover && e.Summary.Contains("P0 Leader"));

        engine.DispatchAction(new KafkaProduceRecordAction("Alice", "OrderPay"));
        RunUntilIdle(engine);
        Assert.Equal(4, engine.GetState().Metrics.CompletedTasks);

        // Crash Broker 2 as well -> ISR=1/3 (< min.insync.replicas=2) -> acks=all MUST reject!
        engine.DispatchAction(new CrashWorkerAction("kf-b2"));
        RunUntilIdle(engine);
        engine.DispatchAction(new KafkaProduceRecordAction("Alice", "BlockedWrite"));
        RunUntilIdle(engine);

        var blocked = engine.GetState();
        Assert.Contains(blocked.EventLog, e => e.Type == SimulationEventType.KafkaWriteRejectedMinIsr && e.Summary.Contains("NotEnoughReplicas"));
        Assert.Equal(1, blocked.Metrics.RetryCount); // 1 rejected write

        // Switching to acks=1 allows leader-only write even with ISR=1
        engine.DispatchAction(new KafkaToggleAcksModeAction());
        engine.DispatchAction(new KafkaProduceRecordAction("Alice", "FastAcks1"));
        RunUntilIdle(engine);
        Assert.Equal(5, engine.GetState().Metrics.CompletedTasks);
    }

    [Fact]
    public void DeterminismAndSingleStep_HoldForKafkaStreaming()
    {
        var e1 = new KafkaStreamingEngine(seed: 42);
        var e2 = new KafkaStreamingEngine(seed: 42);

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

    [Fact]
    public void PartitionForKey_IsDeterministicAcrossArbitraryKeys()
    {
        Assert.Equal(0, KafkaStreamingEngine.PartitionForKey("Alice"));
        Assert.Equal(1, KafkaStreamingEngine.PartitionForKey("Bob"));
        // Fixed expected values from 32-bit FNV-1a over UTF-8 (independent of process hash randomization).
        Assert.Equal(1, KafkaStreamingEngine.PartitionForKey("Charlie"));
        Assert.Equal(1, KafkaStreamingEngine.PartitionForKey("Dana"));
        Assert.Equal(0, KafkaStreamingEngine.PartitionForKey("order-42"));
        Assert.Equal(1, KafkaStreamingEngine.PartitionForKey("order-43"));
    }
}
