using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace WUWAScope.Docker;

/// <summary>A disposable three-voter KRaft Kafka lab with one replicated topic.</summary>
public sealed class KafkaLab : IClusterLab
{
    private const string KafkaImage = "apache/kafka:4.3.2";
    private const string RunKind = "docker-lab/kafka-v1";
    private const string Topic = "wuwascope-record";
    private const string BootstrapPort = "9092";
    private static readonly string[] ServiceNames = ["kafka-1", "kafka-2", "kafka-3"];
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(90);
    private static readonly Regex PartitionLine = new(
        @"Partition:\s*(\d+)\s+Leader:\s*(-?\d+)\s+Replicas:\s*([0-9,]+)\s+Isr:\s*([0-9,]+)",
        RegexOptions.CultureInvariant);
    private readonly ComposeRun _run = new(RunKind);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private string? _lastValue;
    private long? _lastOffset;

    public KafkaLab() { }

    public string Id => _run.Id;
    public string Title => "Kafka replicated topic";
    public string Instructions => "Write one record, read it from a selected broker, then stop or restart a broker to observe ISR membership.";
    public string Image => KafkaImage;
    public bool NeedsCleanup => _run.NeedsCleanup;
    public IReadOnlyList<string> Services => ServiceNames;

    public async Task DeployAsync(IProgress<string> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(progress);
        progress.Report("Checking the local Docker engine…");
        var endpoint = await DockerCommand.GetLocalEndpointAsync(token);
        await ComposeRun.PullIfMissingAsync(endpoint, KafkaImage, progress, token);
        var clusterId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var voters = string.Join(',', Enumerable.Range(1, 3).Select(id => $"{id}@kafka-{id}:9093"));
        var services = ServiceNames.Select((name, index) => new
        {
            name,
            configuration = (object)new
            {
                image = KafkaImage,
                hostname = name,
                environment = new Dictionary<string, string>
                {
                    ["CLUSTER_ID"] = clusterId,
                    ["KAFKA_NODE_ID"] = (index + 1).ToString(CultureInfo.InvariantCulture),
                    ["KAFKA_PROCESS_ROLES"] = "broker,controller",
                    ["KAFKA_LISTENERS"] = "PLAINTEXT://:9092,CONTROLLER://:9093",
                    ["KAFKA_ADVERTISED_LISTENERS"] = $"PLAINTEXT://{name}:9092",
                    ["KAFKA_CONTROLLER_LISTENER_NAMES"] = "CONTROLLER",
                    ["KAFKA_CONTROLLER_QUORUM_VOTERS"] = voters,
                    ["KAFKA_LISTENER_SECURITY_PROTOCOL_MAP"] = "CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT",
                    ["KAFKA_INTER_BROKER_LISTENER_NAME"] = "PLAINTEXT",
                    ["KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR"] = "3",
                    ["KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR"] = "3",
                    ["KAFKA_TRANSACTION_STATE_LOG_MIN_ISR"] = "2",
                    ["KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS"] = "0",
                    ["KAFKA_HEAP_OPTS"] = "-Xms256m -Xmx256m"
                },
                volumes = new[] { $"{name}-data:/var/lib/kafka/data" }
            }
        }).ToDictionary(item => item.name, item => item.configuration, StringComparer.Ordinal);
        var volumes = ServiceNames.ToDictionary(name => $"{name}-data", _ => new { }, StringComparer.Ordinal);
        await _run.PrepareAsync(endpoint, ServiceNames, JsonSerializer.Serialize(new { services, volumes }), [], token);
        progress.Report("Starting three KRaft brokers and voters…");
        await _run.StartProjectAsync(token);
        progress.Report("Waiting for all three brokers to join the topic…");
        using var deploy = CancellationTokenSource.CreateLinkedTokenSource(token);
        deploy.CancelAfter(WaitTimeout);
        try
        {
            await WaitForBrokersAsync(deploy.Token);
            var broker = await SelectRunningBrokerAsync(deploy.Token);
            await _run.ExecAsync(broker, deploy.Token, "/opt/kafka/bin/kafka-topics.sh",
                "--bootstrap-server", Bootstrap(broker), "--create", "--if-not-exists", "--topic", Topic,
                "--partitions", "1", "--replication-factor", "3",
                "--config", "min.insync.replicas=2");
            await WaitForIsrAsync(3, deploy.Token);
            progress.Report("Kafka topic is ready with one partition and three in-sync replicas.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Kafka did not become ready before the deployment deadline.");
        }
    }

