using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace WUWAScope.Docker;

public sealed record Observation(int Sequence, DateTimeOffset At, string Message, int Job, int Attempt, string Kind, string? Worker);
public sealed record LiveSnapshot(int Job, int Attempt, string Status, string? Owner, string[] Online, Observation[] Events);

/// <summary>Owns one local Compose project. No shell interpolation or global Docker cleanup.</summary>
public sealed class TeachingRun : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly string _directory;
    private readonly string _file;
    private readonly int _duration;
    private string? _endpoint;
    public string Id { get; } = $"wuwa-{Guid.NewGuid():N}";
    public IReadOnlyList<string> Workers { get; }
    public bool NeedsCleanup { get; private set; }

    public TeachingRun(IReadOnlyList<int> numbers, int duration)
    {
        if (numbers.Count is < 1 or > 6 || numbers.Any(n => n < 1) || numbers.Distinct().Count() != numbers.Count)
            throw new ArgumentException("Choose one to six distinct workers.");
        Workers = numbers.Select(n => $"worker-{n}").ToArray();
        _duration = duration is >= 200 and <= 1500 ? duration : throw new ArgumentOutOfRangeException(nameof(duration));
        _directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WUWAScope", "runs", Id);
        _file = Path.Combine(_directory, "compose.json");
    }

    public async Task DeployAsync(IProgress<string> progress, CancellationToken token)
    {
        progress.Report("Checking the local Docker engine…");
        var endpoint = await DockerAsync(token, "context", "inspect", "--format", "{{.Endpoints.docker.Host}}");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCKER_HOST")) ||
            !(endpoint.StartsWith("npipe://", StringComparison.Ordinal) || endpoint.StartsWith("unix://", StringComparison.Ordinal)))
            throw new InvalidOperationException("Choose a local Docker context and unset DOCKER_HOST.");
        _endpoint = endpoint;
        if (await DockerAsync(token, "--host", endpoint, "info", "--format", "{{.OSType}}") != "linux")
            throw new InvalidOperationException("Switch Docker Desktop to Linux containers.");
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
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(_file, JsonSerializer.Serialize(new { services }), token);
        NeedsCleanup = true;
        progress.Report("Building the teaching image. The first build downloads .NET…");
        await ComposeAsync(token, "build", "coordinator");
        progress.Report("Starting the client, coordinator and workers…");
        await ComposeAsync(token, "up", "-d", "--no-build", "--pull", "never");
        var binding = await ComposeAsync(token, "port", "client", "8080");
        if (!binding.StartsWith("127.0.0.1:", StringComparison.Ordinal) || !int.TryParse(binding.Split(':')[^1], out var port))
            throw new InvalidOperationException("No local client port was published.");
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

    public async Task<IReadOnlyDictionary<string, string>> ReadContainerStatesAsync(CancellationToken token)
    {
        if (_endpoint is null) throw new InvalidOperationException("Deploy the run before reading container states.");
        var expected = new HashSet<string>(Workers.Append("coordinator").Append("client"), StringComparer.Ordinal);
        var states = expected.ToDictionary(service => service, _ => "unknown", StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var filter = $"label=com.docker.compose.project={Id}";
        var output = await DockerAsync(token, "--host", _endpoint, "ps", "-a", "--filter", filter,
            "--format", "{{.Label \"com.docker.compose.service\"}}\t{{.State}}");
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            var fields = line.Split('\t');
            if (fields.Length != 2 || fields[0].Trim().Length == 0 || fields[1].Trim().Length == 0)
                throw new InvalidDataException($"Incomplete container state for run {Id}.");
            var service = fields[0].Trim();
            var state = fields[1].Trim();
            if (!expected.Contains(service))
                throw new InvalidDataException($"Unexpected service '{service}' in run {Id}.");
            if (!seen.Add(service))
                throw new InvalidDataException($"Ambiguous container state for service '{service}' in run {Id}.");
            states[service] = state;
        }
        return states;
    }

    public async Task SubmitAsync(CancellationToken token, bool delay = false)
    {
        using var response = await _http.PostAsync(delay ? "submit?delay=true" : "submit", null, token);
        response.EnsureSuccessStatusCode();
    }

    public Task ChangeWorkerAsync(string id, bool crash, CancellationToken token)
    {
        if (!Workers.Contains(id)) throw new ArgumentException("Unknown worker.");
        return ComposeAsync(token, crash ? "kill" : "start", id);
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        if (!NeedsCleanup) return;
        await ComposeAsync(token, "down", "--timeout", "3", "--rmi", "all");
        var filter = $"label=com.docker.compose.project={Id}";
        var remaining = await DockerAsync(token, "--host", _endpoint!, "ps", "-aq", "--filter", filter);
        var networks = await DockerAsync(token, "--host", _endpoint!, "network", "ls", "-q", "--filter", filter);
        if (remaining.Length + networks.Length > 0)
            throw new InvalidOperationException($"Leftover containers: {remaining}. Networks: {networks}.");
        NeedsCleanup = false;
        File.Delete(_file);
        Directory.Delete(_directory);
    }

    private Task<string> ComposeAsync(CancellationToken token, params string[] args) =>
        DockerAsync(token, ["--host", _endpoint!, "compose", "-p", Id, "-f", _file, .. args]);

    private static async Task<string> DockerAsync(CancellationToken token, params string[] args)
    {
        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Docker", "Docker", "resources", "bin", "docker.exe");
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() && File.Exists(desktop) ? desktop : "docker")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Start Docker Desktop first.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var error = (await stderr).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(error.Length > 450 ? error[^450..] : error);
        return (await stdout).Trim();
    }

    public void Dispose() => _http.Dispose();
}
