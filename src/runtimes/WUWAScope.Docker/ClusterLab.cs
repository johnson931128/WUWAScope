namespace WUWAScope.Docker;

public sealed record LabNode(string Service, string Container, string? Role, string? Detail, string? Error);

public interface IClusterLab : IDisposable
{
    string Id { get; }
    string Title { get; }
    string Instructions { get; }
    string Image { get; }
    bool NeedsCleanup { get; }
    IReadOnlyList<string> Services { get; }
    Task DeployAsync(IProgress<string> progress, CancellationToken token);
    Task<LabNode[]> ObserveAsync(CancellationToken token);
    bool CanStop(string service);
    Task StopAsync(string service, CancellationToken token);
    Task RestartAsync(string service, CancellationToken token);
    Task<string> WriteAsync(string value, CancellationToken token);
    Task<string> ReadAsync(string service, CancellationToken token);
    Task CleanupAsync(CancellationToken token);
}
