using System.Globalization;
using WUWAScope.Docker;

namespace WUWAScope.App.ViewModels;

public sealed record RunContainerState(string Service, string State);

/// <summary>
/// Lists locally discovered interrupted runs and inspects or cleans up only
/// the selected run. Nothing is changed automatically: inspection is read-only
/// and cleanup needs an explicit confirmation for one run ID.
/// </summary>
public sealed class InterruptedRunsViewModel
{
    private static readonly TimeSpan InspectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(120);

    private readonly Func<IReadOnlyList<string>> _listInterrupted;
    private readonly Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string>>> _inspect;
    private readonly Func<string, CancellationToken, Task> _cleanup;

    private IReadOnlyList<string> _runIds = [];
    private string? _selectedRunId;
    private string? _inspectedRunId;
    private IReadOnlyList<RunContainerState>? _containerStates;
    private DateTimeOffset? _inspectedAt;
    private string _notice = "";
    private bool _noticeIsError;
    private bool _confirmingCleanup;
    private bool _isInspecting;
    private bool _isCleaning;
    private CancellationTokenSource? _inspectCancellation;
    private CancellationTokenSource? _cleanupCancellation;
    private int _inspectVersion;
    private bool _closed;

    public InterruptedRunsViewModel() : this(
        RunRecovery.ListInterrupted,
        RunRecovery.InspectAsync,
        RunRecovery.CleanupAsync)
    {
    }

    public InterruptedRunsViewModel(
        Func<IReadOnlyList<string>> listInterrupted,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string>>> inspect,
        Func<string, CancellationToken, Task> cleanup)
    {
        _listInterrupted = listInterrupted;
        _inspect = inspect;
        _cleanup = cleanup;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<string> RunIds => _runIds;
    public string? SelectedRunId => _selectedRunId;
    public string? InspectedRunId => _inspectedRunId;
    public IReadOnlyList<RunContainerState>? ContainerStates => _containerStates;
    public DateTimeOffset? InspectedAt => _inspectedAt;
    public string Notice => _notice;
    public bool NoticeIsError => _noticeIsError;
    public bool IsConfirmingCleanup => _confirmingCleanup;
    public bool IsInspecting => _isInspecting;
    public bool IsCleaning => _isCleaning;
    public bool IsBusy => _isInspecting || _isCleaning;

    public void Refresh()
    {
        if (_isCleaning) return;
        try
        {
            var previous = _selectedRunId;
            _runIds = ReadRunIds();
            if (previous is not null && !_runIds.Contains(previous, StringComparer.Ordinal))
            {
                CancelInspection();
                _inspectVersion++;
                _isInspecting = false;
                _selectedRunId = null;
                ClearInspection();
                _confirmingCleanup = false;
                SetNotice($"Run {previous} is no longer listed as interrupted.", isError: false);
            }
        }
        catch (Exception ex)
        {
            SetNotice($"Could not list interrupted runs: {CleanError(ex)}", isError: true);
        }

        RaiseChanged();
    }

    public async Task SelectAsync(string? id)
    {
        if (_isCleaning) return;
        if (!string.Equals(_selectedRunId, id, StringComparison.Ordinal))
        {
            _confirmingCleanup = false;
            _notice = "";
            _noticeIsError = false;
        }

        CancelInspection();
        ClearInspection();
        _selectedRunId = string.IsNullOrWhiteSpace(id) ? null : id;
        var version = ++_inspectVersion;
        _isInspecting = false;
        if (_selectedRunId is not { } runId)
        {
            RaiseChanged();
            return;
        }

        using var cancellation = new CancellationTokenSource(InspectTimeout);
        _inspectCancellation = cancellation;
        _isInspecting = true;
        RaiseChanged();
        try
        {
            var states = await _inspect(runId, cancellation.Token);
            if (version != _inspectVersion || _closed) return;
            _containerStates = FormatStates(states);
            _inspectedRunId = runId;
            _inspectedAt = DateTimeOffset.UtcNow;
            _notice = "";
            _noticeIsError = false;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (version != _inspectVersion || _closed) return;
            SetNotice($"Inspection stopped for {runId}. Choose Inspect selected run to try again.", isError: false);
        }
        catch (Exception ex)
        {
            if (version != _inspectVersion || _closed) return;
            SetNotice($"Could not inspect {runId}: {CleanError(ex)}", isError: true);
        }
        finally
        {
            if (version == _inspectVersion)
            {
                _isInspecting = false;
                if (ReferenceEquals(_inspectCancellation, cancellation))
                {
                    _inspectCancellation = null;
                }
            }
        }

        if (version == _inspectVersion && !_closed)
        {
            RaiseChanged();
        }
    }

    public void RequestCleanup()
    {
        if (_isCleaning || _isInspecting || _selectedRunId is null) return;
        _confirmingCleanup = true;
        _notice = "";
        _noticeIsError = false;
        RaiseChanged();
    }

    public void CancelCleanupConfirmation()
    {
        if (!_confirmingCleanup || _isCleaning) return;
        _confirmingCleanup = false;
        RaiseChanged();
    }

    public async Task ConfirmCleanupAsync()
    {
        if (_isCleaning || _isInspecting || !_confirmingCleanup || _selectedRunId is not { } runId) return;
        _confirmingCleanup = false;
        _isCleaning = true;
        ClearInspection();
        SetNotice($"Cleaning up {runId}...", isError: false);
        using var cancellation = new CancellationTokenSource(CleanupTimeout);
        _cleanupCancellation = cancellation;
        RaiseChanged();

        var cleaned = false;
        try
        {
            await _cleanup(runId, cancellation.Token);
            cleaned = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closed)
            {
                SetNotice($"Cleanup stopped for {runId}. Some resources may remain. Refresh the list and inspect the run again.", isError: false);
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                SetNotice($"Could not clean up {runId}: {CleanError(ex)}", isError: true);
            }
        }
        finally
        {
            _isCleaning = false;
            if (ReferenceEquals(_cleanupCancellation, cancellation))
            {
                _cleanupCancellation = null;
            }
        }

        if (_closed) return;
        if (cleaned)
        {
            _runIds = _runIds.Where(id => !string.Equals(id, runId, StringComparison.Ordinal)).ToArray();
            if (string.Equals(_selectedRunId, runId, StringComparison.Ordinal))
            {
                _selectedRunId = null;
            }

            ClearInspection();
            var message = $"Cleaned up {runId}. Saved recordings were kept. Other runs were not touched.";
            try
            {
                _runIds = ReadRunIds();
                if (_runIds.Contains(runId, StringComparer.Ordinal))
                {
                    message = $"Cleanup reported completion for {runId}, but the run is still listed as interrupted. Refresh the list to check again.";
                }
            }
            catch (Exception ex)
            {
                message += $" Could not refresh the list: {CleanError(ex)}";
            }

            SetNotice(message, isError: _runIds.Contains(runId, StringComparer.Ordinal));
            RaiseChanged();
            return;
        }

        // A race with another window or a partial cleanup changes which runs remain.
        // Reload local IDs without starting any cleanup or inspection automatically.
        var notice = _notice;
        var isError = _noticeIsError;
        try
        {
            _runIds = ReadRunIds();
            if (_selectedRunId is not null && !_runIds.Contains(_selectedRunId, StringComparer.Ordinal))
            {
                _selectedRunId = null;
                ClearInspection();
                notice += " The run is no longer listed.";
            }
        }
        catch (Exception ex)
        {
            notice += $" Could not refresh the list: {CleanError(ex)}";
        }

        SetNotice(notice, isError);
        RaiseChanged();
    }

