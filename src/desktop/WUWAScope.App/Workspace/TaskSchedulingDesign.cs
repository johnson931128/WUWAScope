using System.Text.Json;
using System.Text.Json.Serialization;
using WUWAScope.Simulation.Contracts;

namespace WUWAScope.App.Workspace;

public sealed record Placement(double X, double Y);
public sealed record WorkerDesign(int Number, bool? Connected);

public sealed record TaskSchedulingDesign(
    IReadOnlyList<WorkerDesign> Workers,
    IReadOnlyDictionary<string, Placement> Positions,
    int WorkDurationMs)
{
    public const int MinWorkers = 1;
    public const int MaxWorkers = 6;
    public const int MinDurationMs = 200;
    public const int MaxDurationMs = 1500;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private sealed record Document(int SchemaVersion, string TemplateId, string Runtime,
        int? WorkerCount, WorkerDesign[]? Workers, Dictionary<string, Placement>? Positions, int? WorkDurationMs);

    public string ToJson() => JsonSerializer.Serialize(new Document(
        2, "task-scheduling", "simulation", null, Workers.ToArray(), Positions.ToDictionary(), WorkDurationMs), Options);

    public static TaskSchedulingDesign FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new FormatException("The design file is empty.");
        Document? file;
        try
        {
            file = JsonSerializer.Deserialize<Document>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new FormatException("Check the file's JSON format.", ex);
        }
        if (file is not { TemplateId: "task-scheduling", Runtime: "simulation" })
            throw new FormatException("Choose a Task Scheduling simulation design.");

        if (file.SchemaVersion == 1 && file.WorkerCount is >= MinWorkers and <= MaxWorkers)
        {
            var workers = Enumerable.Range(1, file.WorkerCount.Value).Select(n => new WorkerDesign(n, true));
            return new(workers.ToArray(), new Dictionary<string, Placement>(), new ScenarioConfig().TaskExecutionDurationMs);
        }
        if (file.SchemaVersion != 2 || file.Workers is not { Length: >= MinWorkers and <= MaxWorkers } entries ||
            file.Positions is null || file.WorkDurationMs is not (>= MinDurationMs and <= MaxDurationMs))
            throw new FormatException("Check the design version, worker count and task duration.");

        var ids = new HashSet<string> { "client", "coordinator" };
        foreach (var worker in entries)
        {
            if (worker is not { Number: > 0 and < int.MaxValue, Connected: not null } || !ids.Add($"worker-{worker.Number}"))
                throw new FormatException("Every worker needs a unique positive number and a connection setting.");
        }
        foreach (var (id, point) in file.Positions)
        {
            if (!ids.Contains(id) || point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)
                || Math.Abs(point.X) > 1_000_000 || Math.Abs(point.Y) > 1_000_000)
                throw new FormatException("Check the node names and positions.");
        }
        return new(entries, file.Positions, file.WorkDurationMs.Value);
    }
}
