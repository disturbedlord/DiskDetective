using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Core.Interfaces;

public interface IDriveDiscoveryService
{
    Task<IReadOnlyList<DriveSnapshot>> GetDrivesAsync(CancellationToken ct = default);
}

public interface IScanSink
{
    void WriteEntry(in ScanEntryRecord record);
    void WriteIssue(ScanIssue issue);
}

public interface IScanWriter : IScanSink, IAsyncDisposable
{
    Task CompleteAsync();
    void Abort();
}

public interface IDiskScanner
{
    ScanResult Scan(
        long scanId,
        ScanOptions options,
        IScanSink sink,
        IProgress<ScanProgress>? progress,
        PauseToken pause,
        CancellationToken ct);
}

public interface IFileAllocationInfo
{
    long GetClusterSize(string rootPath);
    bool TryGetCompressedSize(string path, out long size);
    bool TryGetFileIdentity(string path, out FileIdentity id, out int linkCount);
}

public interface IScanCoordinator
{
    IReadOnlyList<ScanProgress> ActiveScans { get; }

    event EventHandler<ScanProgress>? ProgressChanged;
    event EventHandler<ScanSessionInfo>? ScanFinished;

    Task<ScanSessionInfo> StartScanAsync(string rootPath, CancellationToken ct = default);
    void Pause(long scanId);
    void Resume(long scanId);
    void Cancel(long scanId);
    Task CancelAllAsync(TimeSpan timeout);
}

public interface IScanRepository
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<long> UpsertDriveAsync(DriveSnapshot drive, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, (DateTimeOffset? LastScannedAt, long? LatestCompletedScanId)>> GetDriveScanMetadataAsync(CancellationToken ct = default);
    Task<ScanSessionInfo> CreateSessionAsync(long driveId, DriveSnapshot drive, ScanOptions options, string optionsJson, CancellationToken ct = default);
    Task UpdateSessionStatusAsync(long scanId, ScanStatus status, CancellationToken ct = default);
    IScanWriter CreateWriter(long scanId, CancellationToken ct = default);
    Task CompleteSessionAsync(long scanId, ScanStatus status, ScanResult? result, string? errorMessage, bool hasDetails, CancellationToken ct = default);
    Task DeleteSessionEntriesAsync(long scanId, CancellationToken ct = default);
    Task PruneDetailedScansAsync(long driveId, int keep, CancellationToken ct = default);
    Task<int> PruneDeletedPathsAsync(long scanSessionId, IReadOnlyList<string> deletedPaths, CancellationToken ct = default);
    Task<int> ReconcileMissingEntriesAsync(long scanSessionId, IReadOnlyList<string>? extraPathsToCheck = null, CancellationToken ct = default);
}

public interface IStorageStatisticsService
{
    Task<ScanSessionInfo?> GetLatestCompletedScanAsync(string rootPath, CancellationToken ct = default);
    Task<IReadOnlyList<ScanSessionInfo>> GetRecentCompletedScansAsync(string rootPath, int count, CancellationToken ct = default);
    Task<IReadOnlyList<CategoryUsage>> GetCategoryUsageAsync(long scanId, CancellationToken ct = default);
    Task<IReadOnlyList<ExtensionUsage>> GetExtensionUsageAsync(long scanId, int top = 25, CancellationToken ct = default);
    Task<EntryView?> GetRootEntryAsync(long scanId, CancellationToken ct = default);
    Task<EntryView?> GetEntryAsync(long scanId, long entryId, CancellationToken ct = default);
    Task<PagedResult<EntryView>> GetChildrenAsync(long scanId, long parentEntryId, EntrySortField sort, bool descending, int page, int pageSize, CancellationToken ct = default);
    Task<PagedResult<EntryView>> GetLargestFilesAsync(long scanId, string? extension, long minBytes, int page, int pageSize, CancellationToken ct = default);
    Task<IReadOnlyList<EntryView>> GetHotspotFoldersAsync(long scanId, int top = 10, CancellationToken ct = default);
    Task<IReadOnlyList<BreadcrumbItem>> GetBreadcrumbAsync(long scanId, long entryId, CancellationToken ct = default);
    Task<ListedFileStats> GetListedFileStatsAsync(long scanId, long parentEntryId, CancellationToken ct = default);
    Task<IReadOnlyList<RebuildableArtifactMatch>> GetRebuildableArtifactsAsync(long scanId, long minAllocatedBytes = 10L * 1024 * 1024, int maxResults = 250, CancellationToken ct = default);
    Task<PagedResult<EntryView>> SearchEntriesAsync(SearchEntriesQuery query, CancellationToken ct = default);
    Task<DriveGrowthReport> GetFolderGrowthAsync(string rootPath, long minDeltaBytes = 25L * 1024 * 1024, int maxResults = 200, CancellationToken ct = default);
    Task<long?> FindEntryIdByPathAsync(long scanId, string fullPath, CancellationToken ct = default);
}

public interface IScanHistoryService
{
    Task<PagedResult<ScanSessionInfo>> GetSessionsAsync(int page, int pageSize, CancellationToken ct = default);
    Task<PagedResult<ScanIssue>> GetIssuesAsync(long scanId, int page, int pageSize, CancellationToken ct = default);
    Task DeleteSessionAsync(long scanId, CancellationToken ct = default);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    event EventHandler? Changed;
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
}

public interface IDatabaseMaintenance
{
    string DatabasePath { get; }
    long GetDatabaseSizeBytes();
    Task CompactAsync(CancellationToken ct = default);
}
