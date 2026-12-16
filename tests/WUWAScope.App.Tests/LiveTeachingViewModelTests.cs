using System.Diagnostics;
using WUWAScope.App.ViewModels;
using WUWAScope.Docker;

namespace WUWAScope.App.Tests;

public sealed class LiveTeachingViewModelTests
{
    private static LiveSnapshot Snapshot(string status = "Running", string? owner = "worker-1",
        int job = 1, int attempt = 1, params string[] online) =>
        new(job, attempt, status, owner, online.Length > 0 ? online : ["worker-1", "worker-2"], []);

    private static Dictionary<string, string> Containers(string worker1 = "exited") => new()
    {
        ["client"] = "running",
        ["coordinator"] = "running",
        ["worker-1"] = worker1,
        ["worker-2"] = "running"
    };

    [Fact]
    public void KeepsContainerStateSeparateFromCoordinatorRegistrationAndWork()
    {
        var vm = new LiveTeachingViewModel(["worker-1", "worker-2"]);
        var now = Stopwatch.GetTimestamp();
        vm.ApplyCoordinator(Snapshot(online: ["worker-1", "worker-2"]), now, DateTimeOffset.UtcNow);
        vm.ApplyContainers(Containers(), now, DateTimeOffset.UtcNow);

        var crashed = vm.BuildNodes(now).Single(n => n.Id == "worker-1");
        Assert.Equal("Docker: exited", crashed.ContainerLine);
        Assert.Equal(LiveTone.Failure, crashed.ContainerTone);
        Assert.Equal("Registered", crashed.SecondLine);
        Assert.Equal("J1 / A1 running", crashed.ThirdLine);

        var details = vm.Details("worker-1", now)!;
        Assert.Equal("exited", details.ContainerValue);
        Assert.Equal("registered", details.SecondValue);
        Assert.Equal("J1 / A1 running", details.ThirdValue);
        Assert.False(details.CanCrash);
        Assert.True(details.CanRestart);

        var busy = vm.Details("worker-2", now)!;
        Assert.Equal("running", busy.ContainerValue);
        Assert.Equal("No assignment", busy.ThirdValue);
        Assert.True(busy.CanCrash);
        Assert.False(busy.CanRestart);

        var coordinator = vm.Details("coordinator", now)!;
        Assert.Equal("J1 / T1 / Running", coordinator.SecondValue);
        Assert.Equal("2 of 2 registered", coordinator.ThirdValue);
        Assert.False(coordinator.IsWorker);
    }

    [Fact]
    public void OldReportsBecomeStaleWithoutHidingTheirLastValueOrClaimingOffline()
    {
        var vm = new LiveTeachingViewModel(["worker-1", "worker-2"]);
        var start = Stopwatch.GetTimestamp();
        vm.ApplyCoordinator(Snapshot(online: ["worker-1", "worker-2"]), start, DateTimeOffset.UtcNow);
        vm.ApplyContainers(Containers(), start, DateTimeOffset.UtcNow);
        var later = start + (long)(Stopwatch.Frequency * 5);

        Assert.Null(vm.FreshSnapshot(later));
        Assert.False(vm.CanSubmit(later));
        var node = vm.BuildNodes(later).Single(n => n.Id == "worker-1");
        Assert.Equal("Docker: stale", node.ContainerLine);
        Assert.Equal("Coordinator: stale", node.SecondLine);
        Assert.Equal("Work: stale", node.ThirdLine);

        var details = vm.Details("worker-1", later)!;
        Assert.Equal("stale", details.ContainerValue);
        Assert.Contains("last Docker container state report", details.ContainerDetail);
        Assert.Contains("exited", details.ContainerDetail);
        Assert.Equal("stale", details.SecondValue);
        Assert.Contains("listed worker-1 as registered", details.SecondDetail);
        Assert.Equal("stale", details.ThirdValue);
        Assert.False(details.CanCrash);
        Assert.False(details.CanRestart);
        Assert.Contains("stale", vm.DescribeStatus(later));
    }

    [Fact]
    public void MissingOrFailedObservationsAreUnknownUntilReportedAndAutomationNeedsEnoughWorkers()
    {
        var vm = new LiveTeachingViewModel(["worker-1", "worker-2"]);
        var now = Stopwatch.GetTimestamp();
        var unknown = vm.BuildNodes(now).Single(n => n.Id == "worker-1");
        Assert.Equal("Docker: unknown", unknown.ContainerLine);
        Assert.Equal("Coordinator: unknown", unknown.SecondLine);
        Assert.Equal("Work: unknown", unknown.ThirdLine);
        Assert.Equal("unknown", vm.Details("worker-1", now)!.ContainerValue);
        Assert.False(vm.CanSubmit(now));

        vm.ApplyCoordinator(Snapshot("Replied", null, 1, 1, "worker-1"), now, DateTimeOffset.UtcNow);
        Assert.True(vm.CanSubmit(now));
        Assert.False(vm.CanAutomateCrash(now));

        vm.ApplyContainers(new Dictionary<string, string> { ["client"] = "running" }, now, DateTimeOffset.UtcNow);
        var missing = vm.Details("worker-1", now)!;
        Assert.Equal("unknown", missing.ContainerValue);
        Assert.Contains("did not include worker-1", missing.ContainerDetail);
        Assert.False(missing.CanCrash);

        vm.MarkContainersFailed("Docker unavailable");
        Assert.Equal("stale", vm.Details("worker-1", now)!.ContainerValue);
        Assert.Contains("Docker unavailable", vm.Details("worker-1", now)!.ContainerDetail);
        Assert.Contains("Docker: stale", vm.BuildNodes(now).Single(n => n.Id == "worker-1").ContainerLine);
        Assert.Contains("container states stale", vm.DescribeStatus(now));

        vm.MarkCoordinatorFailed("Coordinator unavailable");
        Assert.Contains("coordinator state stale", vm.DescribeStatus(now));
        Assert.Contains("Coordinator unavailable", vm.Details("worker-1", now)!.SecondDetail);

        vm.StopObserving("Observation stopped for cleanup.");
        Assert.Equal("stale", vm.Details("worker-1", now)!.ContainerValue);
        Assert.Contains("Observation stopped for cleanup.", vm.Details("worker-1", now)!.ContainerDetail);
        vm.Clear();
        Assert.Equal("unknown", vm.Details("worker-1", now)!.ContainerValue);

        var replay = LiveTeachingViewModel.ReplayNodes(["worker-1", "worker-2"]);
        Assert.All(replay, node =>
        {
            Assert.Contains("not recorded", node.ContainerLine);
            Assert.Contains("not recorded", node.SecondLine);
            Assert.Equal(LiveTone.Neutral, node.ContainerTone);
        });
    }
}
