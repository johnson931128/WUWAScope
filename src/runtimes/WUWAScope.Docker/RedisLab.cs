using System.Text.Json;

namespace WUWAScope.Docker;

/// <summary>A disposable three-container Redis primary/replica teaching lab.</summary>
public sealed class RedisLab : IClusterLab
{
    private const string RedisImage = "redis:8.6.10-alpine";
    private const string RunKind = "docker-lab/redis-v1";
    private static readonly string[] ServiceNames = ["redis-primary", "redis-replica-1", "redis-replica-2"];
    private static readonly TimeSpan DeployTimeout = TimeSpan.FromSeconds(45);
    private readonly ComposeRun _run = new(RunKind);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private string? _key;
    private sealed record ReplicationInfo(string? Role, string? Link, string? PrimaryOffset, string? ReplicaOffset);
    private sealed record RedisObservation(LabNode Node, ReplicationInfo? Info);

    public string Id => _run.Id;
    public string Title => "Redis primary and replicas";
    public string Instructions => "Write a value to the primary, read it from any node, then stop or restart a replica to observe its state.";
    public string Image => RedisImage;
    public bool NeedsCleanup => _run.NeedsCleanup;
    public IReadOnlyList<string> Services => ServiceNames;

    public async Task DeployAsync(IProgress<string> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(progress);
        progress.Report("Checking the local Docker engine…");
        var endpoint = await DockerCommand.GetLocalEndpointAsync(token);
        await ComposeRun.PullIfMissingAsync(endpoint, RedisImage, progress, token);
        var services = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [ServiceNames[0]] = new { image = RedisImage },
            [ServiceNames[1]] = new { image = RedisImage, command = new[] { "redis-server", "--replicaof", ServiceNames[0], "6379" } },
            [ServiceNames[2]] = new { image = RedisImage, command = new[] { "redis-server", "--replicaof", ServiceNames[0], "6379" } }
        };
        await _run.PrepareAsync(endpoint, ServiceNames, JsonSerializer.Serialize(new { services }), [], token);
        _key = $"wuwascope:{Id}:value";
        progress.Report("Starting Redis primary and two replicas…");
        await _run.StartProjectAsync(token);
        progress.Report("Waiting for both replicas to connect and catch up…");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(DeployTimeout);
        try
        {
            while (true)
            {
                var observations = await ObserveDetailsAsync(startup.Token);
                if (IsReady(observations))
                {
                    progress.Report("Primary and both connected replicas are ready.");
                    return;
                }
                await Task.Delay(300, startup.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Redis replication was not ready within {DeployTimeout.TotalSeconds:0} seconds: {Describe(await ObserveAsync(token))}");
        }
    }

    public async Task<LabNode[]> ObserveAsync(CancellationToken token)
    {
        return (await ObserveDetailsAsync(token)).Select(observation => observation.Node).ToArray();
    }

    private async Task<RedisObservation[]> ObserveDetailsAsync(CancellationToken token)
    {
        IReadOnlyDictionary<string, string>? states = null;
        string? dockerError = null;
        try { states = await _run.ReadContainerStatesAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { dockerError = Limit(ex.Message); }

        return await Task.WhenAll(ServiceNames.Select(async service =>
        {
            var container = states is not null && states.TryGetValue(service, out var state) ? state : "unknown";
            var errors = new List<string>();
            if (dockerError is not null) errors.Add($"Docker state unavailable: {dockerError}");
            if (states is not null && !IsRunning(container))
                return new RedisObservation(new LabNode(service, container, null, null,
                    Join(errors, $"Container state is {container}; Redis was not queried.")), null);
            if (states is null && _stopped.Contains(service))
                return new RedisObservation(new LabNode(service, "unknown", null, null,
                    Join(errors, "Stopped by this run; Redis was not queried.")), null);
            try
            {
                var info = await _run.ExecAsync(service, token, "redis-cli", "-e", "INFO", "replication");
                var fields = ParseInfo(info);
                var role = fields.GetValueOrDefault("role");
                var replication = new ReplicationInfo(role, fields.GetValueOrDefault("master_link_status"),
                    fields.GetValueOrDefault("master_repl_offset"), fields.GetValueOrDefault("slave_repl_offset"));
                var detail = service == ServiceNames[0]
                    ? $"connected replicas: {fields.GetValueOrDefault("connected_slaves") ?? "unknown"}; offset: {replication.PrimaryOffset ?? "unknown"}"
                    : $"link: {replication.Link ?? "unknown"}; offset: {replication.ReplicaOffset ?? "unknown"}";
                if (role is null) errors.Add("Redis INFO did not report a role.");
                if (service != ServiceNames[0] && replication.Link is not ("up" or "down"))
                    errors.Add("Redis INFO did not report the replica link state.");
                return new RedisObservation(new LabNode(service, container, role, detail,
                    errors.Count == 0 ? null : Join(errors)), replication);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return new RedisObservation(new LabNode(service, container, null, null,
                    Join(errors, $"Redis observation failed: {Limit(ex.Message)}")), null);
            }
        }));
    }

    public bool CanStop(string service) =>
        ServiceNames.Contains(service, StringComparer.Ordinal) && service != ServiceNames[0];

    public async Task StopAsync(string service, CancellationToken token)
    {
        RequireReplica(service);
        var state = await _run.ReadContainerStatesAsync(token);
        if (!state.TryGetValue(service, out var container) || !IsRunning(container))
            throw new InvalidOperationException($"Refusing to stop {service}: its current Docker state is not running.");
        var observed = (await ObserveDetailsAsync(token)).Single(n => n.Node.Service == service);
        if (!IsRunning(observed.Node.Container) || observed.Info?.Role != "slave" || observed.Info.Link != "up")
            throw new InvalidOperationException($"Refusing to stop {service}: a fresh running replica with an active primary link was not confirmed. {observed.Node.Error ?? observed.Node.Detail ?? "No Redis report."}");
        await _run.SetServiceRunningAsync(service, false, token);
        _stopped.Add(service);
    }

    public async Task RestartAsync(string service, CancellationToken token)
    {
        RequireReplica(service);
        await _run.SetServiceRunningAsync(service, true, token);
        _stopped.Remove(service);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(DeployTimeout);
        while (true)
        {
            var observation = (await ObserveDetailsAsync(wait.Token)).Single(n => n.Node.Service == service);
            if (observation.Node.Error is null && observation.Info?.Role == "slave" && observation.Info.Link == "up")
                return;
            await Task.Delay(300, wait.Token);
        }
    }

    public async Task<string> WriteAsync(string value, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Enter a non-empty value.", nameof(value));
        var key = _key ?? throw new InvalidOperationException("Deploy the Redis lab before writing.");
        var response = StripReplyTerminator(await _run.ExecAsync(ServiceNames[0], token, "redis-cli", "-e", "--raw", "SET", key, value));
        if (!string.Equals(response, "OK", StringComparison.Ordinal))
            throw new InvalidDataException($"Redis SET returned an unexpected response: {Limit(response)}");
        return $"Wrote the value to Redis primary ({ServiceNames[0]}) under this run's key.";
    }

    public async Task<string> ReadAsync(string service, CancellationToken token)
    {
        RequireService(service);
        var key = _key ?? throw new InvalidOperationException("Deploy the Redis lab before reading.");
        var result = await _run.ExecAsync(service, token, "redis-cli", "-e", "--raw", "GET", key);
        var value = StripReplyTerminator(result);
        if (value.Length == 0) throw new InvalidOperationException($"The run-specific Redis key was not found on {service}.");
        return value;
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        await _run.CleanupAsync(token);
        _key = null;
        _stopped.Clear();
    }

    public void Dispose() => _run.Dispose();

    private static bool IsReady(IReadOnlyList<RedisObservation> nodes) =>
        nodes.Count == ServiceNames.Length &&
        nodes.Single(n => n.Node.Service == ServiceNames[0]) is { Node.Error: null, Info.Role: "master" } &&
        nodes.Where(n => n.Node.Service != ServiceNames[0]).All(n =>
            n.Node.Error is null && n.Info is { Role: "slave", Link: "up" });

    private static Dictionary<string, string> ParseInfo(string info)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in info.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#') || !line.Contains(':')) continue;
            var separator = line.IndexOf(':');
            result[line[..separator]] = line[(separator + 1)..].TrimEnd('\r');
        }
        return result;
    }

    private void RequireService(string service)
    {
        if (!ServiceNames.Contains(service, StringComparer.Ordinal))
            throw new ArgumentException("Unknown Redis service.", nameof(service));
    }

    private void RequireReplica(string service)
    {
        RequireService(service);
        if (!CanStop(service)) throw new InvalidOperationException("The primary cannot be stopped in this lab.");
    }

    private static bool IsRunning(string state) => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
    private static string StripReplyTerminator(string value) => value.EndsWith("\r\n", StringComparison.Ordinal)
        ? value[..^2] : value.EndsWith('\n') ? value[..^1] : value;
    private static string Join(IEnumerable<string> errors, string? extra = null) =>
        string.Join(" ", errors.Concat(extra is null ? [] : [extra]));
    private static string Limit(string value) => value.Length > 300 ? value[..300] : value;
    private static string Describe(IEnumerable<LabNode> nodes) => string.Join(" ", nodes.Select(n =>
        $"{n.Service}: container {n.Container}, role {n.Role ?? "unknown"}, {n.Detail ?? n.Error ?? "no report"}."));
}
