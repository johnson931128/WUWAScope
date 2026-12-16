namespace WUWAScope.Docker;

public static class RunRecovery
{
    public static IReadOnlyList<string> ListInterrupted()
    {
        if (!Directory.Exists(RunPaths.Root)) return [];
        var ids = new List<string>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(RunPaths.Root))
            {
                var name = Path.GetFileName(directory);
                if (!RunPaths.IsValidId(name)) continue;
                var id = name!;
                if (RunPaths.IsReparsePoint(id)) continue;
                if (!File.Exists(RunPaths.MetadataPath(id))) continue;
                if (RunLock.IsAvailable(id)) ids.Add(id);
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    public static async Task<IReadOnlyDictionary<string, string>> InspectAsync(string id, CancellationToken token)
    {
        RunPaths.ValidateId(id);
        using var held = RunLock.Acquire(id);
        var metadata = await ComposeRun.ReadMetadataAsync(id, token);
        return await DockerProject.InspectContainersAsync(metadata.Endpoint, id, metadata.Services, token);
    }

    public static async Task CleanupAsync(string id, CancellationToken token)
    {
        RunPaths.ValidateId(id);
        using var held = RunLock.Acquire(id);
        var metadata = await ComposeRun.ReadMetadataAsync(id, token);
        await DockerProject.CleanupAsync(metadata, token);
        ComposeRun.DeleteState(id);
    }
}
