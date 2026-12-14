using WUWAScope.App.ViewModels;
using WUWAScope.Simulation.Engine;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.Tests;

public sealed class WorkspaceFlowTests
{
    [Fact]
    public void SavedDraft_OpensWithoutDisturbingPlayback_AndAppliesAsFreshRun()
    {
        var editor = new MainWindowViewModel(new DiscreteEventSimulationEngine());
        editor.AddWorkerAt(380, 124);
        editor.SetWorkerLink(4, false);
        editor.DraftDurationMs = 1100;
        var json = editor.ExportDesign();
        editor.DiscardDesign();
        Assert.Equal(3, editor.DraftWorkerCount);

        var vm = new MainWindowViewModel(new DiscreteEventSimulationEngine());
        vm.StepSimulation();
        vm.PlaySimulation();
        var original = vm.CurrentState;
        vm.ImportDesign(json);
        Assert.Equal(4, vm.DraftWorkerCount);
        Assert.Equal(380, vm.WorkerPositions[4].X);
        Assert.False(vm.CanApplyDesign);
        vm.ApplyDesign();
        Assert.Same(original, vm.CurrentState);
        vm.SetWorkerLink(4, true);
        const string invalid = """{"schemaVersion":1,"templateId":"task-scheduling","runtime":"simulation","workerCount":0}""";
        Assert.Throws<FormatException>(() => vm.ImportDesign(invalid));
        Assert.Equal(4, vm.DraftWorkerCount);
        Assert.Same(original, vm.CurrentState);
        Assert.True(vm.IsPlaying);

        vm.ApplyDesign();
        Assert.False(vm.IsPlaying);
        Assert.Empty(vm.CurrentState.EventLog);
        Assert.Equal(0, vm.VisualTimeMs);
        Assert.Contains(vm.ClusterNodes, n => n.Id == "worker-4");
        Assert.Contains(vm.CurrentState.Links, l => l.TargetNodeId == "worker-4");
        for (var i = 0; i < 30 && !vm.CurrentState.EventLog.Any(e => e.Type == SimulationEventType.TaskStarted); i++)
            vm.StepSimulation();
        var started = Assert.Single(vm.CurrentState.EventLog, e => e.Type == SimulationEventType.TaskStarted);
        Assert.InRange(int.Parse(started.Payload["SimulatedDurationMs"]), 1040, 1180);
        vm.ResetSimulation();
        Assert.Equal(6, vm.CurrentState.Nodes.Count);
        vm.RemoveWorker();
        vm.SelectScenario("logical-clocks");
        Assert.False(vm.CanEditDesign);
        vm.SelectScenario("task-scheduling");
        Assert.Equal(4, vm.DraftWorkerCount);
        Assert.Equal(6, vm.CurrentState.Nodes.Count);
    }

    [Fact]
    public void TwoWorkerDesign_RecoversFromCrashWithoutSchedulingRemovedWorker()
    {
        var vm = new MainWindowViewModel(new DiscreteEventSimulationEngine());
        vm.SelectNode("worker-2");
        vm.MoveWorker(3, 135, 220);
        vm.RemoveWorkerByNumber(2);
        vm.ApplyDesign();
        Assert.DoesNotContain(vm.CurrentState.Nodes, n => n.Id == "worker-2");
        Assert.Equal(135, vm.WorkerPositions[3].X);
        Assert.DoesNotContain(vm.CurrentState.Links, l =>
            l.TargetNodeId == "worker-2" || l.SourceNodeId == "worker-2");
        Assert.NotEqual("worker-2", vm.SelectedNodeId);

        AdvanceTo(SimulationEventType.TaskStarted);
        vm.SelectNode("worker-1");
        vm.ToggleCrashTargetWorker();
        AdvanceTo(SimulationEventType.ClientResponded);
        var task = Assert.Single(vm.CurrentState.Tasks);
        Assert.Equal("A2", task.AcceptedAttemptId);
        Assert.Contains(vm.CurrentState.EventLog, e => e.Type == SimulationEventType.TaskRequeued);
        Assert.Contains(vm.CurrentState.EventLog, e =>
            e.Type == SimulationEventType.TaskDispatched && e.TargetNodeId == "worker-3");

        void AdvanceTo(SimulationEventType type)
        {
            for (var i = 0; i < 120; i++)
            {
                vm.StepSimulation();
                if (vm.CurrentState.EventLog.Last().Type == type) return;
            }
            Assert.Fail($"Did not reach {type}.");
        }
    }
}