    public async Task<LabNode[]> ObserveAsync(CancellationToken token)
    {
        IReadOnlyDictionary<string, string>? states = null;
        string? dockerError = null;
        try { states = await _run.ReadContainerStatesAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { dockerError = Limit(ex.Message); }

        return await Task.WhenAll(ServiceNames.Select(ObserveServiceAsync));

        async Task<LabNode> ObserveServiceAsync(string service)
        {
            var container = states is not null && states.TryGetValue(service, out var state) ? state : "unknown";
            var errors = new List<string>();
            if (dockerError is not null) errors.Add($"Docker state unavailable: {dockerError}");
            if (states is not null && !IsRunning(container))
                return new LabNode(service, container, null, null, Join(errors, $"Container state is {container}; Kafka was not queried."));
            if (states is null && _stopped.Contains(service))
                return new LabNode(service, "unknown", null, null, Join(errors, "Stopped by this run; Kafka was not queried."));
            try
            {
                var description = await DescribeTopicAsync(service, token);
                var partition = ParsePartition(description);
                if (partition is null)
                    return new LabNode(service, container, null, null, Join(errors, "Kafka topic description did not report partition 0, leader, replicas and ISR."));
                var leader = ServiceForId(partition.Value.Leader);
                var role = leader is null ? null : leader == service ? "partition leader" : "replica";
                return new LabNode(service, container, role,
                    $"Topic description via {service}; partition 0 leader: {leader ?? $"broker ID {partition.Value.Leader}"}; replicas: {FormatIds(partition.Value.Replicas)}; ISR: {FormatIds(partition.Value.Isr)}",
                    Join(errors, role is null ? "Kafka reported an unknown partition leader." : null));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return new LabNode(service, container, null, null, Join(errors, $"Kafka topic observation failed: {Limit(ex.Message)}"));
            }
        }
    }

    public bool CanStop(string service) => ServiceNames.Contains(service, StringComparer.Ordinal);

    public async Task StopAsync(string service, CancellationToken token)
    {
        RequireService(service);
        if (_stopped.Count != 0) throw new InvalidOperationException("Only one Kafka broker may be stopped at a time.");
        var observed = await ObserveAsync(token);
        if (observed.Any(node => !IsRunning(node.Container) || node.Error is not null))
            throw new InvalidOperationException("Refusing to stop a broker unless Docker and a fully in-sync three-broker topic are confirmed.");
        var partition = ParsePartition(await DescribeTopicAsync(service, token));
        if (partition is null || partition.Value.Isr.Count != 3 ||
            !partition.Value.Replicas.SetEquals([1, 2, 3]) || !partition.Value.Isr.SetEquals([1, 2, 3]))
            throw new InvalidOperationException("Refusing to stop a broker unless the topic reports all three replicas in sync.");
        await _run.SetServiceRunningAsync(service, false, token);
        _stopped.Add(service);
        await WaitForIsrAsync(2, token);
    }

    public async Task RestartAsync(string service, CancellationToken token)
    {
        RequireService(service);
        if (!_stopped.Contains(service)) throw new InvalidOperationException("Restart the broker stopped by this run.");
        await _run.SetServiceRunningAsync(service, true, token);
        await WaitForIsrAsync(3, token);
        _stopped.Remove(service);
    }

    public async Task<string> WriteAsync(string value, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\n') || value.Contains('\r'))
            throw new ArgumentException("Kafka's single-record console operation accepts one line of text.", nameof(value));
        await WaitForIsrAsync(3 - _stopped.Count, token);
        var broker = await SelectRunningBrokerAsync(token);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        var input = encoded + "\n";
        var previousEndOffset = await GetEndOffsetAsync(broker, token);
        var output = await _run.ExecWithInputAsync(broker, input, token,
            "/opt/kafka/bin/kafka-console-producer.sh",
            "--bootstrap-server", Bootstrap(broker), "--topic", Topic,
            "--command-property", "acks=all");
        var endOffset = await GetEndOffsetAsync(broker, token);
        if (endOffset != previousEndOffset + 1)
            throw new InvalidDataException($"Kafka did not report exactly one new record (offset before {previousEndOffset}, after {endOffset}).");
        var offset = endOffset - 1;
        var readback = await ConsumeAtOffsetAsync(broker, offset, token);
        if (!string.Equals(readback, value, StringComparison.Ordinal))
            throw new InvalidDataException($"Kafka record at offset {offset} did not match the submitted value.");
        _lastValue = encoded;
        _lastOffset = offset;
        return $"Wrote and verified one record via {broker} with acks=all at partition 0 offset {offset}. {Limit(output)}".Trim();
    }

    public async Task<string> ReadAsync(string service, CancellationToken token)
    {
        RequireService(service);
        if (_lastValue is null) throw new InvalidOperationException("Write a Kafka record in this run before reading.");
        var offset = _lastOffset ?? throw new InvalidOperationException("The latest Kafka record offset is unavailable.");
        return await ConsumeAtOffsetAsync(service, offset, token);
    }

    private async Task<string> ConsumeAtOffsetAsync(string service, long offset, CancellationToken token)
    {
        var output = await _run.ExecAsync(service, token,
            "/opt/kafka/bin/kafka-console-consumer.sh", "--bootstrap-server", Bootstrap(service),
            "--topic", Topic, "--partition", "0", "--offset", offset.ToString(CultureInfo.InvariantCulture),
            "--max-messages", "1", "--timeout-ms", "10000");
        var records = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (records.Length != 1) throw new InvalidOperationException($"Kafka did not return exactly the latest partition-0 record through {service}.");
        try
        {
            var value = Encoding.UTF8.GetString(Convert.FromBase64String(records[0]));
            return value;
        }
        catch (FormatException ex) { throw new InvalidDataException($"Kafka returned an invalid record from {service}.", ex); }
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        await _run.CleanupAsync(token);
        _lastValue = null;
        _lastOffset = null;
        _stopped.Clear();
    }

    public void Dispose() => _run.Dispose();

    private async Task WaitForBrokersAsync(CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(WaitTimeout);
        string last = "no quorum report";
        try
        {
            while (true)
            {
                var states = await _run.ReadContainerStatesAsync(wait.Token);
                if (ServiceNames.All(name => states.TryGetValue(name, out var state) && IsRunning(state)))
                {
                    var reports = await Task.WhenAll(ServiceNames.Select(async name =>
                    {
                        try
                        {
                            var output = await _run.ExecAsync(name, wait.Token, "/opt/kafka/bin/kafka-metadata-quorum.sh",
                                "--bootstrap-server", Bootstrap(name), "describe", "--status");
                            var ready = output.Contains("ClusterId:", StringComparison.Ordinal) && output.Contains("LeaderId:", StringComparison.Ordinal);
                            return (Name: name, Ready: ready, Error: ready ? (string?)null : "missing ClusterId/LeaderId");
                        }
                        catch (OperationCanceledException) when (wait.IsCancellationRequested) { throw; }
                        catch (Exception ex) { return (Name: name, Ready: false, Error: ex.Message); }
                    }));
                    if (reports.All(item => item.Ready)) return;
                    last = string.Join("; ", reports.Select(item => $"{item.Name}: {item.Error ?? "ready"}"));
                }
                else
                {
                    last = string.Join("; ", ServiceNames.Select(name =>
                        $"{name}: {(states.TryGetValue(name, out var state) ? state : "unknown")}"));
                }
                await Task.Delay(350, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Kafka brokers did not report quorum readiness within {WaitTimeout.TotalSeconds:0} seconds: {last}");
        }
    }

    private async Task WaitForIsrAsync(int expectedCount, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(WaitTimeout);
        string last = "no topic report";
        try
        {
            while (true)
            {
                var states = await _run.ReadContainerStatesAsync(wait.Token);
                var running = ServiceNames.Where(name => states.TryGetValue(name, out var state) && IsRunning(state)).ToArray();
                var descriptions = await Task.WhenAll(running.Select(async name =>
                {
                    try { return (Name: name, Description: await DescribeTopicAsync(name, wait.Token), Error: (string?)null); }
                    catch (OperationCanceledException) when (wait.IsCancellationRequested) { throw; }
                    catch (Exception ex) { return (Name: name, Description: "", Error: ex.Message); }
                }));
                var reports = descriptions.Select(item => (item.Name, Part: ParsePartition(item.Description), item.Error)).ToArray();
                var valid = reports.Where(item => item.Part is not null && item.Error is null).ToArray();
                var runningIds = running.Select(name => Array.IndexOf(ServiceNames, name) + 1).ToHashSet();
                if (running.Length == expectedCount && valid.Length == expectedCount &&
                    valid.All(item => item.Part!.Value.Leader > 0 &&
                        item.Part.Value.Replicas.SetEquals([1, 2, 3]) &&
                        item.Part.Value.Isr.SetEquals(runningIds) &&
                        item.Part.Value.Isr.Contains(item.Part.Value.Leader)) &&
                    valid.Select(item => item.Part!.Value.Leader).Distinct().Count() == 1)
                    return;
                last = string.Join("; ", reports.Select(item =>
                    $"{item.Name}: {item.Error ?? (item.Part is { } part ? FormatPartition(part) : "topic unavailable")}"));
                await Task.Delay(350, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Kafka did not reach {expectedCount} ready in-sync replicas within {WaitTimeout.TotalSeconds:0} seconds: {last}");
        }
    }

    private async Task<string> DescribeTopicAsync(string service, CancellationToken token) =>
        await _run.ExecAsync(service, token, "/opt/kafka/bin/kafka-topics.sh",
            "--bootstrap-server", Bootstrap(service), "--describe", "--topic", Topic);

    private async Task<long> GetEndOffsetAsync(string service, CancellationToken token)
    {
        var output = await _run.ExecAsync(service, token, "/opt/kafka/bin/kafka-get-offsets.sh",
            "--bootstrap-server", Bootstrap(service), "--topic", Topic, "--time", "-1");
        var rows = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(':')).Where(fields => fields.Length == 3 && fields[0] == Topic && fields[1] == "0").ToArray();
        if (rows.Length != 1 || !long.TryParse(rows[0][2], NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
            throw new InvalidDataException($"Kafka did not report a valid end offset for {Topic} partition 0 through {service}.");
        return offset;
    }

    private async Task<string> SelectRunningBrokerAsync(CancellationToken token)
    {
        var states = await _run.ReadContainerStatesAsync(token);
        var service = ServiceNames.FirstOrDefault(name => !_stopped.Contains(name) &&
            states.TryGetValue(name, out var state) && IsRunning(state));
        return service ?? throw new InvalidOperationException("No running Kafka broker is available.");
    }

    private static string Bootstrap(string service) => $"{service}:{BootstrapPort}";

    private static (int Leader, HashSet<int> Replicas, HashSet<int> Isr)? ParsePartition(string text)
    {
        var matches = PartitionLine.Matches(text);
        if (matches.Count != 1 || matches[0].Groups[1].Value != "0" ||
            !int.TryParse(matches[0].Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var leader))
            return null;
        static HashSet<int>? ParseIds(string value)
        {
            var result = new HashSet<int>();
            foreach (var part in value.Split(','))
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !result.Add(id))
                    return null;
            return result;
        }
        var replicas = ParseIds(matches[0].Groups[3].Value);
        var isr = ParseIds(matches[0].Groups[4].Value);
        return replicas is null || isr is null ? null : (leader, replicas, isr);
    }

    private static string? ServiceForId(int id) => id is >= 1 and <= 3 ? ServiceNames[id - 1] : null;
    private static string FormatIds(IEnumerable<int> ids) => string.Join(",", ids.Order());
    private static string FormatPartition((int Leader, HashSet<int> Replicas, HashSet<int> Isr) partition) =>
        $"leader={partition.Leader}, replicas=[{FormatIds(partition.Replicas)}], ISR=[{FormatIds(partition.Isr)}]";
    private void RequireService(string service)
    {
        if (!CanStop(service)) throw new ArgumentException("Unknown Kafka broker.", nameof(service));
    }

    private static bool IsRunning(string state) => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
    private static string? Join(IEnumerable<string> errors, string? extra = null)
    {
        var message = string.Join(" ", errors.Concat(extra is null ? [] : [extra]));
        return message.Length == 0 ? null : message;
    }
    private static string Limit(string value) => value.Length > 300 ? value[..300] : value;
}
