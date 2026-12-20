using DiskDetective.Core.Enums;

namespace DiskDetective.Core.Models;

public sealed record CleanupRequestItem(
    long? ScanSessionId,
    long? EntryId,
    string FullPath,
    string Name,
    bool IsDirectory,
    long ExpectedBytes,
    DeletabilityCategory CachedClassification,
    long FileCount = 1);

public sealed record CleanupPreviewItem(
    CleanupRequestItem Request,
    CleanupItemStatus Status,
    DeletabilityCategory LiveClassification,
    string Reason,
    string Consequences,
    string? BlockOrWarningMessage,
    long VerifiedBytes,
    bool RequiresReviewConfirmation);

public sealed record CleanupPreview(
    IReadOnlyList<CleanupPreviewItem> Items,
    long TotalEligibleBytes,
    int EligibleCount,
    int BlockedCount,
    int InUseCount,
    int MissingCount,
    bool HasReviewItems);

public sealed record CleanupProgress(
    int CompletedCount,
    int TotalCount,
    string CurrentPath,
    long BytesFreedSoFar,
    long FilesDeleted = 0,
    long TotalFiles = 0);

public sealed record CleanupItemOutcome(
    string FullPath,
    string Name,
    bool IsDirectory,
    long TargetBytes,
    long FreedBytes,
    DeletabilityCategory Classification,
    CleanupAction Action,
    CleanupItemStatus Status,
    string Message,
    DateTime ExecutedAtUtc);

public sealed record CleanupExecutionResult(
    string BatchId,
    CleanupAction Action,
    IReadOnlyList<CleanupItemOutcome> Outcomes,
    long TotalBytesFreed,
    int SucceededCount,
    int FailedOrBlockedCount);

public sealed record CleanupHistoryEntry(
    long Id,
    string BatchId,
    long? ScanSessionId,
    string FullPath,
    string Name,
    bool IsDirectory,
    long TargetBytes,
    long FreedBytes,
    DeletabilityCategory Classification,
    CleanupAction Action,
    CleanupItemStatus Status,
    string Message,
    DateTime ExecutedAtUtc);
