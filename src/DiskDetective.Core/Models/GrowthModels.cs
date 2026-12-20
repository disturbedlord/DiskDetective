namespace DiskDetective.Core.Models;

public sealed record FolderSnapshotEntry(
    string FullPath,
    string Name,
    long AllocatedSize,
    long LogicalSize,
    long FileCount,
    DateTime? ModifiedUtc);

public sealed record FolderGrowthItem(
    string FullPath,
    string Name,
    long PreviousBytes,
    long CurrentBytes,
    long DeltaBytes,
    double? DeltaPercent,
    long PreviousFileCount,
    long CurrentFileCount,
    DateTime? ModifiedUtc,
    bool IsNew,
    bool IsRemoved,
    RebuildableArtifactMatch? Artifact);

public sealed record DriveGrowthReport(
    string DriveRoot,
    ScanSessionInfo? LatestScan,
    ScanSessionInfo? PreviousScan,
    bool HasComparison,
    long NetDeltaBytes,
    double? NetDeltaPercent,
    long TotalTrackedGrowthBytes,
    long TotalTrackedShrinkBytes,
    int SnapshotFolderCountLatest,
    int SnapshotFolderCountPrevious,
    IReadOnlyList<FolderGrowthItem> GrowingFolders,
    IReadOnlyList<FolderGrowthItem> ShrinkingFolders);
