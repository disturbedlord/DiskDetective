namespace DiskDetective.Core.Models;

public enum ApplicationKind
{
    InstalledApp = 0,
    DevEnvironment = 1,
    Browser = 2,
    AiAndRuntime = 3
}

public sealed record InstalledAppRegistration(
    string DisplayName,
    string? Publisher,
    string? DisplayVersion,
    string? InstallLocation,
    string? UninstallString);

public sealed record ApplicationStorageLocation(
    long? EntryId,
    string FullPath,
    string Role,
    long AllocatedBytes,
    long LogicalBytes,
    long FileCount,
    DateTime? ModifiedUtc,
    bool IsVirtualDisk,
    bool IsDirectory);

public sealed record ApplicationStorageProfile(
    string ApplicationName,
    ApplicationKind Kind,
    string? Publisher,
    string? Version,
    long TotalAllocatedBytes,
    long TotalLogicalBytes,
    long TotalFileCount,
    DateTime? LastModifiedUtc,
    bool HasVirtualDisk,
    string CleanupPossibility,
    string RecommendedCleanupMethod,
    string? SuggestedCommand,
    string? VirtualDiskGuidance,
    IReadOnlyList<ApplicationStorageLocation> Locations);

public sealed record ApplicationStorageSummary(
    long ScanSessionId,
    int TotalApps,
    int DevEnvironmentCount,
    long TotalAppBytes,
    long DevEnvironmentBytes,
    long VirtualDiskBytes,
    DateTime? AnalyzedAtUtc);
