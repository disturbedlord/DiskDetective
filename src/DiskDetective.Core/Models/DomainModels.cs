using DiskDetective.Core.Enums;

namespace DiskDetective.Core.Models;

public static class DriveHealthPolicy
{
    public const long CriticalFreeBytes = 10L * 1024 * 1024 * 1024; // 10 GiB
    public const double CriticalUsedPercent = 90.0;
    public const long LowFreeBytes = 25L * 1024 * 1024 * 1024;      // 25 GiB
    public const double LowUsedPercent = 80.0;

    public static DriveHealth Evaluate(long totalBytes, long freeBytes)
    {
        if (totalBytes <= 0)
        {
            return DriveHealth.Healthy;
        }

        var usedPercent = (double)Math.Max(0, totalBytes - freeBytes) / totalBytes * 100.0;
        if (freeBytes < CriticalFreeBytes || usedPercent >= CriticalUsedPercent)
        {
            return DriveHealth.Critical;
        }

        if (freeBytes < LowFreeBytes || usedPercent >= LowUsedPercent)
        {
            return DriveHealth.Low;
        }

        return DriveHealth.Healthy;
    }
}

public sealed record DriveSnapshot(
    string RootPath,
    string VolumeLabel,
    string FileSystem,
    DriveType DriveType,
    DriveMediaType MediaType,
    long TotalBytes,
    long FreeBytes,
    bool IsReady,
    DateTimeOffset? LastScannedAt,
    long? LatestCompletedScanId)
{
    public long UsedBytes => IsReady ? Math.Max(0, TotalBytes - FreeBytes) : 0;
    public double UsedPercent => !IsReady || TotalBytes <= 0
        ? 0
        : Math.Clamp((double)UsedBytes / TotalBytes * 100.0, 0, 100);
    public DriveHealth Health => IsReady ? DriveHealthPolicy.Evaluate(TotalBytes, FreeBytes) : DriveHealth.Healthy;
}

public sealed record ScanOptions(
    string RootPath,
    IReadOnlyList<string> ExcludedPaths,
    long LargeFileThresholdBytes,
    int MaxDegreeOfParallelism,
    HardLinkMode HardLinkMode,
    string? WindowsDirectory,
    int MaxDepth = 512,
    bool SkipCompressionQueries = false);

public sealed record ScanProgress(
    long ScanId,
    ScanStatus Status,
    long FilesScanned,
    long DirectoriesScanned,
    long LogicalBytes,
    long AllocatedBytes,
    long ErrorCount,
    long SkippedCount,
    string? CurrentPath,
    TimeSpan Elapsed,
    double FilesPerSecond,
    double DirectoriesPerSecond);

public sealed record CategoryUsage(
    StorageCategory Category,
    long FileCount,
    long LogicalBytes,
    long AllocatedBytes);

public sealed record ExtensionUsage(
    string Extension,
    long FileCount,
    long LogicalBytes,
    long AllocatedBytes);

public sealed record ScanResult(
    long Files,
    long Directories,
    long LogicalBytes,
    long AllocatedBytes,
    long Errors,
    long Skipped,
    TimeSpan Elapsed,
    IReadOnlyList<CategoryUsage> Categories,
    IReadOnlyList<ExtensionUsage> Extensions);

public sealed record ScanSessionInfo(
    long Id,
    long DriveId,
    string DriveLetter,
    string RootPath,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    ScanStatus Status,
    long TotalFiles,
    long TotalDirectories,
    long TotalBytesScanned,
    long TotalAllocatedBytes,
    long ErrorCount,
    long SkippedCount,
    long? DurationMs,
    double? FilesPerSecond,
    double? DirectoriesPerSecond,
    long? DriveTotalBytes,
    long? DriveFreeBytes,
    long LargeFileThresholdBytes,
    bool HasDetails,
    string? OptionsJson,
    string? ErrorMessage)
{
    public TimeSpan? Duration => DurationMs.HasValue ? TimeSpan.FromMilliseconds(DurationMs.Value) : null;
}

public readonly record struct ScanEntryRecord(
    long EntryId,
    long? ParentEntryId,
    string FullPath,
    string Name,
    string? Extension,
    bool IsDirectory,
    long LogicalSize,
    long AllocatedSize,
    AllocatedSizeSource AllocatedSource,
    long FileCount,
    long SubdirectoryCount,
    long DirectFileCount,
    long DirectFileBytes,
    DateTime? CreatedUtc,
    DateTime? ModifiedUtc,
    FileAttributes Attributes,
    EntryFlags Flags);

public sealed record ScanIssue(
    string Path,
    ScanIssueKind Kind,
    string Message,
    DateTimeOffset? OccurredAt = null);

