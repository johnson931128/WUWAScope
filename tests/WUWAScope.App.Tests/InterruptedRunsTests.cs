using WUWAScope.App.ViewModels;

namespace WUWAScope.App.Tests;

public sealed class InterruptedRunsTests
{
    [Fact]
    public async Task SelectingRun_InspectsOnlyThatRun_AndIgnoresStaleResult()
    {
        IReadOnlyList<string> ids = ["run-a", "run-b"];
        var gates = new Dictionary<string, TaskCompletionSource<IReadOnlyDictionary<string, string>>>();
        var requests = new List<(string Id, CancellationToken Token)>();
        var vm = new InterruptedRunsViewModel(
            () => ids,
            (id, token) =>
            {
                requests.Add((id, token));
                var gate = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                gates[id] = gate;
                return gate.Task;
            },
            (_, _) => Task.CompletedTask);

        vm.Refresh();
        Assert.Equal(["run-a", "run-b"], vm.RunIds);

        var first = vm.SelectAsync("run-a");
        Assert.True(vm.IsInspecting);
        Assert.Equal("run-a", vm.SelectedRunId);
        var firstToken = requests[0].Token;

        var second = vm.SelectAsync("run-b");
        Assert.True(firstToken.IsCancellationRequested);
        Assert.Equal("run-b", vm.SelectedRunId);
        Assert.Equal(2, requests.Count);
        Assert.Equal("run-b", requests[1].Id);

        gates["run-b"].SetResult(new Dictionary<string, string>
        {
            ["worker-2"] = "running",
            ["client"] = "running",
            ["coordinator"] = "exited"
        });
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsInspecting);
        Assert.Equal("run-b", vm.InspectedRunId);
        Assert.Equal(
            [new RunContainerState("client", "running"),
             new RunContainerState("coordinator", "exited"),
             new RunContainerState("worker-2", "running")],
            vm.ContainerStates);

        // A late result for the previous selection must not replace run-b's states.
        gates["run-a"].SetResult(new Dictionary<string, string> { ["client"] = "dead" });
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("run-b", vm.InspectedRunId);
        Assert.DoesNotContain(vm.ContainerStates!, row => row.State == "dead");
        Assert.False(vm.NoticeIsError);
    }

    [Fact]
    public async Task InspectFailure_AndRefreshRace_ShowSimpleMessagesAndClearSelection()
    {
        IReadOnlyList<string> ids = ["run-a"];
        var vm = new InterruptedRunsViewModel(
            () => ids,
            (_, _) => throw new InvalidOperationException("Docker Desktop is not running."),
            (_, _) => Task.CompletedTask);

        vm.Refresh();
        await vm.SelectAsync("run-a");
        Assert.False(vm.IsInspecting);
        Assert.Null(vm.ContainerStates);
        Assert.True(vm.NoticeIsError);
        Assert.Contains("Could not inspect run-a", vm.Notice);
        Assert.Contains("Docker Desktop is not running.", vm.Notice);

        ids = [];
        vm.Refresh();
        Assert.Null(vm.SelectedRunId);
        Assert.Contains("no longer listed", vm.Notice);
    }

    [Fact]
    public async Task Cleanup_RequiresConfirmation_AndRemovesOnlySelectedRun()
    {
        IReadOnlyList<string> ids = ["run-1", "run-2"];
        var cleanupCalls = new List<string>();
        var vm = new InterruptedRunsViewModel(
            () => ids,
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["client"] = "exited" }),
            (id, _) =>
            {
                cleanupCalls.Add(id);
                ids = ids.Where(item => item != id).ToArray();
                return Task.CompletedTask;
            });

        vm.Refresh();
        await vm.SelectAsync("run-1");
        Assert.Equal("run-1", vm.InspectedRunId);

        vm.RequestCleanup();
        Assert.True(vm.IsConfirmingCleanup);
        Assert.Empty(cleanupCalls);
        vm.CancelCleanupConfirmation();
        Assert.False(vm.IsConfirmingCleanup);
        Assert.Empty(cleanupCalls);

        vm.RequestCleanup();
        await vm.ConfirmCleanupAsync();
        Assert.Equal(["run-1"], cleanupCalls);
        Assert.Equal(["run-2"], vm.RunIds);
        Assert.Null(vm.SelectedRunId);
        Assert.Null(vm.ContainerStates);
        Assert.False(vm.NoticeIsError);
        Assert.Contains("Saved recordings were kept", vm.Notice);
        Assert.Contains("Other runs were not touched", vm.Notice);
    }

    [Fact]
    public async Task CleanupCancellationAndError_KeepRunListed_AndBlockSelectionRace()
    {
        IReadOnlyList<string> ids = ["run-1", "run-2"];
        var cleanupCalls = new List<string>();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failCleanup = false;
        var vm = new InterruptedRunsViewModel(
            () => ids,
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["client"] = "running" }),
            async (id, token) =>
            {
                cleanupCalls.Add(id);
                if (failCleanup)
                {
                    await Task.Yield();
                    throw new InvalidOperationException("Cannot connect to Docker.");
                }

                cleanupStarted.TrySetResult();
                await cleanupGate.Task.WaitAsync(token);
            });

        vm.Refresh();
        await vm.SelectAsync("run-1");
        vm.RequestCleanup();
        var cleaning = vm.ConfirmCleanupAsync();
        await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsCleaning);
        Assert.Equal("run-1", vm.SelectedRunId);

        // Selecting another run or refreshing while cleanup is active must not switch targets.
        await vm.SelectAsync("run-2");
        Assert.Equal("run-1", vm.SelectedRunId);
        vm.Refresh();
        Assert.Equal(["run-1", "run-2"], vm.RunIds);

        vm.CancelOperation();
        await cleaning.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsCleaning);
        Assert.Equal(["run-1"], cleanupCalls);
        Assert.Equal("run-1", vm.SelectedRunId);
        Assert.Equal(["run-1", "run-2"], vm.RunIds);
        Assert.Contains("Cleanup stopped for run-1", vm.Notice);
        Assert.False(vm.NoticeIsError);

        failCleanup = true;
        vm.RequestCleanup();
        await vm.ConfirmCleanupAsync();
        Assert.False(vm.IsCleaning);
        Assert.Equal(["run-1", "run-1"], cleanupCalls);
        Assert.Equal("run-1", vm.SelectedRunId);
        Assert.Equal(["run-1", "run-2"], vm.RunIds);
        Assert.True(vm.NoticeIsError);
        Assert.Contains("Could not clean up run-1", vm.Notice);
        Assert.Contains("Cannot connect to Docker.", vm.Notice);
    }
}
