using WUWAScope.App;

namespace WUWAScope.App.Tests;

public sealed class LabLaunchPlanTests
{
    [Fact]
    public void NoArgsOpensChooser()
    {
        var plan = LabLaunchPlan.Parse(null);

        Assert.Equal(LabStart.Chooser, plan.Start);
        Assert.Empty(plan.Arguments);
    }

    [Theory]
    [InlineData("--lab", "docker")]
    [InlineData("--lab=Docker", null)]
    public void DirectDockerLabDoesNotRouteToSimulation(string first, string? second)
    {
        var args = second is null ? new[] { first } : new[] { first, second };
        var plan = LabLaunchPlan.Parse(args);

        Assert.Equal(LabStart.Docker, plan.Start);
        Assert.Empty(plan.Arguments);
    }

    [Fact]
    public void ExistingSimulationFlagsOpenAlgorithmLabWithArgumentsPreserved()
    {
        var args = new[] { "--scenario", "raft-leader-election", "--autoplay", "--tab", "info" };
        var plan = LabLaunchPlan.Parse(args);

        Assert.Equal(LabStart.Algorithm, plan.Start);
        Assert.Equal(args, plan.Arguments);
    }

    [Fact]
    public void ExplicitAlgorithmLabOpensWithoutPassingLabFlag()
    {
        var plan = LabLaunchPlan.Parse(["--lab", "algorithm"]);

        Assert.Equal(LabStart.Algorithm, plan.Start);
        Assert.Empty(plan.Arguments);
    }
}
