using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WUWAScope.Docker;

/// <summary>A run-scoped HDFS lab with one NameNode and two DataNodes.</summary>
public sealed class HdfsLab : IClusterLab
{
    private const string HdfsImage = "apache/hadoop:3.4.3";
    private const string RunKind = "docker-lab/hdfs-v1";
    private const string NameNode = "namenode";
    private const string FileName = "record";
    private static readonly Regex BlockLine = new(
        @"Live_repl=(\d+).*(?:DatanodeInfoWithStorage\[([^,\]]+)[^\]]*\])",
        RegexOptions.CultureInvariant);
    private static readonly string[] ServiceNames = [NameNode, "datanode-1", "datanode-2"];
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(90);
    private readonly ComposeRun _run = new(RunKind);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private string? _lastValue;

    public HdfsLab() { }

    public string Id => _run.Id;
    public string Title => "HDFS replicated file";
    public string Instructions => "Write a run-specific file, stop one DataNode, read through HDFS, then restart it and verify block replication.";
    public string Image => HdfsImage;
    public bool NeedsCleanup => _run.NeedsCleanup;
    public IReadOnlyList<string> Services => ServiceNames;

    public async Task DeployAsync(IProgress<string> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(progress);
        progress.Report("Checking the local Docker engine…");
        var endpoint = await DockerCommand.GetLocalEndpointAsync(token);
        await ComposeRun.PullIfMissingAsync(endpoint, HdfsImage, progress, token);

        var services = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [NameNode] = Service("namenode", ["hdfs", "namenode"], true),
            ["datanode-1"] = Service("datanode-1", ["hdfs", "datanode"], false),
            ["datanode-2"] = Service("datanode-2", ["hdfs", "datanode"], false)
        };
        await _run.PrepareAsync(endpoint, ServiceNames, JsonSerializer.Serialize(new { services }), [], token);
        progress.Report("Starting one NameNode and two DataNodes on a private Compose network…");
        await _run.StartProjectAsync(token);
        progress.Report("Waiting for the NameNode and both DataNodes to register…");
        try
        {
            await WaitForLiveDataNodesAsync(2, token);
            var client = await SelectRunningServiceAsync(token);
            await _run.ExecAsync(client, token, "hdfs", "dfs", "-mkdir", "-p", FileDirectory);
            progress.Report("HDFS is ready with two live DataNodes.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"HDFS did not become ready within {WaitTimeout.TotalSeconds:0} seconds.");
        }
    }

