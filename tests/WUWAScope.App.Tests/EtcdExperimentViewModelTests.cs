using System.Text.Json;
using WUWAScope.App.ViewModels;
using WUWAScope.Docker;

namespace WUWAScope.App.Tests;

public sealed class EtcdExperimentViewModelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Services = ["etcd-1", "etcd-2", "etcd-3"];

    private sealed class Clock
    {
        public DateTimeOffset Now { get; set; } = T0;
        public DateTimeOffset Read() => Now;
    }

    private static string IdOf(string service) => service switch
    {
        "etcd-1" => "1",
        "etcd-2" => "2",
        "etcd-3" => "3",
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    private static EtcdNode Node(
        string service,
        string leader = "etcd-1",
        long revision = 1,
        string cluster = "100",
        string container = "running",
        string? error = null,
        string? memberId = null,
        bool? voting = true)
    {
        if (error is not null)
        {
            return new EtcdNode(service, container, null, null, null, null, null, error);
        }

        return new EtcdNode(
            service,
            container,
            cluster,
            memberId ?? IdOf(service),
            IdOf(leader),
            revision,
            voting,
            null);
    }

    private static EtcdNode Stopped(string service) =>
        Node(service, container: "exited", error: "Container state is exited; no etcd request was sent.");

    private static EtcdNode[] Healthy(string leader = "etcd-1", long revision = 1) =>
        Services.Select(service => Node(service, leader, revision)).ToArray();

    private static EtcdNode[] AfterStop(string stopped, string newLeader, long survivorRevision = 5) =>
        Services.Select(service => string.Equals(service, stopped, StringComparison.Ordinal)
            ? Stopped(service)
            : Node(service, newLeader, survivorRevision)).ToArray();

    private static (EtcdExperimentViewModel Vm, Clock Clock) NewViewModel(string? folder = null)
    {
        var clock = new Clock();
        var vm = new EtcdExperimentViewModel("run-1", "/wuwascope/run-1/baseline", folder, clock.Read);
        return (vm, clock);
    }

    private static void DeployAndBaseline(EtcdExperimentViewModel vm, Clock clock, string value = "alpha")
    {
        clock.Now = T0;
        vm.BeginDeploy();
        vm.CompleteDeploy();
        vm.ApplyObservation(Healthy(), clock.Now);
        vm.BeginBaseline(value);
        vm.CompleteBaseline(new EtcdValue(value, 1), new EtcdValue(value, 1));
        Assert.Equal(EtcdVerdict.Passed, vm.BaselineVerdict);
    }

    private static EtcdStopTarget StopLeader(EtcdExperimentViewModel vm, Clock clock)
    {
        vm.Select("etcd-1");
        clock.Now = T0.AddSeconds(1);
        var target = vm.GetStopTarget(clock.Now);
        Assert.NotNull(target);
        vm.BeginStop(target!);
        clock.Now = T0.AddSeconds(2);
        vm.CompleteStop(clock.Now);
        return target!;
    }

    private static void CompleteClientCheck(EtcdExperimentViewModel vm, Clock clock)
    {
        Assert.True(vm.CanVerifyFailover);
        clock.Now = T0.AddSeconds(5);
        vm.BeginClientVerification("beta");
        Assert.True(vm.CompleteOriginalRead(new EtcdValue("alpha", 1)));
        Assert.True(vm.CompleteSecondWrite(new EtcdValue("beta", 7)));
        vm.CompleteSecondRead(new EtcdValue("beta", 7));
        Assert.Equal(EtcdVerdict.Passed, vm.ClientVerdict);
    }

    [Fact]
    public void DeployAndBaselineGateTheStopTargetAndFreshObservationsAreRequired()
    {
        var (vm, clock) = NewViewModel();

        vm.BeginDeploy();
        vm.CompleteDeploy();
        Assert.Null(vm.GetStopTarget(clock.Now));

        vm.ApplyObservation(Healthy(), clock.Now);
        Assert.Equal("100", vm.ClusterId);
        Assert.NotNull(vm.ClusterBaselineRef);
        Assert.Null(vm.GetStopTarget(clock.Now));

        vm.BeginBaseline("alpha");
        Assert.Equal(EtcdVerdict.Pending, vm.BaselineVerdict);
        vm.CompleteBaseline(new EtcdValue("alpha", 1), new EtcdValue("alpha", 1));
        Assert.Equal(EtcdVerdict.Passed, vm.BaselineVerdict);
        Assert.Equal(1, vm.BaselineRevision);

        vm.Select("etcd-2");
        clock.Now = T0.AddSeconds(1);
        Assert.Null(vm.GetStopTarget(clock.Now));
        var followerStep = vm.BuildSteps(clock.Now, busy: false).Single(step => step.Number == 3);
        Assert.Equal("Select the reported leader", followerStep.Status);
        Assert.False(followerStep.ActionEnabled);

        vm.Select("etcd-1");
        var target = vm.GetStopTarget(clock.Now);
        Assert.NotNull(target);
        Assert.Equal("etcd-1", target!.Service);
        Assert.Equal("1", target.MemberId);
        Assert.Equal("1", target.LeaderId);

        var leaderStep = vm.BuildSteps(clock.Now, busy: false).Single(step => step.Number == 3);
        Assert.Equal("Ready", leaderStep.Status);
        Assert.True(leaderStep.ActionEnabled);

        clock.Now = T0.AddSeconds(5);
        Assert.Null(vm.GetStopTarget(clock.Now));
    }

    [Fact]
    public void HealthyStopFollowerChecksAndRejoinPassWithEvidenceReferences()
    {
        var (vm, clock) = NewViewModel();
        DeployAndBaseline(vm, clock);
        StopLeader(vm, clock);
        Assert.Equal(EtcdVerdict.Pending, vm.LeadershipCheck.Verdict);

        clock.Now = T0.AddSeconds(3);
        vm.ApplyObservation(AfterStop("etcd-1", "etcd-2"), clock.Now);

        Assert.Equal(EtcdVerdict.Passed, vm.LeadershipCheck.Verdict);
        Assert.Equal("2", vm.NewLeaderId);
        Assert.Equal("etcd-2", vm.NewLeaderService);
        Assert.Contains("within the declared 30 s window", vm.LeadershipCheck.Reason);
        Assert.NotEmpty(vm.LeadershipCheck.References);
        Assert.DoesNotContain(vm.LeadershipCheck.References, id => LogKind(vm, id) == "gap");

        CompleteClientCheck(vm, clock);
        Assert.Equal(EtcdVerdict.Passed, vm.ClientCheck.Verdict);
        Assert.Contains(vm.LeadershipCheck.References, vm.ClientCheck.References.Contains);
        Assert.NotEmpty(vm.ClientCheck.References);

        Assert.True(vm.CanRestart);
        clock.Now = T0.AddSeconds(6);
        vm.BeginRestart();
        Assert.Equal(7, vm.CatchUpTargetRevision);
        clock.Now = T0.AddSeconds(7);
        vm.CompleteRestart(clock.Now);

        clock.Now = T0.AddSeconds(8);
        vm.ApplyObservation(Services.Select(service => Node(service, "etcd-2", 7)).ToArray(), clock.Now);

        Assert.Equal(EtcdVerdict.Passed, vm.RejoinCheck.Verdict);
        Assert.Contains("original member ID 1", vm.RejoinCheck.Reason);
        Assert.Contains("at least the catch-up target 7", vm.RejoinCheck.Reason);
        Assert.NotEmpty(vm.RejoinCheck.References);
        Assert.All(vm.BuildChecks(), check => Assert.Equal("Passed", check.VerdictText));
        Assert.All(vm.BuildChecks(), check => Assert.Contains("Refs:", check.ReferencesText));
    }

    [Fact]
    public void SurvivorObservationGapMakesLeadershipInconclusiveButClientCheckStaysIndependent()
    {
        var (vm, clock) = NewViewModel();
        DeployAndBaseline(vm, clock);
        StopLeader(vm, clock);

        clock.Now = T0.AddSeconds(3);
        var withGap = new[]
        {
            Stopped("etcd-1"),
            Node("etcd-2", "etcd-2", 5),
            Node("etcd-3", container: "running", error: "etcd request to etcd-3 failed: timeout")
        };
        vm.ApplyObservation(withGap, clock.Now);
        Assert.Equal(EtcdVerdict.Pending, vm.LeadershipCheck.Verdict);
        Assert.Equal("Waiting", vm.BuildChecks().Single(c => c.Name == "Leadership change").VerdictText);
        var log = vm.DescribeEvidence();
        Assert.Contains("Observation gap while waiting for a new leader", log);
        Assert.Contains("etcd-3", log);

        clock.Now = T0.AddSeconds(4);
        vm.ApplyObservation(AfterStop("etcd-1", "etcd-2"), clock.Now);
        Assert.True(vm.NewLeaderObserved);
        Assert.Equal(EtcdVerdict.Inconclusive, vm.LeadershipCheck.Verdict);
        Assert.Contains("observations had gaps", vm.LeadershipCheck.Reason);
        Assert.Contains(vm.LeadershipCheck.References, id => LogKind(vm, id) == "gap");

        // The client check depends on an observed new leader and actual request results,
        // not on whether the election's timing had observation gaps.
        CompleteClientCheck(vm, clock);
        Assert.Equal(EtcdVerdict.Passed, vm.ClientCheck.Verdict);
    }

    [Fact]
    public void ChangedTargetBeforeStopMarksAllChecksInconclusive()
    {
        var (vm, clock) = NewViewModel();
        DeployAndBaseline(vm, clock);
        vm.Select("etcd-1");
        clock.Now = T0.AddSeconds(1);
        var target = vm.GetStopTarget(clock.Now);
        Assert.NotNull(target);
        vm.BeginStop(target!);

        clock.Now = T0.AddSeconds(2);
        vm.ApplyObservation(Healthy("etcd-2"), clock.Now);
        vm.FailStop("Refusing to stop etcd-1: the members do not unanimously report the target as leader.", false, clock.Now);

        Assert.True(vm.StopTargetChanged);
        Assert.True(vm.StopFailed);
        Assert.Equal(EtcdVerdict.Inconclusive, vm.LeadershipCheck.Verdict);
        Assert.Equal(EtcdVerdict.Inconclusive, vm.ClientCheck.Verdict);
        Assert.Equal(EtcdVerdict.Inconclusive, vm.RejoinCheck.Verdict);
        Assert.Contains("reported leader changed", vm.LeadershipCheck.Reason);
        Assert.Contains(vm.LeadershipCheck.References, id => LogKind(vm, id) == "observation");
        Assert.Contains("target changed", vm.BuildSteps(clock.Now, false).Single(step => step.Number == 3).Status);
        Assert.False(vm.CanRestart);
        Assert.Null(vm.GetStopTarget(clock.Now));

        vm.FailStop("second call should not be used", true, clock.Now);
        Assert.True(vm.StopFailed);
    }

    [Fact]
    public void NoNewLeaderUnderContinuousObservationFailsButStaleObservationIsInconclusive()
    {
        var (continuous, clock) = NewViewModel();
        DeployAndBaseline(continuous, clock);
        StopLeader(continuous, clock);
        var disagreement = new[]
        {
            Stopped("etcd-1"),
            Node("etcd-2", "etcd-2", 5),
            Node("etcd-3", "etcd-3", 5)
        };

        for (var second = 3; second < 30; second++)
        {
            clock.Now = T0.AddSeconds(second);
            continuous.ApplyObservation(disagreement, clock.Now);
        }

        Assert.Equal(EtcdVerdict.Pending, continuous.LeadershipCheck.Verdict);
        clock.Now = T0.AddSeconds(32); // Stop completed at T0+2; resolve at the exact 30 s deadline.
        continuous.ApplyObservation(disagreement, clock.Now);
        Assert.Equal(EtcdVerdict.Failed, continuous.LeadershipCheck.Verdict);
        Assert.Contains("No single new leader", continuous.LeadershipCheck.Reason);
        Assert.Equal(EtcdVerdict.Inconclusive, continuous.ClientCheck.Verdict);
        Assert.Contains("No new leader was reported", continuous.ClientCheck.Reason);

        var (stale, staleClock) = NewViewModel();
        DeployAndBaseline(stale, staleClock);
        StopLeader(stale, staleClock);
        staleClock.Now = T0.AddSeconds(3);
        stale.ApplyObservation(disagreement, staleClock.Now);
        staleClock.Now = T0.AddSeconds(32);
        stale.EvaluateTime(staleClock.Now);

        Assert.Equal(EtcdVerdict.Inconclusive, stale.LeadershipCheck.Verdict);
        Assert.Contains("observation gaps", stale.LeadershipCheck.Reason);
        Assert.Contains(stale.LeadershipCheck.References, id => LogKind(stale, id) == "gap");
    }

    [Fact]
    public void MissingClusterIdMakesRejoinInconclusiveEvenWhenMemberAndRevisionMatch()
    {
        var (vm, clock) = NewViewModel();
        DeployAndBaseline(vm, clock);
        StopLeader(vm, clock);
        clock.Now = T0.AddSeconds(3);
        vm.ApplyObservation(AfterStop("etcd-1", "etcd-2"), clock.Now);
        CompleteClientCheck(vm, clock);
        vm.BeginRestart();
        clock.Now = T0.AddSeconds(7);
        vm.CompleteRestart(clock.Now);

        clock.Now = T0.AddSeconds(8);
        vm.ApplyObservation(new[]
        {
            Node("etcd-1", "etcd-2", 7, cluster: null!),
            Node("etcd-2", "etcd-2", 7),
            Node("etcd-3", "etcd-2", 7)
        }, clock.Now);

        Assert.Equal(EtcdVerdict.Pending, vm.RejoinCheck.Verdict);
        clock.Now = T0.AddSeconds(9);
        vm.ApplyObservation(new[]
        {
            Node("etcd-1", "etcd-2", 7),
            Node("etcd-2", "etcd-2", 7),
            Node("etcd-3", "etcd-2", 7)
        }, clock.Now);
        Assert.Equal(EtcdVerdict.Inconclusive, vm.RejoinCheck.Verdict);
        Assert.Contains("observations had gaps", vm.RejoinCheck.Reason);
    }

    [Fact]
    public void ClientVerificationDistinguishesWrongValueFromFailureAndCancellation()
    {
        var (wrong, clock) = NewViewModel();
        DeployAndBaseline(wrong, clock);
        StopLeader(wrong, clock);
        clock.Now = T0.AddSeconds(3);
        wrong.ApplyObservation(AfterStop("etcd-1", "etcd-2"), clock.Now);
        Assert.True(wrong.CanVerifyFailover);

        wrong.BeginClientVerification("beta");
        Assert.True(wrong.SecondValueDiffers("beta"));
        Assert.False(wrong.SecondValueDiffers("alpha"));
        Assert.False(wrong.SecondValueDiffers("  "));
        Assert.False(wrong.CompleteOriginalRead(new EtcdValue("changed", 1)));
        Assert.Equal(EtcdVerdict.Failed, wrong.ClientCheck.Verdict);
        Assert.Contains("instead of the baseline value", wrong.ClientCheck.Reason);
        Assert.False(wrong.CanVerifyFailover);

        var (cancelled, cancelClock) = NewViewModel();
        DeployAndBaseline(cancelled, cancelClock);
        StopLeader(cancelled, cancelClock);
        cancelClock.Now = T0.AddSeconds(3);
        cancelled.ApplyObservation(AfterStop("etcd-1", "etcd-2"), cancelClock.Now);
        cancelled.BeginClientVerification("beta");
        cancelled.FailClient("Post-failover verification", "cancelled or timed out", cancelled: true);
        Assert.Equal(EtcdVerdict.Inconclusive, cancelled.ClientCheck.Verdict);
        Assert.Contains("cancelled or timed out", cancelled.ClientCheck.Reason);
    }

    [Fact]
    public void RejoinChecksOriginalMemberIdCatchUpRevisionDeadlineAndObservationGaps()
    {
        var (vm, clock) = NewViewModel();
        DeployAndBaseline(vm, clock);
        StopLeader(vm, clock);
        clock.Now = T0.AddSeconds(3);
        vm.ApplyObservation(AfterStop("etcd-1", "etcd-2"), clock.Now);
        CompleteClientCheck(vm, clock);
        vm.BeginRestart();
        clock.Now = T0.AddSeconds(7);
        vm.CompleteRestart(clock.Now);
        Assert.Equal(7, vm.CatchUpTargetRevision);

        clock.Now = T0.AddSeconds(8);
        vm.ApplyObservation(new[]
        {
            Node("etcd-1", "etcd-2", 6),
            Node("etcd-2", "etcd-2", 7),
            Node("etcd-3", "etcd-2", 7)
        }, clock.Now);
        Assert.Equal(EtcdVerdict.Pending, vm.RejoinCheck.Verdict);

        clock.Now = T0.AddSeconds(9);
        vm.ApplyObservation(new[]
        {
            Node("etcd-1", "etcd-2", 8, memberId: "999"),
            Node("etcd-2", "etcd-2", 8),
            Node("etcd-3", "etcd-2", 8)
        }, clock.Now);
        Assert.Equal(EtcdVerdict.Failed, vm.RejoinCheck.Verdict);
        Assert.Contains("member ID 999", vm.RejoinCheck.Reason);

        var (late, lateClock) = NewViewModel();
        DeployAndBaseline(late, lateClock);
        StopLeader(late, lateClock);
        lateClock.Now = T0.AddSeconds(3);
        late.ApplyObservation(AfterStop("etcd-1", "etcd-2"), lateClock.Now);
        CompleteClientCheck(late, lateClock);
        late.BeginRestart();
        lateClock.Now = T0.AddSeconds(7);
        late.CompleteRestart(lateClock.Now);
        for (var second = 8; second <= 37; second++)
        {
            lateClock.Now = T0.AddSeconds(second);
            late.ApplyObservation(new[]
            {
                Node("etcd-1", "etcd-2", 6),
                Node("etcd-2", "etcd-2", 7),
                Node("etcd-3", "etcd-2", 7)
            }, lateClock.Now);
        }

        lateClock.Now = T0.AddSeconds(38);
        late.EvaluateTime(lateClock.Now);
        Assert.Equal(EtcdVerdict.Failed, late.RejoinCheck.Verdict);
        Assert.Contains("below the catch-up target 7", late.RejoinCheck.Reason);

        var (gap, gapClock) = NewViewModel();
        DeployAndBaseline(gap, gapClock);
        StopLeader(gap, gapClock);
        gapClock.Now = T0.AddSeconds(3);
        gap.ApplyObservation(AfterStop("etcd-1", "etcd-2"), gapClock.Now);
        CompleteClientCheck(gap, gapClock);
        gap.BeginRestart();
        gapClock.Now = T0.AddSeconds(7);
        gap.CompleteRestart(gapClock.Now);
        gapClock.Now = T0.AddSeconds(8);
        gap.MarkObservationFailed("Docker query timed out", gapClock.Now);
        Assert.Equal(EtcdVerdict.Pending, gap.RejoinCheck.Verdict);
        gapClock.Now = T0.AddSeconds(9);
        gap.ApplyObservation(Services.Select(service => Node(service, "etcd-2", 7)).ToArray(), gapClock.Now);
        Assert.Equal(EtcdVerdict.Inconclusive, gap.RejoinCheck.Verdict);
        Assert.Contains("observations had gaps", gap.RejoinCheck.Reason);
    }

    [Fact]
    public void CleanupOrLeaveMarksUnfinishedChecksInconclusiveAndStopsObservation()
    {
        var (vm, clock) = NewViewModel();
        DeployAndBaseline(vm, clock);
        StopLeader(vm, clock);
        Assert.Equal(EtcdVerdict.Pending, vm.LeadershipCheck.Verdict);
        Assert.Equal(EtcdVerdict.NotStarted, vm.ClientCheck.Verdict);
        Assert.Equal(EtcdVerdict.NotStarted, vm.RejoinCheck.Verdict);

        vm.BeginCleanup();
        Assert.All(vm.Checks, check =>
        {
            Assert.Equal(EtcdVerdict.Inconclusive, check.Verdict);
            Assert.Contains("Run ended before this check was established", check.Reason);
            Assert.NotEmpty(check.References);
        });
        Assert.All(vm.BuildMembers(clock.Now), member => Assert.Equal("stale", member.RoleText));
        Assert.Contains("Cleanup requested", vm.DescribeObservation(clock.Now));
    }

    [Fact]
    public void MemberViewsShowActualReportsStopErrorAndStaleAge()
    {
        var (vm, clock) = NewViewModel();
        var initial = vm.BuildMembers(clock.Now);
        Assert.All(initial, member =>
        {
            Assert.Equal("unknown", member.RoleText);
            Assert.Equal("Not observed yet", member.AgeText);
        });
        Assert.Contains("No etcd observation yet", vm.DescribeObservation(clock.Now));

        vm.ApplyObservation(Healthy(), clock.Now);
        var fresh = vm.BuildMembers(clock.Now.AddSeconds(1));
        Assert.Equal("Leader", fresh[0].RoleText);
        Assert.Equal("running", fresh[0].ContainerState);
        Assert.Equal("reported", fresh[0].StatusText);
        Assert.Equal("100", fresh[0].ClusterId);
        Assert.Equal("1", fresh[0].MemberId);
        Assert.Equal("Follower", fresh[1].RoleText);
        Assert.Contains("Observed 1.0 s ago", fresh[0].AgeText);

        var stale = vm.BuildMembers(clock.Now.AddSeconds(5));
        Assert.All(stale, member =>
        {
            Assert.Equal("stale", member.RoleText);
            Assert.Equal("running", member.ContainerState);
            Assert.Equal("stale", member.StatusText);
            Assert.Equal("stale", member.ClusterId);
            Assert.Equal("stale", member.MemberId);
            Assert.Equal("stale", member.Revision);
        });
        Assert.Contains("Stale", vm.DescribeObservation(clock.Now.AddSeconds(5)));

        vm.MarkObservationFailed("Docker query timed out", clock.Now.AddSeconds(1));
        Assert.All(vm.BuildMembers(clock.Now.AddSeconds(1)), member => Assert.Equal("stale", member.RoleText));
        Assert.Contains("Docker query timed out", vm.DescribeObservation(clock.Now.AddSeconds(1)));

        var stopped = Node("etcd-1", container: "exited", error: "Container state is exited; no etcd request was sent.");
        vm.ApplyObservation(new[]
        {
            stopped,
            Node("etcd-2", "etcd-2", 5),
            Node("etcd-3", "etcd-2", 5)
        }, clock.Now.AddSeconds(2));
        var stoppedView = vm.BuildMembers(clock.Now.AddSeconds(2))[0];
        Assert.Equal("unknown", stoppedView.RoleText);
        Assert.Equal("exited", stoppedView.ContainerState);
        Assert.Equal("no report", stoppedView.StatusText);
        Assert.Equal("unknown", stoppedView.MemberId);
        Assert.Contains("did not answer", stoppedView.Detail);
        Assert.Contains("Container state is exited", stoppedView.ErrorText);
    }

    [Fact]
    public void EvidenceIsSavedToDedicatedFolderAndLeavesRecordingsUntouched()
    {
        var root = Path.Combine(Path.GetTempPath(), "WUWAScope-etcd-tests-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "etcd-evidence");
        try
        {
            var (vm, clock) = NewViewModel(folder);
            var path = Path.Combine(folder, "run-1.json");
            vm.SaveEvidence();
            Assert.True(File.Exists(path));
            Assert.Equal(path, vm.EvidencePath);
            Assert.Null(vm.EvidenceError);
            Assert.Contains(folder, vm.EvidenceDescription);

            DeployAndBaseline(vm, clock);
            StopLeader(vm, clock);
            clock.Now = T0.AddSeconds(3);
            vm.ApplyObservation(AfterStop("etcd-1", "etcd-2"), clock.Now);
            CompleteClientCheck(vm, clock);
            vm.SaveEvidence();

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var rootElement = document.RootElement;
            Assert.Equal("etcd/native-v1", rootElement.GetProperty("Template").GetString());
            Assert.Equal("run-1", rootElement.GetProperty("RunId").GetString());
            Assert.Equal("/wuwascope/run-1/baseline", rootElement.GetProperty("Key").GetString());
            Assert.Equal(30, rootElement.GetProperty("ObservationDeadlineSeconds").GetInt32());
            Assert.True(rootElement.GetProperty("Events").GetArrayLength() > 0);
            Assert.Equal(3, rootElement.GetProperty("Checks").GetArrayLength());
            Assert.False(Directory.Exists(Path.Combine(root, "recordings")));

            var defaultFolder = EtcdExperimentViewModel.DefaultEvidenceFolder;
            Assert.EndsWith(Path.Combine("WUWAScope", "etcd-evidence"), defaultFolder);
            Assert.DoesNotContain(Path.Combine("WUWAScope", "recordings"), defaultFolder);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string LogKind(EtcdExperimentViewModel vm, int id)
    {
        var line = vm.DescribeEvidence()
            .Split(Environment.NewLine)
            .FirstOrDefault(item => item.StartsWith($"#{id} ", StringComparison.Ordinal));
        Assert.NotNull(line);
        var text = line![line.IndexOf("   ", StringComparison.Ordinal)..].Trim();
        if (text.Contains("Observation gap", StringComparison.Ordinal)) return "gap";
        if (text.Contains("After the stop,", StringComparison.Ordinal) ||
            text.Contains("Fresh observation", StringComparison.Ordinal) ||
            text.Contains("observation", StringComparison.OrdinalIgnoreCase)) return "observation";
        if (text.Contains("Stop requested", StringComparison.Ordinal) ||
            text.Contains("Docker reported the stop", StringComparison.Ordinal)) return "stop";
        return "other";
    }
}
