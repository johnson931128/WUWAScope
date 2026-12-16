namespace WUWAScope.App;

public enum LabStart
{
    Chooser,
    Algorithm,
    Docker
}

/// <summary>
/// Decides which top-level window to open. The chooser is the default; the older
/// simulation flags still select Algorithm Lab and <c>--lab docker</c> never builds a simulation.
/// </summary>
public sealed record LabLaunchPlan(LabStart Start, IReadOnlyList<string> Arguments)
{
    private static readonly string[] SimulationFlags = ["--scenario", "--open-node", "--autoplay", "--tab"];

    public static LabLaunchPlan Parse(IReadOnlyList<string>? args)
    {
        args ??= [];
        var arguments = new List<string>();
        LabStart? requested = null;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--lab=", StringComparison.OrdinalIgnoreCase))
            {
                requested = ParseLab(arg["--lab=".Length..]);
            }
            else if (string.Equals(arg, "--lab", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                requested = ParseLab(args[++i]);
            }
            else
            {
                arguments.Add(arg);
            }
        }

        var start = requested
            ?? (arguments.Any(a => SimulationFlags.Contains(a, StringComparer.OrdinalIgnoreCase))
                ? LabStart.Algorithm
                : LabStart.Chooser);
        return new(start, arguments);
    }

    private static LabStart? ParseLab(string value) => value.ToLowerInvariant() switch
    {
        "algorithm" => LabStart.Algorithm,
        "docker" => LabStart.Docker,
        _ => null
    };
}
