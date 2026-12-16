using System.Text;
using System.Text.Json;

namespace WUWAScope.Docker;

public sealed record EtcdNode(
    string Service,
    string Container,
    string? ClusterId,
    string? MemberId,
    string? LeaderId,
    long? Revision,
    bool? Voting,
    string? Error);

public sealed record EtcdValue(string Value, long Revision);

/// <summary>Three-member etcd adapter over one local, run-scoped Compose project.</summary>
public sealed class EtcdRun : IDisposable
{
    private const string Image = "quay.io/coreos/etcd:v3.6.18";
    private const string EtcdKind = "docker-lab/etcd-v1";
    private static readonly string[] ServiceNames = ["etcd-1", "etcd-2", "etcd-3"];
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DeployTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ComposeRun _run;
    private readonly Dictionary<string, int> _ports = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _deployedMembers = new(StringComparer.Ordinal);
    private string? _deployedClusterId;

    public string Id => _run.Id;
    public string Key { get; }
    public bool NeedsCleanup => _run.NeedsCleanup;

    public EtcdRun()
    {
        _run = new ComposeRun(EtcdKind);
        Key = $"/wuwascope/{Id}/baseline";
    }

    public async Task DeployAsync(IProgress<string> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(progress);
        progress.Report("Checking the local Docker engine…");
        var endpoint = await DockerCommand.GetLocalEndpointAsync(token);
        await EnsureImageAsync(endpoint, progress, token);

        var initialCluster = string.Join(',',
            ServiceNames.Select(service => $"{service}=http://{service}:2380"));
        var services = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var service in ServiceNames)
        {
            services[service] = new
            {
                image = Image,
                // Keep data in the writable container layer: kill and start preserve it, and cleanup removes it.
                command = new[]
                {
                    "/usr/local/bin/etcd",
                    $"--name={service}",
                    "--data-dir=/etcd-data",
                    "--listen-client-urls=http://0.0.0.0:2379",
                    $"--advertise-client-urls=http://{service}:2379",
                    "--listen-peer-urls=http://0.0.0.0:2380",
                    $"--initial-advertise-peer-urls=http://{service}:2380",
                    $"--initial-cluster={initialCluster}",
                    "--initial-cluster-state=new",
                    $"--initial-cluster-token=wuwa-{Id}",
                    "--log-level=warn"
                },
                ports = new[] { "127.0.0.1::2379" }
            };
        }

