using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace WUWAScope.Docker;

internal sealed record CommandResult(int ExitCode, string Output, string Error);

internal static class DockerCommand
{
    private static readonly Regex ServiceName = new("^[a-z0-9][a-z0-9_.-]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly Regex ImageReference = new("^[A-Za-z0-9][A-Za-z0-9._/:@-]{0,199}$", RegexOptions.CultureInvariant);
    private static readonly Regex ResourceId = new("^[0-9a-f]{12,64}$", RegexOptions.CultureInvariant);

    public static void ValidateLocalEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 500 ||
            endpoint.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InvalidOperationException("Choose a local Docker context and unset DOCKER_HOST.");
        const string pipePrefix = "npipe:////./pipe/";
        const string unixPrefix = "unix:///";
        var local = false;
        if (endpoint.StartsWith(pipePrefix, StringComparison.Ordinal))
        {
            var name = endpoint[pipePrefix.Length..];
            local = name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
        }
        else if (endpoint.StartsWith(unixPrefix, StringComparison.Ordinal))
        {
            local = endpoint.Length > unixPrefix.Length;
        }
        if (!local)
            throw new InvalidOperationException("Choose a local Docker context and unset DOCKER_HOST.");
    }

    public static bool IsValidServiceName(string? value) => value is not null && ServiceName.IsMatch(value);
    public static bool IsValidImageReference(string? value) => value is not null && ImageReference.IsMatch(value);
    public static bool IsValidResourceId(string? value) => value is not null && ResourceId.IsMatch(value);

    public static async Task<string> RunAsync(CancellationToken token, string? endpoint, params string[] args)
    {
        var result = await RunResultAsync(token, endpoint, args);
        if (result.ExitCode != 0)
        {
            var error = result.Error.Trim();
            if (error.Length == 0) error = "Docker command failed.";
            throw new InvalidOperationException(error.Length > 450 ? error[^450..] : error);
        }
        return result.Output.Trim();
    }

    public static async Task<string> GetLocalEndpointAsync(CancellationToken token)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCKER_HOST")))
            throw new InvalidOperationException("Choose a local Docker context and unset DOCKER_HOST.");
        var endpoint = await RunAsync(token, null, "context", "inspect", "--format", "{{.Endpoints.docker.Host}}");
        ValidateLocalEndpoint(endpoint);
        if (await RunAsync(token, endpoint, "info", "--format", "{{.OSType}}") != "linux")
            throw new InvalidOperationException("Switch Docker Desktop to Linux containers.");
        return endpoint;
    }

    public static async Task<CommandResult> RunResultAsync(CancellationToken token, string? endpoint, params string[] args)
        => await RunResultAsync(token, endpoint, null, args);

    private static async Task<CommandResult> RunResultAsync(CancellationToken token, string? endpoint, string? standardInput, string[] args)
    {
        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Docker", "Docker", "resources", "bin", "docker.exe");
        var useDesktop = OperatingSystem.IsWindows() && File.Exists(desktop);
        var start = new ProcessStartInfo(useDesktop ? desktop : "docker")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null
        };
        start.StandardOutputEncoding = System.Text.Encoding.UTF8;
        start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        if (standardInput is not null)
            start.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (useDesktop)
        {
            var directory = Path.GetDirectoryName(desktop)!;
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            start.Environment["PATH"] = path.Length == 0 ? directory : directory + Path.PathSeparator + path;
        }
        if (endpoint is not null)
        {
            ValidateLocalEndpoint(endpoint);
            start.ArgumentList.Add("--host");
            start.ArgumentList.Add(endpoint);
        }
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Start Docker Desktop first.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw;
        }
        return new CommandResult(process.ExitCode, await stdout, await stderr);
    }

    public static async Task PullIfMissingAsync(string endpoint, string image, IProgress<string> progress, CancellationToken token)
    {
        var inspect = await RunResultAsync(token, endpoint, "image", "inspect", "--format", "{{.Id}}", image);
        if (inspect.ExitCode == 0) return;
        progress.Report($"Pulling {image}…");
        await RunAsync(token, endpoint, "pull", image);
    }

    public static async Task<string> ComposeExecAsync(string endpoint, string project, string composeFile,
        string service, CancellationToken token, params string[] command)
        => await ComposeExecCoreAsync(endpoint, project, composeFile, service, token, null, command);

    public static async Task<string> ComposeExecWithInputAsync(string endpoint, string project, string composeFile,
        string service, CancellationToken token, string? standardInput, params string[] command)
        => await ComposeExecCoreAsync(endpoint, project, composeFile, service, token, standardInput, command);

    private static async Task<string> ComposeExecCoreAsync(string endpoint, string project, string composeFile,
        string service, CancellationToken token, string? standardInput, string[] command)
    {
        if (command.Length == 0 || command.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A fixed container command is required.", nameof(command));
        var args = new List<string> { "compose", "-p", project, "-f", composeFile, "exec", "-T" };
        args.Add(service);
        args.AddRange(command);
        var result = await RunResultAsync(token, endpoint, standardInput, args.ToArray());
        if (result.ExitCode != 0)
            throw new InvalidOperationException(result.Error.Trim() is { Length: > 0 } error
                ? (error.Length > 450 ? error[^450..] : error) : "Docker command failed.");
        return result.Output;
    }
}