    public async Task<LabNode[]> ObserveAsync(CancellationToken token)
    {
        IReadOnlyDictionary<string, string>? states = null;
        string? dockerError = null;
        try { states = await _run.ReadContainerStatesAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { dockerError = Limit(ex.Message); }

        IReadOnlySet<string>? live = null;
        string? registrationError = null;
        try { live = await ReadLiveDataNodesAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { registrationError = Limit(ex.Message); }

        var nodes = new List<LabNode>(ServiceNames.Length);
        foreach (var service in ServiceNames)
        {
            var container = states is not null && states.TryGetValue(service, out var state) ? state : "unknown";
            var isDataNode = service != NameNode;
            var registered = isDataNode && live?.Contains(service) == true;
            string? detail = service == NameNode
                ? live is null ? null : $"NameNode JMX live DataNodes: {live.Count} ({string.Join(", ", live.Order(StringComparer.Ordinal))})."
                : live is null ? null : registered ? "Registered live with the NameNode." : "Not listed as live by the NameNode.";
            if (service == NameNode && _lastValue is not null)
            {
                try
                {
                    var report = await ReadFsckAsync(token);
                    detail += $" File block replication observed by NameNode fsck: {FormatBlockReplicas(report)}.";
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { detail += $" File block replication: unknown (fsck failed: {Limit(ex.Message)})."; }
            }
            var errors = new List<string>();
            if (dockerError is not null) errors.Add($"Docker state unavailable: {dockerError}");
            if (registrationError is not null) errors.Add($"NameNode registration unavailable: {registrationError}");
            if (states is not null && !IsRunning(container) &&
                !(isDataNode && live is not null && !registered))
                errors.Add($"Docker container state is {container}.");
            if (isDataNode && live is not null && IsRunning(container) && !registered)
                errors.Add("Docker reports running, but the NameNode does not report this DataNode live.");
            nodes.Add(new LabNode(service, container, isDataNode ? registered ? "live DataNode" : live is null ? null : "not live" : "NameNode",
                detail, errors.Count == 0 ? null : string.Join(" ", errors)));
        }
        return nodes.ToArray();
    }

    public bool CanStop(string service)
    {
        return ServiceNames.Skip(1).Contains(service, StringComparer.Ordinal);
    }

    public async Task StopAsync(string service, CancellationToken token)
    {
        RequireDataNode(service);
        if (_stopped.Count != 0) throw new InvalidOperationException("Only one DataNode may be stopped at a time.");
        var states = await _run.ReadContainerStatesAsync(token);
        var live = await ReadLiveDataNodesAsync(token);
        if (ServiceNames.Skip(1).Any(name => !states.TryGetValue(name, out var state) || !IsRunning(state)) ||
            live.Count != 2 || !live.Contains(service))
            throw new InvalidOperationException("Refusing to stop unless Docker reports both DataNodes running and the NameNode reports both DataNodes live.");
        await _run.SetServiceRunningAsync(service, false, token);
        _stopped.Add(service);
        await WaitForLiveDataNodesAsync(1, token);
    }

    public async Task RestartAsync(string service, CancellationToken token)
    {
        RequireDataNode(service);
        if (!_stopped.Contains(service)) throw new InvalidOperationException("Restart the DataNode stopped by this run.");
        await _run.SetServiceRunningAsync(service, true, token);
        await WaitForLiveDataNodesAsync(2, token);
        if (_lastValue is not null)
            await WaitForReplicationAsync(2, token);
        _stopped.Remove(service);
    }

    public async Task<string> WriteAsync(string value, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("HDFS text input cannot contain a null character.", nameof(value));
        var live = await ReadLiveDataNodesAsync(token);
        var expected = 2 - _stopped.Count;
        if (live.Count != expected || expected < 1)
            throw new InvalidOperationException($"Cannot write: expected {expected} live DataNode(s), NameNode reports {live.Count}.");
        var client = await SelectRunningServiceAsync(token);
        var bytes = Encoding.UTF8.GetBytes(value);
        var input = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetString(bytes);
        var output = await _run.ExecWithInputAsync(client, input, token,
            "hdfs", "dfs", "-put", "-f", "-", FilePath);
        var readback = await ReadFileAsync(client, token);
        if (!string.Equals(value, readback, StringComparison.Ordinal))
            throw new InvalidDataException("HDFS file readback did not exactly match the submitted text.");
        _lastValue = value;
        return $"Wrote and verified {bytes.Length} UTF-8 bytes at {FilePath} through HDFS using {client}. {Limit(output)}".Trim();
    }

    public async Task<string> ReadAsync(string service, CancellationToken token)
    {
        RequireService(service);
        if (_lastValue is null) throw new InvalidOperationException("Write a file in this run before reading.");
        return await ReadFileAsync(service, token);
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        await _run.CleanupAsync(token);
        _lastValue = null;
        _stopped.Clear();
    }

    public void Dispose() => _run.Dispose();

    private object Service(string hostname, string[] command, bool nameNode)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CORE-SITE_XML_fs.defaultFS"] = "hdfs://namenode:9000",
            ["HDFS-SITE_XML_dfs.replication"] = "2",
            ["HDFS-SITE_XML_dfs.namenode.datanode.registration.ip-hostname-check"] = "false",
            ["HDFS-SITE_XML_dfs.namenode.heartbeat.recheck-interval"] = "3000",
            ["HDFS-SITE_XML_dfs.heartbeat.interval"] = "1",
            ["HDFS-SITE_XML_dfs.blockreport.intervalMsec"] = "1000",
            ["WAITFOR"] = nameNode ? "" : "namenode:9000",
            ["WAITFOR_TIMEOUT"] = "90"
        };
        if (nameNode) environment["ENSURE_NAMENODE_DIR"] = "/tmp/hadoop-root/dfs/name";
        else
        {
            environment["HDFS-SITE_XML_dfs.datanode.hostname"] = hostname;
            environment["HDFS-SITE_XML_dfs.datanode.data.dir"] = $"file:///tmp/hadoop-root/dfs/data-{hostname}";
        }
        return new
        {
            image = HdfsImage,
            hostname,
            user = "hadoop",
            environment,
            command,
            volumes = Array.Empty<string>()
        };
    }

    private string FileDirectory => $"/wuwascope/{Id}";
    private string FilePath => $"{FileDirectory}/{FileName}";

    private async Task<string> ReadFileAsync(string service, CancellationToken token)
    {
        var output = await _run.ExecAsync(service, token, "hdfs", "dfs", "-cat", FilePath);
        return output;
    }

    private async Task WaitForLiveDataNodesAsync(int expected, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(WaitTimeout);
        string last = "no NameNode report";
        try
        {
            while (true)
            {
                var states = await _run.ReadContainerStatesAsync(wait.Token);
                IReadOnlySet<string> live;
                try { live = await ReadLiveDataNodesAsync(wait.Token); }
                catch (OperationCanceledException) when (wait.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    last = $"NameNode live-node query unavailable: {Limit(ex.Message)}";
                    await Task.Delay(300, wait.Token);
                    continue;
                }
                var running = ServiceNames.Skip(1).Count(name => states.TryGetValue(name, out var state) && IsRunning(state));
                if (states.TryGetValue(NameNode, out var nn) && IsRunning(nn) &&
                    running == expected && live.Count == expected &&
                    live.All(name => states.TryGetValue(name, out var state) && IsRunning(state)))
                    return;
                last = $"Docker-running DataNodes={running}, NameNode-live DataNodes={string.Join(",", live.Order(StringComparer.Ordinal))}.";
                await Task.Delay(300, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"HDFS did not report {expected} live DataNode(s) within {WaitTimeout.TotalSeconds:0} seconds. Last evidence: {last}");
        }
    }

    private async Task<IReadOnlySet<string>> ReadLiveDataNodesAsync(CancellationToken token)
    {
        var json = await _run.ExecAsync(NameNode, token, "curl", "-fsS",
            "http://localhost:9870/jmx?qry=Hadoop:service=NameNode,name=NameNodeInfo");
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("beans", out var beans) || beans.GetArrayLength() == 0 ||
            !beans[0].TryGetProperty("LiveNodes", out var value))
            throw new InvalidDataException("NameNode JMX did not return LiveNodes.");
        using var nodes = JsonDocument.Parse(value.GetString() ?? "{}");
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in nodes.RootElement.EnumerateObject())
        {
            var name = property.Value.TryGetProperty("name", out var nodeName) ? nodeName.GetString() : null;
            foreach (var service in ServiceNames.Skip(1))
                if ((name?.StartsWith(service + ":", StringComparison.Ordinal) ?? false) ||
                    property.Name.StartsWith(service + ":", StringComparison.Ordinal) ||
                    property.Name.Equals(service, StringComparison.Ordinal))
                    result.Add(service);
        }
        return result;
    }

