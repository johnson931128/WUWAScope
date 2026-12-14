using System.Text.Json;

namespace WUWAScope.App.Workspace;

/// <summary>
/// Version 1 of the Task Scheduling simulation preset. The worker count determines the
/// sequential worker instances (worker-1 through worker-N) and their coordinator links.
/// Layout and run history are deliberately not part of a saved design.
/// </summary>
public sealed record TaskSchedulingDesign(int WorkerCount)
{
    /// <summary>Smallest supported number of workers.</summary>
    public const int MinWorkers = 1;

    /// <summary>Largest supported number of workers.</summary>
    public const int MaxWorkers = 6;

    private const int CurrentSchemaVersion = 1;
    private const string TaskSchedulingTemplateId = "task-scheduling";
    private const string SimulationRuntime = "simulation";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    /// <summary>Gets the worker count, which is always inside the supported range.</summary>
    public int WorkerCount { get; } = WorkerCount is >= MinWorkers and <= MaxWorkers
        ? WorkerCount
        : throw new ArgumentOutOfRangeException(
            nameof(WorkerCount),
            WorkerCount,
            $"Worker count must be between {MinWorkers} and {MaxWorkers}.");

    /// <summary>Serializes the design as readable version 1 JSON.</summary>
    public string ToJson() =>
        JsonSerializer.Serialize(
            new DesignDocument(CurrentSchemaVersion, TaskSchedulingTemplateId, SimulationRuntime, WorkerCount),
            JsonOptions);

    /// <summary>
    /// Reads a saved design. Invalid JSON, an unsupported template, schema or runtime,
    /// or a worker count outside the supported range causes a <see cref="FormatException"/>.
    /// </summary>
    public static TaskSchedulingDesign FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new FormatException("The design JSON is empty.");
        }

        DesignDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<DesignDocument>(json, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new FormatException("The design JSON is malformed.", exception);
        }

        if (document is null)
        {
            throw new FormatException("The design JSON must be an object.");
        }

        if (document.SchemaVersion != CurrentSchemaVersion)
        {
            throw new FormatException($"Choose a version {CurrentSchemaVersion} design file.");
        }

        if (document.TemplateId != TaskSchedulingTemplateId || document.Runtime != SimulationRuntime)
        {
            throw new FormatException("Choose a Task Scheduling simulation design.");
        }

        var workerCount = document.WorkerCount;
        if (workerCount is < MinWorkers or > MaxWorkers)
        {
            throw new FormatException(
                $"Worker count must be between {MinWorkers} and {MaxWorkers}.");
        }

        return new TaskSchedulingDesign(workerCount);
    }

    private sealed record DesignDocument(int SchemaVersion, string? TemplateId, string? Runtime, int WorkerCount);
}