        await _run.PrepareAsync(endpoint, ServiceNames, JsonSerializer.Serialize(new { services }), [], token);
        progress.Report("Starting three etcd members…");
        await _run.StartProjectAsync(token);
        foreach (var service in ServiceNames)
            _ports[service] = await ReadPortAsync(service, token);
        progress.Report("Waiting for one cluster, three voting members and a leader…");
        var ready = await WaitUntilReadyAsync(progress, token);
        _deployedClusterId = ready[0].ClusterId;
        foreach (var node in ready)
            _deployedMembers[node.Service] = node.MemberId!;
    }

    public async Task<EtcdNode[]> ObserveAsync(CancellationToken token)
    {
        IReadOnlyDictionary<string, string>? states = null;
        try
        {
            states = await _run.ReadContainerStatesAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsDockerObservationFailure(ex))
        {
            // Docker state is unavailable; keep the service measurements below independent.
        }

        return await Task.WhenAll(ServiceNames.Select(service => ObserveNodeAsync(service, states, token)));
    }

    public async Task<EtcdValue> PutAsync(string value, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 4096) throw new ArgumentException("The value must be at most 4096 characters.", nameof(value));
        var service = await SelectSurvivingServiceAsync(token);
        var written = await PutRawAsync(service, value, token);
        var readback = await ReadFromAsync(service, token);
        if (!string.Equals(readback.Value, value, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"etcd readback from {service} did not match the value written to key {Key}.");
        if (readback.Revision != written)
            throw new InvalidOperationException(
                $"etcd readback from {service} returned revision {readback.Revision}, but the write header reported {written}.");
        return readback;
    }

    public async Task<EtcdValue> ReadAsync(CancellationToken token)
    {
        var service = await SelectSurvivingServiceAsync(token);
        return await ReadFromAsync(service, token);
    }

    public async Task StopLeaderAsync(string service, CancellationToken token)
    {
        RequireService(service);
        if (_stopped.Contains(service))
            throw new InvalidOperationException($"etcd member {service} is already stopped.");

        var nodes = await ObserveAsync(token);
        var target = nodes.Single(node => string.Equals(node.Service, service, StringComparison.Ordinal));
        var problems = new List<string>();
        if (nodes.Length != ServiceNames.Length)
            problems.Add("not all three members were observed");
        if (nodes.Any(node => node.Error is not null))
            problems.Add("at least one member did not report");
        if (nodes.Any(node => !IsRunning(node.Container)))
            problems.Add("not all members are running");
        if (nodes.Any(node => node.Voting != true))
            problems.Add("not all members are voting");
        if (nodes.Any(node => node.ClusterId is null || node.MemberId is null))
            problems.Add("not all members reported their cluster and member IDs");
        if (target.MemberId is null || target.LeaderId is null)
            problems.Add("the target did not report its member and leader IDs");
        if (target.MemberId is not null &&
            !string.Equals(target.MemberId, target.LeaderId, StringComparison.Ordinal))
            problems.Add("the target is not the reported leader");
        if (target.ClusterId is null ||
            nodes.Any(node => !string.Equals(node.ClusterId, target.ClusterId, StringComparison.Ordinal)))
            problems.Add("the members do not report one cluster");
        if (_deployedClusterId is null || _deployedMembers.Count != ServiceNames.Length)
        {
            problems.Add("the deployed cluster identity is not available");
        }
        else
        {
            if (!string.Equals(target.ClusterId, _deployedClusterId, StringComparison.Ordinal))
                problems.Add("the target does not match the deployed cluster");
            if (nodes.Any(node => !_deployedMembers.TryGetValue(node.Service, out var memberId) ||
                                  !string.Equals(memberId, node.MemberId, StringComparison.Ordinal)))
                problems.Add("the members do not match the deployed member identities");
        }
        if (nodes.Any(node => !string.Equals(node.LeaderId, target.MemberId, StringComparison.Ordinal)))
            problems.Add("the members do not unanimously report the target as leader");
        if (nodes.Select(node => node.MemberId).Distinct(StringComparer.Ordinal).Count() != ServiceNames.Length)
            problems.Add("the members do not report three distinct member IDs");
        if (problems.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to stop {service}: {string.Join("; ", problems)}. " + DescribeNodes(nodes));

        await _run.SetServiceRunningAsync(service, false, token);
        _stopped.Add(service);
    }

    public async Task RestartAsync(string service, CancellationToken token)
    {
        RequireService(service);
        await _run.SetServiceRunningAsync(service, true, token);
        _stopped.Remove(service);
        try
        {
            // Docker allocates a new ephemeral host port when a stopped container starts again.
            _ports[service] = await ReadPortAsync(service, token);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"etcd member {service} was started in its existing container, but its new client port could not be read.", ex);
        }
    }

    private async Task<int> ReadPortAsync(string service, CancellationToken token)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try { return await _run.GetPublishedPortAsync(service, 2379, token); }
            catch (InvalidOperationException ex) { last = ex; }
            await Task.Delay(150, token);
        }
        throw new InvalidOperationException(
            $"Docker did not report a local client port for etcd member {service}.", last);
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        await _run.CleanupAsync(token);
        _ports.Clear();
        _stopped.Clear();
        _deployedMembers.Clear();
        _deployedClusterId = null;
    }

    public void Dispose()
    {
        _http.Dispose();
        _run.Dispose();
    }

    private async Task<EtcdNode> ObserveNodeAsync(
        string service, IReadOnlyDictionary<string, string>? states, CancellationToken token)
    {
        var container = "unknown";
        if (states is not null && states.TryGetValue(service, out var reported) && !string.IsNullOrWhiteSpace(reported))
            container = reported.Trim();

        if (states is not null && !IsRunning(container))
            return new EtcdNode(service, container, null, null, null, null, null,
                $"Container state is {container}; no etcd request was sent.");
        if (states is null && _stopped.Contains(service))
            return new EtcdNode(service, "unknown", null, null, null, null, null,
                "This member was stopped by this run; no etcd request was sent.");

        try
        {
            using var status = await PostAsync(service, "/v3/maintenance/status", new { }, token);
            var root = status.RootElement;
            var clusterId = ReadId(root, "header", "cluster_id");
            var memberId = ReadId(root, "header", "member_id")
                ?? throw new InvalidDataException("The status response had no member ID.");
            var leaderId = ReadId(root, "leader");
            var revision = ReadLong(root, "header", "revision");

            using var members = await PostAsync(service, "/v3/cluster/member/list", new { }, token);
            var voting = ReadVoting(members.RootElement, memberId)
                ?? throw new InvalidDataException("The member list did not include the reporting member.");
            return new EtcdNode(service, container, clusterId, memberId, leaderId, revision, voting, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException
            or TimeoutException or JsonException or OperationCanceledException)
        {
            return new EtcdNode(service, container, null, null, null, null, null,
                $"etcd request to {service} failed: {Describe(ex)}");
        }
    }

    private async Task<EtcdNode[]> WaitUntilReadyAsync(IProgress<string> progress, CancellationToken token)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(DeployTimeout);
        EtcdNode[]? last = null;
        try
        {
            while (true)
            {
                var nodes = await ObserveAsync(startup.Token);
                last = nodes;
                if (IsReady(nodes))
                {
                    progress.Report($"Three voting etcd members report cluster {nodes[0].ClusterId} with leader {nodes[0].LeaderId}.");
                    return nodes;
                }
                await Task.Delay(300, startup.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The etcd cluster did not become ready within {DeployTimeout.TotalSeconds:0} seconds. " +
                (last is null ? "No member reported." : DescribeNodes(last)));
        }
    }

    private static bool IsReady(IReadOnlyList<EtcdNode> nodes)
    {
        if (nodes.Count != ServiceNames.Length || nodes.Any(node => node.Error is not null)) return false;
        if (nodes.Any(node => node.ClusterId is null || node.MemberId is null ||
                              node.LeaderId is null || node.Voting != true)) return false;
        if (nodes.Select(node => node.ClusterId).Distinct(StringComparer.Ordinal).Count() != 1) return false;
        if (nodes.Select(node => node.MemberId).Distinct(StringComparer.Ordinal).Count() != nodes.Count) return false;
        var leader = nodes[0].LeaderId;
        return nodes.All(node => string.Equals(node.LeaderId, leader, StringComparison.Ordinal)) &&
               nodes.Any(node => string.Equals(node.MemberId, leader, StringComparison.Ordinal));
    }

    private async Task<EtcdValue> ReadFromAsync(string service, CancellationToken token)
    {
        try
        {
            using var response = await PostAsync(service, "/v3/kv/range",
                new { key = Base64(Key) }, token);
            var root = response.RootElement;
            if (!root.TryGetProperty("kvs", out var kvs) || kvs.ValueKind != JsonValueKind.Array || kvs.GetArrayLength() == 0)
                throw new InvalidOperationException($"etcd key {Key} was not found.");
            var item = kvs[0];
            if (!item.TryGetProperty("value", out var encoded) || encoded.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"etcd range response for {Key} had no value.");
            string text;
            try { text = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.GetString()!)); }
            catch (FormatException ex) { throw new InvalidDataException("etcd range response had an invalid value.", ex); }
            var revision = ReadLong(item, "mod_revision")
                ?? throw new InvalidDataException("etcd range response had no KV revision.");
            return new EtcdValue(text, revision);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"etcd read from {service} failed: {ex.Message}", ex);
        }
    }

    private async Task<long> PutRawAsync(string service, string value, CancellationToken token)
    {
        try
        {
            using var response = await PostAsync(service, "/v3/kv/put",
                new { key = Base64(Key), value = Base64(value) }, token);
            return ReadLong(response.RootElement, "header", "revision")
                ?? throw new InvalidDataException("etcd put response had no header revision.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"etcd write to {service} failed: {ex.Message}", ex);
        }
    }

    private async Task<string> SelectSurvivingServiceAsync(CancellationToken token)
    {
        if (_ports.Count == 0)
            throw new InvalidOperationException("Deploy the etcd run before sending client requests.");

        IReadOnlyDictionary<string, string>? states = null;
        try
        {
            states = await _run.ReadContainerStatesAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsDockerObservationFailure(ex))
        {
            // Docker state is unavailable; fall back to the members this runtime stopped itself.
        }

        if (states is not null)
        {
            foreach (var service in ServiceNames)
            {
                if (!_stopped.Contains(service) &&
                    states.TryGetValue(service, out var state) && IsRunning(state))
                    return service;
            }
            throw new InvalidOperationException("No etcd member is running; no client request was sent.");
        }

        // Docker state is unavailable; choose one member this runtime has not stopped.
        // The caller sends exactly one request and reports any failure instead of retrying elsewhere.
        foreach (var service in ServiceNames)
        {
            if (!_stopped.Contains(service) && _ports.ContainsKey(service))
                return service;
        }
        throw new InvalidOperationException("No surviving etcd member is available for a client request.");
    }

    private async Task<JsonDocument> PostAsync(string service, string path, object body, CancellationToken token)
    {
        if (!_ports.TryGetValue(service, out var port))
            throw new InvalidOperationException($"etcd member {service} has no published client port.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync($"http://127.0.0.1:{port}{path}", content, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"etcd {path} on {service} failed with HTTP {(int)response.StatusCode} ({response.StatusCode}): {Trim(text)}");
            try { return JsonDocument.Parse(text); }
            catch (JsonException ex) { throw new InvalidDataException($"etcd {path} on {service} returned invalid JSON.", ex); }
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"etcd {path} on {service} did not answer within {RequestTimeout.TotalSeconds:0} seconds.", ex);
        }
    }

    private void RequireService(string service)
    {
        if (!ServiceNames.Contains(service, StringComparer.Ordinal))
            throw new ArgumentException("Unknown etcd service.", nameof(service));
    }

    private static async Task EnsureImageAsync(string endpoint, IProgress<string> progress, CancellationToken token)
    {
        var inspect = await DockerCommand.RunResultAsync(token, endpoint,
            "image", "inspect", "--format", "{{.Id}}", Image);
        if (inspect.ExitCode == 0) return;
        progress.Report($"Pulling {Image}…");
        await DockerCommand.RunAsync(token, endpoint, "pull", Image);
    }

    private static bool IsRunning(string state) =>
        string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);

    private static bool IsDockerObservationFailure(Exception ex) =>
        ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception
            or UnauthorizedAccessException;

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string? ReadId(JsonElement element, params string[] path)
    {
        var value = ReadElement(element, path);
        if (value is null) return null;
        string? text = value.Value.ValueKind switch
        {
            JsonValueKind.String => value.Value.GetString(),
            JsonValueKind.Number => value.Value.GetRawText(),
            _ => null
        };
        return string.IsNullOrEmpty(text) || text == "0" ? null : text;
    }

    private static long? ReadLong(JsonElement element, params string[] path)
    {
        var value = ReadElement(element, path);
        if (value is null) return null;
        if (value.Value.ValueKind == JsonValueKind.Number && value.Value.TryGetInt64(out var number)) return number;
        if (value.Value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.Value.GetString(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out number))
            return number;
        return null;
    }

    private static JsonElement? ReadElement(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
                return null;
        }
        return current;
    }

    private static bool? ReadVoting(JsonElement root, string memberId)
    {
        if (!root.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var member in members.EnumerateArray())
        {
            if (!string.Equals(ReadId(member, "ID"), memberId, StringComparison.Ordinal)) continue;
            if (member.TryGetProperty("isLearner", out var learner))
            {
                if (learner.ValueKind == JsonValueKind.True) return false;
                if (learner.ValueKind == JsonValueKind.False) return true;
            }
            return true;
        }
        return null;
    }

    private static string Describe(Exception ex)
    {
        var message = ex.Message.Trim();
        return message.Length == 0 ? ex.GetType().Name : message.Length > 300 ? message[..300] : message;
    }

    private static string DescribeNodes(IEnumerable<EtcdNode> nodes) => string.Join(" ", nodes.Select(node =>
        node.Error is null
            ? $"{node.Service} ({node.Container}): cluster {node.ClusterId ?? "unknown"}, member {node.MemberId ?? "unknown"}, leader {node.LeaderId ?? "unknown"}, revision {node.Revision?.ToString() ?? "unknown"}, voting {node.Voting?.ToString() ?? "unknown"}."
            : $"{node.Service} ({node.Container}): {node.Error}"));

    private static string Trim(string value)
    {
        var text = value.Trim();
        return text.Length <= 300 ? text : text[..300];
    }
}
