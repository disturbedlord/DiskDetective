namespace DiskDetective.Core.Models;

public enum DiskChangeType
{
    Created = 0,
    Modified = 1,
    Deleted = 2,
    Renamed = 3
}

public enum MonitoringState
{
    Stopped = 0,
    Running = 1,
    Paused = 2
}

public enum MonitoringEngineKind
{
    FileSystemWatcherAndSnapshots = 0,
    UsnJournalAndWatcher = 1
}

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum DiskAlertKind
{
    LowFreeSpace = 0,
    HighUsagePercent = 1,
    RapidHourlyGrowth = 2,
    RapidDirectoryGrowth = 3
}

public sealed record StorageSnapshotRecord(
    long Id,
    string DriveRoot,
    DateTimeOffset Timestamp,
    long TotalBytes,
    long UsedBytes,
    long FreeBytes)
{
    public double UsedPercent => TotalBytes <= 0
        ? 0
        : Math.Clamp((double)UsedBytes / TotalBytes * 100.0, 0, 100);
}

public sealed record FileChangeRecord(
    long Id,
    string DriveRoot,
    string FullPath,
    string DirectoryPath,
    string? Extension,
    DiskChangeType ChangeType,
    DateTimeOffset Timestamp,
    long? PreviousSize,
    long? CurrentSize,
    long SizeDelta,
    string Source);

public sealed record FolderGrowthStat(
    string DirectoryPath,
    string Name,
    long NetBytesAdded,
    long GrossBytesWritten,
    int EventCount,
    DateTimeOffset LastActivityUtc);

public sealed record ExtensionGrowthStat(
    string Extension,
    long NetBytesAdded,
    int EventCount);

public sealed record DiskAlertRecord(
    long Id,
    string DriveRoot,
    DiskAlertKind Kind,
    AlertSeverity Severity,
    string Title,
    string Message,
    string? TargetPath,
    DateTimeOffset CreatedAt,
    bool IsAcknowledged);

public sealed record MonitoringStatusSnapshot(
    MonitoringState State,
    MonitoringEngineKind Engine,
    IReadOnlyList<string> MonitoredDrives,
    bool UsnJournalActive,
    string? UsnLimitationNote,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastSnapshotAt,
    long EventsCapturedSession,
    int UnacknowledgedAlerts);

public sealed record GrowthRateSummary(
    string DriveRoot,
    long? GrowthLastHourBytes,
    long? GrowthLast24HoursBytes,
    int SnapshotCount,
    StorageSnapshotRecord? LatestSnapshot);