    private async Task WaitForReplicationAsync(int expected, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(WaitTimeout);
        string last = "fsck has not reported the run file";
        try
        {
            while (true)
            {
                var result = await ReadFsckAsync(wait.Token);
                if (HasExpectedReplication(result, expected)) return;
                last = Limit(result);
                await Task.Delay(400, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"HDFS file did not report {expected} block replica(s) within {WaitTimeout.TotalSeconds:0} seconds. Last fsck evidence: {last}");
        }
    }

    private static bool HasExpectedReplication(string report, int expected)
    {
        if (!report.Contains("Status: HEALTHY", StringComparison.OrdinalIgnoreCase)) return false;
        var blocks = GetBlockReplicaCounts(report);
        return blocks is not null && blocks.Length > 0 && blocks.All(count => count == expected);
    }

    private async Task<string> ReadFsckAsync(CancellationToken token)
    {
        var client = await SelectRunningServiceAsync(token);
        return await _run.ExecAsync(client, token, "hdfs", "fsck", FilePath, "-files", "-blocks", "-locations");
    }

    private static int[]? GetBlockReplicaCounts(string report)
    {
        var counts = new List<int>();
        foreach (var line in report.Split('\n'))
        {
            if (!line.Contains("Live_repl=", StringComparison.Ordinal)) continue;
            var match = BlockLine.Match(line);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var liveReplicas)) return null;
            var locations = Regex.Matches(line, @"DatanodeInfoWithStorage\[([^,\]]+)",
                RegexOptions.CultureInvariant).Select(item => item.Groups[1].Value)
                .Distinct(StringComparer.Ordinal).Count();
            if (locations != liveReplicas) return null;
            counts.Add(liveReplicas);
        }
        return counts.ToArray();
    }

    private static string FormatBlockReplicas(string report)
    {
        var counts = GetBlockReplicaCounts(report);
        return counts is null || counts.Length == 0
            ? "unknown (incomplete or inconsistent block-location evidence)"
            :
            $"{counts.Length} block(s), live replicas [{string.Join(", ", counts)}]";
    }

    private async Task<string> SelectRunningServiceAsync(CancellationToken token)
    {
        var states = await _run.ReadContainerStatesAsync(token);
        return ServiceNames.FirstOrDefault(name =>
            states.TryGetValue(name, out var state) && IsRunning(state))
            ?? throw new InvalidOperationException("No running HDFS service is available for a client operation.");
    }

    private void RequireService(string service)
    {
        if (!ServiceNames.Contains(service, StringComparer.Ordinal))
            throw new ArgumentException("Unknown HDFS service.", nameof(service));
    }

    private void RequireDataNode(string service)
    {
        if (!ServiceNames.Skip(1).Contains(service, StringComparer.Ordinal))
            throw new ArgumentException("Only a DataNode can be stopped or restarted.", nameof(service));
    }

    private static bool IsRunning(string state) => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
    private static string Limit(string value) => value.Length > 400 ? value[..400] : value;
}
