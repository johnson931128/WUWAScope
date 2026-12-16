using System.Globalization;
using System.Text.Json;

namespace WUWAScope.Docker;

internal static class RunPaths
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WUWAScope", "runs");

    public static bool IsValidId(string? id)
    {
        if (id is null || id.Length != 37 || !id.StartsWith("wuwa-", StringComparison.Ordinal)) return false;
        for (var i = 5; i < id.Length; i++)
        {
            var c = id[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return true;
    }

    public static void ValidateId(string? id)
    {
        if (!IsValidId(id)) throw new ArgumentException("Invalid run ID.", nameof(id));
    }

    public static string DirectoryFor(string id)
    {
        ValidateId(id);
        var root = Path.GetFullPath(Root);
        var directory = Path.GetFullPath(Path.Combine(root, id));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(directory), root, comparison))
            throw new InvalidOperationException("Run state path is outside the run folder.");
        return directory;
    }

    public static string ComposePath(string id) => Path.Combine(DirectoryFor(id), "compose.json");
    public static string MetadataPath(string id) => Path.Combine(DirectoryFor(id), "run.json");

    public static string LockPath(string id)
    {
        ValidateId(id);
        return Path.Combine(Path.GetFullPath(Root), id + ".lock");
    }

    public static bool IsReparsePoint(string id)
    {
        var directory = DirectoryFor(id);
        try
        {
            return (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public static async Task WriteAtomicAsync(string path, string content, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("Invalid run state path.");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, content, token);
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
            }
        }
    }
}

internal sealed class RunLock : IDisposable
{
    private FileStream? _stream;

    private RunLock(FileStream stream) => _stream = stream;

    public static RunLock Acquire(string id)
    {
        RunPaths.ValidateId(id);
        Directory.CreateDirectory(RunPaths.Root);
        try
        {
            var stream = new FileStream(RunPaths.LockPath(id), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose);
            return new RunLock(stream);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"Run {id} is active or locked by another process.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException($"Cannot lock run {id}.", ex);
        }
    }

    public static bool IsAvailable(string id)
    {
        var path = RunPaths.LockPath(id);
        if (!File.Exists(path)) return true;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        stream?.Dispose();
    }
}

internal sealed record RunMetadata(
    string Id,
    string Project,
    string Kind,
    string Endpoint,
    string[] Services,
    string[] OwnedImages,
    DateTimeOffset StartedAt)
{
    public const string TeachingKind = "task-scheduling/teaching-v1";

    public static RunMetadata Validate(RunMetadata? metadata, string expectedId)
    {
        RunPaths.ValidateId(expectedId);
        if (metadata is null) throw new InvalidDataException("Run metadata is missing.");
        if (!string.Equals(metadata.Id, expectedId, StringComparison.Ordinal) ||
            !string.Equals(metadata.Project, expectedId, StringComparison.Ordinal))
            throw new InvalidDataException("Run metadata does not match this run ID.");
        if (string.IsNullOrWhiteSpace(metadata.Kind) || metadata.Kind.Length > 100 || metadata.Kind.Any(char.IsControl))
            throw new InvalidDataException("Run metadata has an invalid kind.");
        try { DockerCommand.ValidateLocalEndpoint(metadata.Endpoint); }
        catch (InvalidOperationException ex) { throw new InvalidDataException("Run metadata has an invalid endpoint.", ex); }
        var services = metadata.Services;
        if (services is null || services.Length is 0 or > 64 ||
            services.Any(service => !DockerCommand.IsValidServiceName(service)) ||
            services.Distinct(StringComparer.Ordinal).Count() != services.Length)
            throw new InvalidDataException("Run metadata has invalid services.");
        var images = metadata.OwnedImages;
        if (images is null || images.Length > 16 ||
            images.Any(image => !DockerCommand.IsValidImageReference(image)) ||
            images.Distinct(StringComparer.Ordinal).Count() != images.Length)
            throw new InvalidDataException("Run metadata has invalid images.");
        if (string.Equals(metadata.Kind, TeachingKind, StringComparison.Ordinal))
        {
            var expectedImage = $"wuwascope-teaching:{expectedId}";
            if (images.Length != 1 || !string.Equals(images[0], expectedImage, StringComparison.Ordinal))
                throw new InvalidDataException("Teaching run metadata must own only its run image.");
        }
        else if (images.Length != 0)
        {
            throw new InvalidDataException("Only teaching runs may own images.");
        }
        return metadata;
    }
}

/// <summary>Owns one run-scoped Compose project, its state folder, lock and Docker lifecycle.</summary>
internal sealed class ComposeRun : IDisposable
{
    private readonly RunLock _lock;
    private readonly string _kind;
    private readonly string _directory;
    private readonly string _composeFile;
    private readonly string _metadataFile;
    private RunMetadata? _metadata;

    public string Id { get; }
    public bool NeedsCleanup { get; private set; }

