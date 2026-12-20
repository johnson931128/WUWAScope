using System.Text.Json;
using WUWAScope.App.ViewModels;
using WUWAScope.Docker;

namespace WUWAScope.App.Tests;

public sealed class ClusterLabSessionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);

    private sealed class Clock
    {
        public DateTimeOffset Now { get; set; } = T0;
        public DateTimeOffset Read() => Now;
    }

    private static ClusterLabSession CreateSession(Clock clock, bool peerTopology = false) =>
        new(
            runId: "wuwa-0123456789abcdef0123456789abcdef",
            templateId: "redis-primary-replicas-v1",
            image: "redis:8.6.10-alpine",
            evidenceFolder: "redis-evidence",
            recoveryTarget: "recovered replica",
            evidenceLimit: "Bounded observation only.",
            restartOutcome: "Docker reports running.",
            manualReadOutcome: "Manual read only.",
            peerTopology: peerTopology,
            hasRecoveryCheck: true,
            clock: clock.Read);

    [Fact]
    public void RecoveryWorkflow_PassesOnMatchingReadAndRecordsAllReferences()
    {
        var clock = new Clock();
        var session = CreateSession(clock);
        session.RecordDeployed();
        session.RecordObservation([
            new LabNode("redis-primary", "running", "master", "role=master", null),
            new LabNode("redis-replica-1", "running", "slave", "role=slave", null)
        ]);

        // Baseline write before stop
        session.ValidateWrite("v1");
        session.RecordWrite("v1", "ok");

        // Stop replica 1
        session.ValidateStop("redis-replica-1", canStop: true);
        session.BeginStopAttempt();
        session.RecordStopCompleted("redis-replica-1");
        session.RecordObservation([
            new LabNode("redis-primary", "running", "master", "role=master", null),
            new LabNode("redis-replica-1", "exited", null, null, "container exited")
        ]);

        // Cannot reuse the pre-stop value
        Assert.Throws<InvalidOperationException>(() => session.ValidateWrite("v1"));

        // Write different value while replica is stopped
        session.ValidateWrite("v2");
        session.RecordWrite("v2", "ok");

        // Restart replica and observe running
        session.ValidateRestart("redis-replica-1");
        session.RecordRestartCompleted("redis-replica-1");
        session.RecordObservation([
            new LabNode("redis-primary", "running", "master", "role=master", null),
            new LabNode("redis-replica-1", "running", "slave", "role=slave", null)
        ]);

        // Cannot write again before verifying
        Assert.Throws<InvalidOperationException>(() => session.ValidateWrite("v3"));

        var target = session.ValidateVerify();
        Assert.Equal("redis-replica-1", target);
        session.RecordVerifyResult(target, "v2");

        Assert.True(session.Verified);
        Assert.StartsWith("Passed — recovered replica returned the latest value", session.VerdictText);
        Assert.Contains("Refs: #", session.VerdictText);
    }

    [Fact]
    public void RecoveryWorkflow_FailsOnMismatchAndInvalidatesOnLaterWrite()
    {
        var clock = new Clock();
        var session = CreateSession(clock);
        session.RecordDeployed();
        session.RecordObservation([new LabNode("redis-replica-1", "running", "slave", null, null)]);

        session.ValidateStop("redis-replica-1", canStop: true);
        session.BeginStopAttempt();
        session.RecordStopCompleted("redis-replica-1");
        session.RecordObservation([new LabNode("redis-replica-1", "exited", null, null, "exited")]);

        session.ValidateWrite("v2");
        session.RecordWrite("v2", "ok");
        session.RecordRestartCompleted("redis-replica-1");
        session.RecordObservation([new LabNode("redis-replica-1", "running", "slave", null, null)]);

        session.RecordVerifyResult("redis-replica-1", "stale-v1");
        Assert.StartsWith("Failed — recovered replica did not return", session.VerdictText);

        // Subsequent write invalidates the completed check cleanly
        session.ValidateWrite("v3");
        session.RecordWrite("v3", "ok");
        Assert.True(session.CheckInvalidated);
        Assert.False(session.Verified);
        Assert.StartsWith("Inconclusive — a later write invalidated the recovery check.", session.VerdictText);
    }

    [Fact]
    public void StaleObservationAndSecondStop_AreRejected()
    {
        var clock = new Clock();
        var session = CreateSession(clock);
        session.RecordDeployed();
        session.RecordObservation([new LabNode("redis-replica-1", "running", "slave", null, null)]);

        // Advance past 5-second freshness window
        clock.Now = T0.AddSeconds(6);
        Assert.False(session.IsFreshObservation());
        Assert.True(session.IsNodeStale(session.GetNode("redis-replica-1")));
        Assert.False(session.CanEnableStop(false, false, "redis-replica-1", adapterCanStop: true));
        Assert.Throws<InvalidOperationException>(() => session.ValidateStop("redis-replica-1", canStop: true));

        // Refresh observation, allow one stop, reject a second stop attempt
        session.RecordObservation([new LabNode("redis-replica-1", "running", "slave", null, null)]);
        session.ValidateStop("redis-replica-1", canStop: true);
        session.BeginStopAttempt();
        Assert.Throws<InvalidOperationException>(() => session.ValidateStop("redis-replica-1", canStop: true));
    }

    [Fact]
    public void SaveEvidenceTo_WritesAtomicallyAndIncludesSaveEvent()
    {
        var clock = new Clock();
        var session = CreateSession(clock);
        session.RecordDeployed();

        var tempDir = Path.Combine(Path.GetTempPath(), "wuwascope-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(tempDir, "evidence.json");
            session.SaveEvidenceTo(path);

            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var events = doc.RootElement.GetProperty("events");
            Assert.True(events.GetArrayLength() >= 2);
            Assert.Equal("Save evidence", events[events.GetArrayLength() - 1].GetProperty("Kind").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RunJournal_ReportsPassedFailedAndInconclusiveForSingleAcceptance()
    {
        var passed = new RunJournal("run-1", ["worker-1", "worker-2"], 650);
        passed.Observe(new LiveSnapshot(
            Job: 1, Attempt: 1, Status: "done", Owner: "worker-1", Online: ["worker-1", "worker-2"],
            [
                new Observation(1, T0, "submit", 1, 0, "submit", null),
                new Observation(2, T0.AddMilliseconds(50), "accept", 1, 1, "accept", "worker-1"),
                new Observation(3, T0.AddMilliseconds(60), "reply", 1, 1, "reply", "worker-1")
            ]));
        Assert.Contains("Passed: one acceptance #2", passed.Review(1));

        var duplicate = new RunJournal("run-2", ["worker-1", "worker-2"], 650);
        duplicate.Observe(new LiveSnapshot(
            Job: 1, Attempt: 2, Status: "done", Owner: "worker-2", Online: ["worker-1", "worker-2"],
            [
                new Observation(1, T0, "submit", 1, 0, "submit", null),
                new Observation(2, T0.AddMilliseconds(50), "accept", 1, 1, "accept", "worker-1"),
                new Observation(3, T0.AddMilliseconds(55), "accept", 1, 2, "accept", "worker-2")
            ]));
        Assert.Contains("Failed: multiple acceptances #2, #3", duplicate.Review(1));

        var gapped = new RunJournal("run-3", ["worker-1", "worker-2"], 650);
        gapped.Observe(new LiveSnapshot(
            Job: 1, Attempt: 1, Status: "done", Owner: "worker-1", Online: ["worker-1", "worker-2"],
            [
                new Observation(1, T0, "submit", 1, 0, "submit", null),
                new Observation(3, T0.AddMilliseconds(50), "accept", 1, 1, "accept", "worker-1"),
                new Observation(4, T0.AddMilliseconds(60), "reply", 1, 1, "reply", "worker-1")
            ]));
        Assert.True(gapped.Gap);
        Assert.Contains("Inconclusive", gapped.Review(1));
    }
}