    public void CancelOperation()
    {
        if (_isInspecting)
        {
            _inspectCancellation?.Cancel();
        }

        if (_isCleaning)
        {
            _cleanupCancellation?.Cancel();
        }
    }

    public void CancelInspection()
    {
        var cancellation = _inspectCancellation;
        _inspectCancellation = null;
        cancellation?.Cancel();
    }

    /// <summary>Stops pending work when the window closes; it never requests cleanup.</summary>
    public void Close()
    {
        _closed = true;
        CancelInspection();
        _cleanupCancellation?.Cancel();
    }

    private IReadOnlyList<string> ReadRunIds() =>
        _listInterrupted()
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private void ClearInspection()
    {
        _containerStates = null;
        _inspectedRunId = null;
        _inspectedAt = null;
    }

    private void SetNotice(string message, bool isError)
    {
        _notice = message;
        _noticeIsError = isError;
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private static IReadOnlyList<RunContainerState> FormatStates(
        IReadOnlyDictionary<string, string> states) =>
        states
            .Select(pair => new RunContainerState(
                string.IsNullOrWhiteSpace(pair.Key) ? "unknown" : pair.Key.Trim(),
                string.IsNullOrWhiteSpace(pair.Value) ? "unknown" : pair.Value.Trim()))
            .OrderBy(row => ServiceOrder(row.Service))
            .ThenBy(row => row.Service, StringComparer.Ordinal)
            .ToArray();

    private static (int Group, int Number) ServiceOrder(string service)
    {
        if (service == "client") return (0, 0);
        if (service == "coordinator") return (1, 0);
        const string workerPrefix = "worker-";
        if (service.StartsWith(workerPrefix, StringComparison.Ordinal) &&
            int.TryParse(service[workerPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return (2, number);
        }

        return (3, 0);
    }

    private static string CleanError(Exception exception)
    {
        var message = exception.Message;
        if (string.IsNullOrWhiteSpace(message)) message = exception.GetType().Name;
        message = message.Trim().ReplaceLineEndings(" ");
        return message.Length <= 220 ? message : message[..217] + "...";
    }
}