    public ComposeRun(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || kind.Length > 100 || kind.Any(char.IsControl))
            throw new ArgumentException("Invalid run kind.", nameof(kind));
        _kind = kind;
        Id = $"wuwa-{Guid.NewGuid():N}";
        _directory = RunPaths.DirectoryFor(Id);
        _composeFile = RunPaths.ComposePath(Id);
        _metadataFile = RunPaths.MetadataPath(Id);
        _lock = RunLock.Acquire(Id);
    }

    public async Task PrepareAsync(string endpoint, string[] services, string composeJson, string[] ownedImages, CancellationToken token)
    {
        if (_metadata is not null) throw new InvalidOperationException("This run has already been prepared.");
        DockerCommand.ValidateLocalEndpoint(endpoint);
        var metadata = RunMetadata.Validate(new RunMetadata(
            Id, Id, _kind, endpoint, services.ToArray(), ownedImages.ToArray(), DateTimeOffset.UtcNow), Id);
        await RunPaths.WriteAtomicAsync(_metadataFile, JsonSerializer.Serialize(metadata), token);
        _metadata = metadata;
        NeedsCleanup = true;
        await RunPaths.WriteAtomicAsync(_composeFile, composeJson, token);
    }

    public Task BuildServiceAsync(string service, CancellationToken token) =>
        ComposeAsync(token, "build", RequireService(service));

    public Task StartProjectAsync(CancellationToken token) =>
        ComposeAsync(token, "up", "-d", "--no-build", "--pull", "never");

    public Task SetServiceRunningAsync(string service, bool running, CancellationToken token) =>
        ComposeAsync(token, running ? "start" : "kill", RequireService(service));

    public Task<string> ExecAsync(string service, CancellationToken token, params string[] command)
    {
        var metadata = _metadata ?? throw new InvalidOperationException("Deploy the run before executing a container command.");
        return DockerCommand.ComposeExecAsync(metadata.Endpoint, Id, _composeFile, RequireService(service), token, command);
    }

    public Task<string> ExecWithInputAsync(string service, string input, CancellationToken token, params string[] command)
    {
        ArgumentNullException.ThrowIfNull(input);
        var metadata = _metadata ?? throw new InvalidOperationException("Deploy the run before executing a container command.");
        return DockerCommand.ComposeExecWithInputAsync(metadata.Endpoint, Id, _composeFile, RequireService(service), token, input, command);
    }

    public static Task PullIfMissingAsync(string endpoint, string image, IProgress<string> progress, CancellationToken token) =>
        DockerCommand.PullIfMissingAsync(endpoint, image, progress, token);

    public async Task<int> GetPublishedPortAsync(string service, int containerPort, CancellationToken token)
    {
        if (containerPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(containerPort));
        var binding = await ComposeAsync(token, "port", RequireService(service),
            containerPort.ToString(CultureInfo.InvariantCulture));
        var lines = binding.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        const string prefix = "127.0.0.1:";
        if (lines.Length != 1 || !lines[0].StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(lines[0][prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            throw new InvalidOperationException("No local service port was published.");
        return port;
    }

    public Task<IReadOnlyDictionary<string, string>> ReadContainerStatesAsync(CancellationToken token)
    {
        var metadata = _metadata ?? throw new InvalidOperationException("Deploy the run before reading container states.");
        return DockerProject.InspectContainersAsync(metadata.Endpoint, Id, metadata.Services, token);
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        if (!NeedsCleanup) return;
        var metadata = _metadata ?? throw new InvalidOperationException("Run state is incomplete; use run recovery.");
        await DockerProject.CleanupAsync(metadata, token);
        DeleteState(Id);
        _metadata = null;
        NeedsCleanup = false;
    }

    private string RequireService(string service)
    {
        var metadata = _metadata ?? throw new InvalidOperationException("Deploy the run before changing containers.");
        if (!metadata.Services.Contains(service, StringComparer.Ordinal))
            throw new ArgumentException("Unknown service for this run.", nameof(service));
        return service;
    }

    private Task<string> ComposeAsync(CancellationToken token, params string[] args)
    {
        var metadata = _metadata ?? throw new InvalidOperationException("Deploy the run before changing containers.");
        if (!File.Exists(_composeFile)) throw new InvalidOperationException("This run's Compose file is missing.");
        return DockerCommand.RunAsync(token, metadata.Endpoint,
            ["compose", "-p", Id, "-f", _composeFile, .. args]);
    }

    internal static async Task<RunMetadata> ReadMetadataAsync(string id, CancellationToken token)
    {
        RunPaths.ValidateId(id);
        if (RunPaths.IsReparsePoint(id))
            throw new InvalidDataException($"Run state for {id} is a reparse point.");
        var path = RunPaths.MetadataPath(id);
        if (!File.Exists(path)) throw new InvalidOperationException($"Run {id} has no saved metadata.");
        var json = await File.ReadAllTextAsync(path, token);
        RunMetadata? metadata;
        try { metadata = JsonSerializer.Deserialize<RunMetadata>(json); }
        catch (JsonException ex) { throw new InvalidDataException("Run metadata is not valid JSON.", ex); }
        return RunMetadata.Validate(metadata, id);
    }

    internal static void DeleteState(string id)
    {
        var directory = RunPaths.DirectoryFor(id);
        var compose = RunPaths.ComposePath(id);
        var metadata = RunPaths.MetadataPath(id);
        if (File.Exists(compose)) File.Delete(compose);
        if (File.Exists(metadata)) File.Delete(metadata);
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    public void Dispose() => _lock.Dispose();
}