internal static class DockerProject
{
    public static async Task<IReadOnlyDictionary<string, string>> InspectContainersAsync(
        string endpoint, string projectId, IReadOnlyList<string> expectedServices, CancellationToken token)
    {
        RunPaths.ValidateId(projectId);
        var expected = expectedServices.ToHashSet(StringComparer.Ordinal);
        var states = expected.ToDictionary(service => service, _ => "unknown", StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var filter = $"label=com.docker.compose.project={projectId}";
        var output = await DockerCommand.RunAsync(token, endpoint, "ps", "-a", "--filter", filter,
            "--format", "{{.Label \"com.docker.compose.project\"}}\t{{.Label \"com.docker.compose.service\"}}\t{{.State}}");
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            var fields = line.Split('\t');
            if (fields.Length != 3 || fields[0].Trim().Length == 0 || fields[1].Trim().Length == 0 || fields[2].Trim().Length == 0)
                throw new InvalidDataException($"Incomplete container state for run {projectId}.");
            var project = fields[0].Trim();
            var service = fields[1].Trim();
            var state = fields[2].Trim();
            if (!string.Equals(project, projectId, StringComparison.Ordinal))
                throw new InvalidDataException($"Unexpected container project '{project}' for run {projectId}.");
            if (!expected.Contains(service))
                throw new InvalidDataException($"Unexpected service '{service}' in run {projectId}.");
            if (!seen.Add(service))
                throw new InvalidDataException($"Ambiguous container state for service '{service}' in run {projectId}.");
            states[service] = state;
        }
        return states;
    }

    public static async Task CleanupAsync(RunMetadata metadata, CancellationToken token)
    {
        var endpoint = metadata.Endpoint;
        var project = metadata.Project;
        var containers = await FindProjectResourcesAsync(endpoint, "container", project, token);
        if (containers.Count > 0)
        {
            var args = new List<string> { "rm", "-f", "-v" };
            args.AddRange(containers);
            await DockerCommand.RunAsync(token, endpoint, args.ToArray());
        }

        foreach (var network in await FindProjectResourcesAsync(endpoint, "network", project, token))
            await DockerCommand.RunAsync(token, endpoint, "network", "rm", network);

        foreach (var volume in await FindProjectVolumesAsync(endpoint, project, token))
            await DockerCommand.RunAsync(token, endpoint, "volume", "rm", volume);

        foreach (var image in metadata.OwnedImages)
        {
            if (await ImageExistsAsync(endpoint, image, token))
                await DockerCommand.RunAsync(token, endpoint, "image", "rm", image);
        }

        var remainingContainers = await FindProjectResourcesAsync(endpoint, "container", project, token);
        var remainingNetworks = await FindProjectResourcesAsync(endpoint, "network", project, token);
        var remainingVolumes = await FindProjectVolumesAsync(endpoint, project, token);
        var remainingImages = new List<string>();
        foreach (var image in metadata.OwnedImages)
        {
            if (await ImageExistsAsync(endpoint, image, token)) remainingImages.Add(image);
        }
        if (remainingContainers.Count > 0 || remainingNetworks.Count > 0 ||
            remainingVolumes.Count > 0 || remainingImages.Count > 0)
            throw new InvalidOperationException(
                $"Cleanup left containers [{string.Join(", ", remainingContainers)}], networks [{string.Join(", ", remainingNetworks)}], volumes [{string.Join(", ", remainingVolumes)}], images [{string.Join(", ", remainingImages)}].");
    }

    private static async Task<bool> ImageExistsAsync(string endpoint, string image, CancellationToken token)
    {
        var listed = await DockerCommand.RunAsync(token, endpoint,
            "image", "ls", "-q", "--filter", $"reference={image}");
        return listed.Length > 0;
    }

    private static async Task<List<string>> FindProjectResourcesAsync(
        string endpoint, string kind, string projectId, CancellationToken token)
    {
        var filter = $"label=com.docker.compose.project={projectId}";
        var output = kind == "container"
            ? await DockerCommand.RunAsync(token, endpoint, "ps", "-aq", "--filter", filter)
            : await DockerCommand.RunAsync(token, endpoint, "network", "ls", "-q", "--filter", filter);
        var result = new List<string>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var id = raw.Trim();
            if (!DockerCommand.IsValidResourceId(id))
                throw new InvalidDataException($"Unexpected {kind} identifier for run {projectId}.");
            var label = kind == "container"
                ? await DockerCommand.RunAsync(token, endpoint, "inspect", "--format",
                    "{{index .Config.Labels \"com.docker.compose.project\"}}", id)
                : await DockerCommand.RunAsync(token, endpoint, "network", "inspect", "--format",
                    "{{index .Labels \"com.docker.compose.project\"}}", id);
            if (string.Equals(label.Trim(), projectId, StringComparison.Ordinal))
                result.Add(id);
        }
        return result;
    }

    private static async Task<List<string>> FindProjectVolumesAsync(string endpoint, string projectId, CancellationToken token)
    {
        var filter = $"label=com.docker.compose.project={projectId}";
        var output = await DockerCommand.RunAsync(token, endpoint, "volume", "ls", "-q", "--filter", filter);
        var volumes = new List<string>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var volume = raw.Trim();
            if (volume.Length is 0 or > 255 ||
                volume.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')))
                throw new InvalidDataException($"Unexpected volume name for run {projectId}.");
            var label = await DockerCommand.RunAsync(token, endpoint, "volume", "inspect", "--format",
                "{{index .Labels \"com.docker.compose.project\"}}", volume);
            if (string.Equals(label.Trim(), projectId, StringComparison.Ordinal))
                volumes.Add(volume);
        }
        return volumes;
    }
}
