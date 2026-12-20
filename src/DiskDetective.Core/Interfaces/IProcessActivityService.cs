using DiskDetective.Core.Models;

namespace DiskDetective.Core.Interfaces;

public interface IProcessActivityService
{
    ProcessTracingStatus Status { get; }

    event EventHandler<ProcessTracingStatus>? StatusChanged;
    event EventHandler? ActivityUpdated;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    void ResetSession();

    IReadOnlyList<ProcessActivitySummary> GetLiveProcessActivity(int limit = 100);
    Task<IReadOnlyList<ProcessActivityHistoryRow>> GetPersistedHistoryAsync(int limit = 200, CancellationToken ct = default);
    Task<int> PruneHistoryAsync(int retentionDays, CancellationToken ct = default);
}
