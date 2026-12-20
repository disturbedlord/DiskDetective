using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;

namespace DiskDetective.Core.Interfaces;

/// <summary>
/// In-process cleanup manager with live revalidation, Recycle Bin support,
/// explicit review confirmation, and SQLite audit history.
/// </summary>
public interface ICleanupService
{
    Task<CleanupPreview> PreviewAsync(IReadOnlyList<CleanupRequestItem> items, CancellationToken ct = default);

    Task<CleanupExecutionResult> ExecuteAsync(
        CleanupPreview preview,
        CleanupAction action,
        bool reviewConfirmed,
        IProgress<CleanupProgress>? progress = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<CleanupHistoryEntry>> GetHistoryAsync(int limit = 200, CancellationToken ct = default);

    Task<long> GetTotalReclaimedBytesAsync(CancellationToken ct = default);
}