public sealed record EntryView(
    long ScanSessionId,
    long EntryId,
    long? ParentEntryId,
    string FullPath,
    string Name,
    string? Extension,
    bool IsDirectory,
    long LogicalSize,
    long AllocatedSize,
    AllocatedSizeSource AllocatedSource,
    long FileCount,
    long SubdirectoryCount,
    long DirectFileCount,
    long DirectFileBytes,
    DateTime? CreatedUtc,
    DateTime? ModifiedUtc,
    FileAttributes Attributes,
    EntryFlags Flags);

public sealed record BreadcrumbItem(long EntryId, string Name);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    long TotalCount,
    int Page,
    int PageSize)
{
    public int TotalPages => PageSize <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling((double)TotalCount / PageSize));
}

public sealed record ListedFileStats(long Count, long LogicalBytes, long AllocatedBytes);

public sealed record RebuildableArtifactMatch(
    EntryView Entry,
    ArtifactOrigin Origin,
    string Ecosystem,
    string BadgeLabel,
    string RegenerationHint,
    bool RequiresSpecialTool,
    string? SuggestedCommand = null,
    bool IsStaleBuild = false,
    int? DaysSinceModified = null);

public sealed record SearchEntriesQuery(
    long ScanId,
    string? SearchText = null,
    string? Extension = null,
    long MinBytes = 0,
    long? MaxBytes = null,
    DateTime? ModifiedBeforeUtc = null,
    DateTime? ModifiedAfterUtc = null,
    bool? IsDirectory = false,
    EntrySortField SortBy = EntrySortField.AllocatedSize,
    bool Descending = true,
    int Page = 1,
    int PageSize = 100);

public readonly record struct FileIdentity(uint VolumeSerial, ulong FileIndex);

public sealed class AppSettings
{
    public string Theme { get; set; } = "Light";
    public List<string> ExcludedPaths { get; set; } = new();
    public long LargeFileThresholdBytes { get; set; } = 1024L * 1024L; // 1 MiB
    public int ScanParallelism { get; set; } = 0; // Auto
    public HardLinkMode HardLinkMode { get; set; } = HardLinkMode.WindowsDirectoryOnly;
    public int DetailedScansToKeepPerDrive { get; set; } = 1;

    // Phase 6: Continuous Growth Monitoring & Alerts
    public List<string> MonitoredDrives { get; set; } = new();
    public int SnapshotIntervalMinutes { get; set; } = 15;
    public double LowSpaceThresholdGb { get; set; } = 10.0;
    public double HighUsageThresholdPercent { get; set; } = 90.0;
    public double HourlyGrowthAlertGb { get; set; } = 5.0;
    public double RapidDirectoryGrowthAlertMb { get; set; } = 500.0;
    public int MonitoringRetentionDays { get; set; } = 14;
    public bool AutoStartMonitoring { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool LaunchOnWindowsStartup { get; set; }
    public bool SkipCompressionQueriesOnHdd { get; set; } = true;
    public bool HideSelfFromMonitoring { get; set; } = true;
    public int TrayGrowthWindowHours { get; set; } = 24;

    // AI Folder Advisor (opt-in, metadata-only, anonymized)
    public AiProviderKind AiProvider { get; set; } = AiProviderKind.CopyPromptOnly;
    public string OllamaEndpoint { get; set; } = "http://localhost:11434";
    public string AiModel { get; set; } = "llama3.2";
    public string AiApiKey { get; set; } = string.Empty;

    public AppSettings Clone() => new()
    {
        Theme = Theme,
        ExcludedPaths = new List<string>(ExcludedPaths),
        LargeFileThresholdBytes = LargeFileThresholdBytes,
        ScanParallelism = ScanParallelism,
        HardLinkMode = HardLinkMode,
        DetailedScansToKeepPerDrive = DetailedScansToKeepPerDrive,
        MonitoredDrives = new List<string>(MonitoredDrives),
        SnapshotIntervalMinutes = SnapshotIntervalMinutes,
        LowSpaceThresholdGb = LowSpaceThresholdGb,
        HighUsageThresholdPercent = HighUsageThresholdPercent,
        HourlyGrowthAlertGb = HourlyGrowthAlertGb,
        RapidDirectoryGrowthAlertMb = RapidDirectoryGrowthAlertMb,
        MonitoringRetentionDays = MonitoringRetentionDays,
        AutoStartMonitoring = AutoStartMonitoring,
        MinimizeToTray = MinimizeToTray,
        LaunchOnWindowsStartup = LaunchOnWindowsStartup,
        SkipCompressionQueriesOnHdd = SkipCompressionQueriesOnHdd,
        HideSelfFromMonitoring = HideSelfFromMonitoring,
        TrayGrowthWindowHours = TrayGrowthWindowHours,
        AiProvider = AiProvider,
        OllamaEndpoint = OllamaEndpoint,
        AiModel = AiModel,
        AiApiKey = AiApiKey
    };
}
