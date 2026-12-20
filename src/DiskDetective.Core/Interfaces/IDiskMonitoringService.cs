using DiskDetective.Core.Models;

namespace DiskDetective.Core.Interfaces;

public interface IDiskMonitoringService
{
    MonitoringStatusSnapshot Status { get; }

    event EventHandler<MonitoringStatusSnapshot>? StatusChanged;
    event EventHandler<DiskAlertRecord>? AlertRaised;
    event EventHandler<int>? ChangesPersisted;

    Task StartAsync(IReadOnlyList<string>? pathsToWatch = null, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    void Pause();
    void Resume();

    Task<StorageSnapshotRecord?> CaptureSnapshotNowAsync(string driveRoot, CancellationToken ct = default);
    Task<IReadOnlyList<StorageSnapshotRecord>> GetTimelineAsync(string driveRoot, TimeSpan window, CancellationToken ct = default);
    Task<GrowthRateSummary> GetGrowthRateAsync(string driveRoot, CancellationToken ct = default);
    Task<IReadOnlyList<FileChangeRecord>> GetRecentChangesAsync(string? driveRoot, int limit = 200, long minSizeBytes = 0, CancellationToken ct = default);
    Task<IReadOnlyList<FolderGrowthStat>> GetTopGrowingFoldersAsync(string? driveRoot, TimeSpan window, int limit = 25, CancellationToken ct = default);
    Task<IReadOnlyList<ExtensionGrowthStat>> GetTopGrowingExtensionsAsync(string? driveRoot, TimeSpan window, int limit = 15, CancellationToken ct = default);
    Task<IReadOnlyList<DiskAlertRecord>> GetAlertsAsync(bool unacknowledgedOnly = false, int limit = 100, CancellationToken ct = default);
    Task AcknowledgeAlertAsync(long alertId, CancellationToken ct = default);
    Task AcknowledgeAllAlertsAsync(CancellationToken ct = default);
    Task<int> PruneExpiredDataAsync(int retentionDays, CancellationToken ct = default);
}
