namespace DiskDetective.Core.Models;

public enum ProcessTracingState
{
    Stopped = 0,
    Running = 1
}

public enum ProcessTracingMode
{
    ProcessIoCounters = 0,
    EtwKernelFileIo = 1
}

public enum AttributionConfidence
{
    Low = 0,
    Medium = 1,
    High = 2
}

public sealed record ProcessActivitySummary(
    int ProcessId,
    string ProcessName,
    string? ExecutablePath,
    long BytesWritten,
    long WriteOperations,
    int FilesWrittenCount,
    string? PrimaryLocation,
    IReadOnlyList<string> AssociatedDirectories,
    IReadOnlyList<string> RecentFiles,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    TimeSpan MonitoringWindow,
    AttributionConfidence Confidence,
    string AttributionSource);

public sealed record ProcessActivityHistoryRow(
    long Id,
    int ProcessId,
    string ProcessName,
    string? ExecutablePath,
    long BytesWritten,
    long WriteOperations,
    string? PrimaryLocation,
    DateTimeOffset Timestamp,
    AttributionConfidence Confidence,
    string Source);

public sealed record ProcessTracingStatus(
    ProcessTracingState State,
    ProcessTracingMode Mode,
    bool IsElevated,
    bool EtwActive,
    string LimitationNote,
    DateTimeOffset? StartedAt,
    int ActiveProcessCount,
    long TotalBytesWrittenSession);
