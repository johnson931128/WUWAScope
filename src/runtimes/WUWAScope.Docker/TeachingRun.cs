using System.Net.Http.Json;
using System.Text.Json;

namespace WUWAScope.Docker;

public sealed record Observation(int Sequence, DateTimeOffset At, string Message, int Job, int Attempt, string Kind, string? Worker);
public sealed record LiveSnapshot(int Job, int Attempt, string Status, string? Owner, string[] Online, Observation[] Events);

/// <summary>Teaching Task Scheduling adapter over one local, run-scoped Compose project.</summary>
public sealed class TeachingRun : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly ComposeRun _run;
    private readonly int _duration;
    public string Id => _run.Id;
    public IReadOnlyList<string> Workers { get; }
    public bool NeedsCleanup => _run.NeedsCleanup;

    public TeachingRun(IReadOnlyList<int> numbers, int duration)
    {
        if (numbers.Count is < 1 or > 6 || numbers.Any(n => n < 1) || numbers.Distinct().Count() != numbers.Count)
            throw new ArgumentException("Choose one to six distinct workers.");
        Workers = numbers.Select(n => $"worker-{n}").ToArray();
        _duration = duration is >= 200 and <= 1500 ? duration : throw new ArgumentOutOfRangeException(nameof(duration));
        _run = new ComposeRun(RunMetadata.TeachingKind);
    }

    public async Task DeployAsync(IProgress<string> progress, CancellationToken token)
    {
        progress.Report("Checking the local Docker engine…");
        var endpoint = await DockerCommand.GetLocalEndpointAsync(token);
        var image = $"wuwascope-teaching:{Id}";
        var services = new Dictionary<string, object>
        {
            ["coordinator"] = new
            {
                image, build = new { context = Path.Combine(AppContext.BaseDirectory, "teaching") },
                environment = new { ROLE = "coordinator", WORKERS = string.Join(',', Workers) }
            },
            ["client"] = new
            {
                image, environment = new { ROLE = "client" }, ports = new[] { "127.0.0.1::8080" }
            }
        };
        foreach (var id in Workers)
            services[id] = new { image, environment = new { ROLE = "worker", WORKER_ID = id, WORK_MS = _duration.ToString() } };
        await _run.PrepareAsync(endpoint, services.Keys.ToArray(), JsonSerializer.Serialize(new { services }), [image], token);
        progress.Report("Building the teaching image. The first build downloads .NET…");
        await _run.BuildServiceAsync("coordinator", token);
        progress.Report("Starting the client, coordinator and workers…");
        await _run.StartProjectAsync(token);
        var port = await _run.GetPublishedPortAsync("client", 8080, token);
        _http.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        progress.Report("Waiting for worker registration…");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(35));
        while (true)
        {
            try
            {
                var state = await ReadAsync(startup.Token);
                if (Workers.All(state.Online.Contains)) return;
            }
            catch (HttpRequestException) { /* The client may still be starting. */ }
            await Task.Delay(400, startup.Token);
        }
    }

    public async Task<LiveSnapshot> ReadAsync(CancellationToken token) =>
        await _http.GetFromJsonAsync<LiveSnapshot>("state", token) ?? throw new InvalidDataException("Empty coordinator response.");

    public Task<IReadOnlyDictionary<string, string>> ReadContainerStatesAsync(CancellationToken token) =>
        _run.ReadContainerStatesAsync(token);

    public async Task SubmitAsync(CancellationToken token, bool delay = false)
    {
        using var response = await _http.PostAsync(delay ? "submit?delay=true" : "submit", null, token);
        response.EnsureSuccessStatusCode();
    }

    public Task ChangeWorkerAsync(string id, bool crash, CancellationToken token)
    {
        if (!Workers.Contains(id)) throw new ArgumentException("Unknown worker.");
        return _run.SetServiceRunningAsync(id, !crash, token);
    }

    public Task CleanupAsync(CancellationToken token) => _run.CleanupAsync(token);

    public void Dispose()
    {
        _http.Dispose();
        _run.Dispose();
    }
}
