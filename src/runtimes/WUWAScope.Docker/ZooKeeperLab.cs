using System.Text;
using System.Text.Json;

namespace WUWAScope.Docker;

/// <summary>A disposable three-member ZooKeeper quorum lab.</summary>
public sealed class ZooKeeperLab : IClusterLab
{
    private const string ZooKeeperImage = "zookeeper:3.9.7";
    private const string RunKind = "docker-lab/zookeeper-v1";
    private static readonly string[] ServiceNames = ["zk-1", "zk-2", "zk-3"];
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);
    private readonly ComposeRun _run = new(RunKind);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private string? _key;
    private bool _keyCreated;
    private bool _valueCreated;

    public ZooKeeperLab() { }

    public string Id => _run.Id;
    public string Title => "ZooKeeper quorum";
    public string Instructions => "Write a value to the quorum, read it from a selected member, then stop or restart a member.";
    public string Image => ZooKeeperImage;
    public bool NeedsCleanup => _run.NeedsCleanup;
    public IReadOnlyList<string> Services => ServiceNames;

    public async Task DeployAsync(IProgress<string> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(progress);
        progress.Report("Checking the local Docker engine…");
        var endpoint = await DockerCommand.GetLocalEndpointAsync(token);
        await ComposeRun.PullIfMissingAsync(endpoint, ZooKeeperImage, progress, token);
        var servers = string.Join(' ', ServiceNames.Select((name, index) =>
            $"server.{index + 1}={name}:2888:3888;2181"));
        var composeServices = ServiceNames.Select((name, index) => new
        {
            name,
            configuration = (object)new
            {
                image = ZooKeeperImage,
                environment = new Dictionary<string, string>
                {
                    ["ZOO_MY_ID"] = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["ZOO_SERVERS"] = servers
                },
                volumes = new[] { $"{name}-data:/data" }
            }
        }).ToDictionary(service => service.name, service => service.configuration, StringComparer.Ordinal);
        var volumes = ServiceNames.ToDictionary(name => $"{name}-data", _ => new { }, StringComparer.Ordinal);
        await _run.PrepareAsync(endpoint, ServiceNames,
            JsonSerializer.Serialize(new { services = composeServices, volumes }), [], token);
        _key = $"/wuwascope/{Id}/value";
        progress.Report("Starting three ZooKeeper servers…");
        await _run.StartProjectAsync(token);
        progress.Report("Waiting for one leader and two followers…");
        await WaitForQuorumAsync(3, token);
        progress.Report("ZooKeeper leader and both followers are ready.");
    }

    public async Task<LabNode[]> ObserveAsync(CancellationToken token)
    {
        IReadOnlyDictionary<string, string>? states = null;
        string? stateError = null;
        try { states = await _run.ReadContainerStatesAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { stateError = Limit(ex.Message); }

        return await Task.WhenAll(ServiceNames.Select(async service =>
        {
            var container = states is not null && states.TryGetValue(service, out var state) ? state : "unknown";
            if (states is not null && !IsRunning(container))
                return new LabNode(service, container, null, null, $"Container state is {container}; ZooKeeper was not queried.");
            if (states is null && _stopped.Contains(service))
                return new LabNode(service, "unknown", null, null, "Stopped by this run; ZooKeeper was not queried.");
            try
            {
                var status = await _run.ExecAsync(service, token, "zkServer.sh", "status");
                var role = ParseRole(status);
                return new LabNode(service, container, role, role is null ? null : "zkServer.sh status",
                    role is null ? "ZooKeeper status did not report a leader or follower." :
                    stateError is null ? null : $"Docker state unavailable: {stateError}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return new LabNode(service, container, null, null,
                    $"ZooKeeper status failed: {Limit(ex.Message)}");
            }
        }));
    }

    public bool CanStop(string service) => ServiceNames.Contains(service, StringComparer.Ordinal);

    public async Task StopAsync(string service, CancellationToken token)
    {
        RequireService(service);
        if (_stopped.Count >= 1)
            throw new InvalidOperationException("Only one ZooKeeper member may be stopped at a time.");
        var current = await ObserveAsync(token);
        var ready = current.Where(node => IsRunning(node.Container) && node.Error is null &&
            node.Role is "leader" or "follower").ToArray();
        if (ready.Length != ServiceNames.Length ||
            ready.Count(node => node.Role == "leader") != 1 ||
            ready.Count(node => node.Role == "follower") != 2 ||
            !ready.Any(node => node.Service == service))
            throw new InvalidOperationException(
                $"Refusing to stop {service}: fresh Docker and ZooKeeper reports for one leader and two followers were not confirmed.");
        await _run.SetServiceRunningAsync(service, false, token);
        _stopped.Add(service);
        await WaitForQuorumAsync(2, token);
    }

    public async Task RestartAsync(string service, CancellationToken token)
    {
        RequireService(service);
        await _run.SetServiceRunningAsync(service, true, token);
        _stopped.Remove(service);
        await WaitForQuorumAsync(3, token);
    }

    public async Task<string> WriteAsync(string value, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        var key = _key ?? throw new InvalidOperationException("Deploy the ZooKeeper lab before writing.");
        await WaitForQuorumAsync(ServiceNames.Length - _stopped.Count, token);
        var service = await SelectRunningServiceAsync(token);
        var parent = $"/wuwascope/{Id}";
        if (!_keyCreated)
        {
            await CreatePathIfMissingAsync(service, "/wuwascope", token);
            await CreatePathIfMissingAsync(service, parent, token);
            _keyCreated = true;
        }
        var encoded = "WUWASCOPE_VALUE_BASE64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        if (_valueCreated)
            await _run.ExecAsync(service, token, "zkCli.sh", "-server", $"{service}:2181", "set", key, encoded);
        else
        {
            try
            {
                var output = await _run.ExecAsync(service, token, "zkCli.sh", "-server", $"{service}:2181", "create", key, encoded);
                if (HasNodeExists(output, key))
                    await _run.ExecAsync(service, token, "zkCli.sh", "-server", $"{service}:2181", "set", key, encoded);
            }
            catch (InvalidOperationException ex) when (HasNodeExists(ex.Message, key))
            {
                await _run.ExecAsync(service, token, "zkCli.sh", "-server", $"{service}:2181", "set", key, encoded);
            }
        }
        var readback = await ReadAsync(service, token);
        if (!string.Equals(readback, value, StringComparison.Ordinal))
            throw new InvalidOperationException($"ZooKeeper readback from {service} did not match the value written.");
        _valueCreated = true;
        return $"Wrote and confirmed the value in ZooKeeper via {service}.";
    }

    public async Task<string> ReadAsync(string service, CancellationToken token)
    {
        RequireService(service);
        var key = _key ?? throw new InvalidOperationException("Deploy the ZooKeeper lab before reading.");
        var output = await _run.ExecAsync(service, token, "zkCli.sh", "-server", $"{service}:2181", "get", key);
        const string prefix = "WUWASCOPE_VALUE_BASE64:";
        var matches = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException($"The run-specific ZooKeeper value was not found on {service}.");
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(matches[0][prefix.Length..])); }
        catch (FormatException ex) { throw new InvalidDataException($"ZooKeeper returned an invalid value from {service}.", ex); }
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        await _run.CleanupAsync(token);
        _key = null;
        _keyCreated = false;
        _valueCreated = false;
        _stopped.Clear();
    }

    public void Dispose() => _run.Dispose();

    private async Task WaitForQuorumAsync(int expectedCount, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(WaitTimeout);
        LabNode[] last = [];
        try
        {
            while (true)
            {
                last = await ObserveAsync(wait.Token);
                var running = last.Where(node => IsRunning(node.Container) && node.Error is null &&
                    node.Role is "leader" or "follower").ToArray();
                var leaders = running.Count(node => node.Role == "leader");
                if (running.Length == expectedCount && leaders == 1 &&
                    running.Count(node => node.Role == "follower") == expectedCount - 1)
                    return;
                await Task.Delay(300, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"ZooKeeper did not reach {expectedCount} ready members within {WaitTimeout.TotalSeconds:0} seconds: " +
                string.Join(" ", last.Select(node => $"{node.Service}: {node.Container}, {node.Role ?? "unknown"} ({node.Error ?? node.Detail ?? "no report"}).")));
        }
    }

    private async Task<string> SelectRunningServiceAsync(CancellationToken token)
    {
        var states = await _run.ReadContainerStatesAsync(token);
        foreach (var service in ServiceNames)
            if (!_stopped.Contains(service) && states.TryGetValue(service, out var state) && IsRunning(state))
                return service;
        throw new InvalidOperationException("No running ZooKeeper member is available for a write.");
    }

    private async Task CreatePathIfMissingAsync(string service, string path, CancellationToken token)
    {
        try
        {
            var output = await _run.ExecAsync(service, token, "zkCli.sh", "-server", $"{service}:2181", "create", path, ".");
            if (!HasNodeExists(output, path)) return;
        }
        catch (InvalidOperationException ex) when (HasNodeExists(ex.Message, path)) { }
    }

    private static bool HasNodeExists(string output, string path) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(line => line == $"Node already exists: {path}");

    private static string? ParseRole(string status)
    {
        foreach (var line in status.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.StartsWith("Mode:", StringComparison.Ordinal))
                return line["Mode:".Length..].Trim() switch
                {
                    "leader" => "leader",
                    "follower" => "follower",
                    "standalone" => "standalone",
                    _ => null
                };
        return null;
    }

    private void RequireService(string service)
    {
        if (!ServiceNames.Contains(service, StringComparer.Ordinal))
            throw new ArgumentException("Unknown ZooKeeper service.", nameof(service));
    }

    private static bool IsRunning(string state) => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
    private static string Limit(string value) => value.Length > 300 ? value[..300] : value;
}
