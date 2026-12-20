using Dapper;
using DiskDetective.Core.Classification;
using DiskDetective.Core.Cleanup;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.Windows;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Cleanup;

/// <summary>
/// Safety-first cleanup service implementing live path/classification/lock revalidation,
/// Recycle Bin support via <c>SHFileOperationW</c>, reparse-point-safe permanent deletion,
/// explicit review confirmation, and SQLite audit history persistence.
/// </summary>
public sealed class WindowsCleanupService : ICleanupService
{
    private const int MaxLockProbeFiles = 50;
    private static readonly TimeSpan MaxLockProbeDurationPerFolder = TimeSpan.FromMilliseconds(250);

    private readonly SqliteConnectionFactory _factory;
    private readonly ClassificationEngine _engine;
    private readonly IFileClassificationService _classificationService;
    private readonly IScanRepository _scanRepository;
    private readonly ILogger<WindowsCleanupService> _logger;

    public WindowsCleanupService(
        SqliteConnectionFactory factory,
        ClassificationEngine engine,
        IFileClassificationService classificationService,
        IScanRepository scanRepository,
        ILogger<WindowsCleanupService> logger)
    {
        _factory = factory;
        _engine = engine;
        _classificationService = classificationService;
        _scanRepository = scanRepository;
        _logger = logger;
    }

    public async Task<CleanupPreview> PreviewAsync(IReadOnlyList<CleanupRequestItem> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var activeRules = await _classificationService.GetRulesAsync(ct).ConfigureAwait(false);
        var nowUtc = DateTime.UtcNow;

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinct = new List<CleanupRequestItem>(items.Count);
        foreach (var item in items)
        {
            var norm = PathUtil.Normalize(item.FullPath);
            if (!string.IsNullOrEmpty(norm) && seenPaths.Add(norm))
            {
                distinct.Add(item with { FullPath = norm });
            }
        }

        var previewItems = await Task.Run(() =>
        {
            var list = new List<CleanupPreviewItem>(distinct.Count);
            foreach (var item in distinct)
            {
                ct.ThrowIfCancellationRequested();
                list.Add(EvaluateLiveItem(item, activeRules, nowUtc));
            }

            return list;
        }, ct).ConfigureAwait(false);

        var eligible = previewItems.Where(i => i.Status == CleanupItemStatus.Eligible).ToList();
        return new CleanupPreview(
            previewItems,
            TotalEligibleBytes: eligible.Sum(i => i.VerifiedBytes),
            EligibleCount: eligible.Count,
            BlockedCount: previewItems.Count(i => i.Status == CleanupItemStatus.Blocked),
            InUseCount: previewItems.Count(i => i.Status == CleanupItemStatus.InUse),
            MissingCount: previewItems.Count(i => i.Status == CleanupItemStatus.NotFound),
            HasReviewItems: eligible.Any(i => i.RequiresReviewConfirmation));
    }

    public async Task<CleanupExecutionResult> ExecuteAsync(
        CleanupPreview preview,
        CleanupAction action,
        bool reviewConfirmed,
        IProgress<CleanupProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.HasReviewItems && !reviewConfirmed)
        {
            throw new InvalidOperationException("Explicit user confirmation is required before deleting Review-category items.");
        }

        var batchId = Guid.NewGuid().ToString("N")[..12];
        var activeRules = await _classificationService.GetRulesAsync(ct).ConfigureAwait(false);
        var eligibleTargets = preview.Items.Where(i => i.Status == CleanupItemStatus.Eligible).ToList();
        var outcomes = new List<CleanupItemOutcome>(eligibleTargets.Count);
        long totalFreed = 0;
        var completed = 0;

        var totalFiles = eligibleTargets.Sum(t => Math.Max(1L, t.Request.FileCount));
        long filesDeleted = 0;
        long runningFreed = 0;
        long lastReportMs = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        void ReportLiveFile(string filePath, long fileBytes)
        {
            var deleted = Interlocked.Increment(ref filesDeleted);
            var freed = Interlocked.Add(ref runningFreed, fileBytes);
            var nowMs = sw.ElapsedMilliseconds;
            if (deleted % 25 == 0 || nowMs - Interlocked.Read(ref lastReportMs) >= 120)
            {
                Interlocked.Exchange(ref lastReportMs, nowMs);
                progress?.Report(new CleanupProgress(completed, eligibleTargets.Count, filePath, freed, deleted, Math.Max(totalFiles, deleted)));
            }
        }

        foreach (var previewItem in eligibleTargets)
        {
            ct.ThrowIfCancellationRequested();
            var req = previewItem.Request;
            var executedAt = DateTime.UtcNow;

            // Revalidate live IMMEDIATELY before touching the filesystem (prevents TOCTOU drift).
            var live = EvaluateLiveItem(req, activeRules, executedAt);
            CleanupItemOutcome outcome;

            if (live.Status != CleanupItemStatus.Eligible)
            {
                outcome = new CleanupItemOutcome(
                    req.FullPath, req.Name, req.IsDirectory, req.ExpectedBytes, 0,
                    live.LiveClassification, action, live.Status,
                    live.BlockOrWarningMessage ?? "Item is no longer eligible for cleanup.", executedAt);
            }
            else if (live.RequiresReviewConfirmation && !reviewConfirmed)
            {
                outcome = new CleanupItemOutcome(
                    req.FullPath, req.Name, req.IsDirectory, live.VerifiedBytes, 0,
                    live.LiveClassification, action, CleanupItemStatus.Blocked,
                    "Skipped: item became Review-category and requires explicit confirmation.", executedAt);
            }
            else
            {
                progress?.Report(new CleanupProgress(completed, eligibleTargets.Count, req.FullPath, totalFreed, filesDeleted, Math.Max(totalFiles, filesDeleted)));
                outcome = await Task.Run(() => DeleteItemSafely(req, live, action, executedAt, ReportLiveFile, ct), ct).ConfigureAwait(false);
                if (action == CleanupAction.RecycleBin && outcome.Status == CleanupItemStatus.Succeeded)
                {
                    Interlocked.Add(ref filesDeleted, Math.Max(1L, req.FileCount));
                    Interlocked.Add(ref runningFreed, outcome.FreedBytes);
                }
            }

            if (outcome.Status == CleanupItemStatus.Succeeded)
            {
                totalFreed += outcome.FreedBytes;
                if (req.ScanSessionId.HasValue)
                {
                    await _scanRepository.PruneDeletedPathsAsync(req.ScanSessionId.Value, [outcome.FullPath], ct).ConfigureAwait(false);
                }
                else
                {
                    await RemoveClassificationByPathAsync(outcome.FullPath, ct).ConfigureAwait(false);
                }
            }

            await RecordHistoryAsync(batchId, req.ScanSessionId, outcome, ct).ConfigureAwait(false);
            outcomes.Add(outcome);
            completed++;
            progress?.Report(new CleanupProgress(completed, eligibleTargets.Count, req.FullPath, totalFreed, filesDeleted, Math.Max(totalFiles, filesDeleted)));
        }

        var succeeded = outcomes.Count(o => o.Status == CleanupItemStatus.Succeeded);
        var failed = outcomes.Count - succeeded;

        _logger.LogInformation(
            "Cleanup batch {BatchId} ({Action}) completed: Succeeded={Succeeded}, SkippedOrFailed={Failed}, FreedBytes={Freed}",
            batchId, action, succeeded, failed, totalFreed);

        return new CleanupExecutionResult(batchId, action, outcomes, totalFreed, succeeded, failed);
    }

    public async Task<IReadOnlyList<CleanupHistoryEntry>> GetHistoryAsync(int limit = 200, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<HistoryRow>(
            """
            SELECT id, batch_id, scan_session_id, full_path, name, is_directory,
                   target_bytes, freed_bytes, classification, action, status, message, executed_at
            FROM cleanup_history
            ORDER BY executed_at DESC, id DESC
            LIMIT @limit;
            """,
            new { limit = Math.Clamp(limit, 1, 1000) }).ConfigureAwait(false);

        return rows.Select(r => new CleanupHistoryEntry(
            r.Id,
            r.BatchId,
            r.ScanSessionId,
            r.FullPath,
            r.Name,
            r.IsDirectory != 0,
            r.TargetBytes,
            r.FreedBytes,
            (DeletabilityCategory)r.Classification,
            (CleanupAction)r.Action,
            (CleanupItemStatus)r.Status,
            r.Message,
            DateTimeOffset.FromUnixTimeMilliseconds(r.ExecutedAt).UtcDateTime)).ToList();
    }

    public async Task<long> GetTotalReclaimedBytesAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await conn.ExecuteScalarAsync<long>(
            "SELECT COALESCE(SUM(freed_bytes), 0) FROM cleanup_history WHERE status = @status;",
            new { status = (int)CleanupItemStatus.Succeeded }).ConfigureAwait(false);
    }

    private CleanupPreviewItem EvaluateLiveItem(
        CleanupRequestItem req,
        IReadOnlyList<ClassificationRuleDefinition> activeRules,
        DateTime nowUtc)
    {
        var (isValidScope, scopeError) = CleanupPathValidator.ValidatePathScope(req.FullPath);
        if (!isValidScope)
        {
            return new CleanupPreviewItem(
                req, CleanupItemStatus.Blocked, DeletabilityCategory.Protected,
                "Path failed cleanup scope safety validation.",
                "Deletion is blocked to protect system and user data.",
                scopeError, 0, false);
        }

        var path = PathUtil.Normalize(req.FullPath);
        var fileExists = File.Exists(path);
        var dirExists = Directory.Exists(path);
        if (!fileExists && !dirExists)
        {
            return new CleanupPreviewItem(
                req, CleanupItemStatus.NotFound, req.CachedClassification,
                "Item no longer exists on disk.",
                "No action needed.",
                "File or folder was already moved or deleted.", 0, false);
        }

        var isDir = dirExists;
        FileAttributes attrs;
        DateTime? modifiedUtc;
        long verifiedBytes = Math.Max(0, req.ExpectedBytes);

        try
        {
            attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return new CleanupPreviewItem(
                    req, CleanupItemStatus.Blocked, DeletabilityCategory.Protected,
                    "Symbolic link, junction, or reparse point detected.",
                    "Deleting reparse points recursively risks affecting files outside the selected path.",
                    "Blocked: symbolic links and directory junctions cannot be cleaned automatically.", 0, false);
            }

            if (isDir)
            {
                modifiedUtc = Directory.GetLastWriteTimeUtc(path);
            }
            else
            {
                var fi = new FileInfo(path);
                modifiedUtc = fi.LastWriteTimeUtc;
                verifiedBytes = fi.Length;
            }
        }
        catch (UnauthorizedAccessException)
        {
            return new CleanupPreviewItem(
                req, CleanupItemStatus.Blocked, req.CachedClassification,
                "Access denied while inspecting live item attributes.",
                "Cannot safely verify item state.",
                "Access denied. Elevated permissions or ownership may be required.", 0, false);
        }
        catch (IOException ex)
        {
            return new CleanupPreviewItem(
                req, CleanupItemStatus.InUse, req.CachedClassification,
                "Could not inspect item because it may be in use.",
                "Cannot safely remove locked items.",
                ex.Message, 0, false);
        }

        // Reclassify live using active rules (including paired .NET bin/obj check).
        HashSet<(long ParentEntryId, string LowerName)>? siblings = null;
        long? fakeParentId = null;
        if (isDir)
        {
            var name = Path.GetFileName(path.TrimEnd('\\'));
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Path.GetDirectoryName(path.TrimEnd('\\'));
                if (!string.IsNullOrEmpty(parent) &&
                    Directory.Exists(Path.Combine(parent, "bin")) &&
                    Directory.Exists(Path.Combine(parent, "obj")))
                {
                    fakeParentId = 1;
                    siblings = [(1, "bin"), (1, "obj")];
                }
            }
        }

        var liveEntry = new EntryView(
            req.ScanSessionId ?? 0,
            req.EntryId ?? 0,
            fakeParentId,
            path,
            Path.GetFileName(path.TrimEnd('\\')),
            isDir ? null : PathUtil.GetExtension(path),
            isDir,
            verifiedBytes,
            verifiedBytes,
            AllocatedSizeSource.Estimated,
            isDir ? 1 : 1,
            0, 0, 0,
            modifiedUtc,
            modifiedUtc,
            attrs,
            EntryFlags.None);

        var liveResult = _engine.Classify(new ClassificationContext(liveEntry, siblings, nowUtc), activeRules);
        if (!CleanupPathValidator.IsWithinApprovedCleanupCategory(liveResult))
        {
            return new CleanupPreviewItem(
                req, CleanupItemStatus.Blocked, liveResult.Category,
                liveResult.Reason, liveResult.Consequences,
                $"Blocked by live classification ({liveResult.Category}): {liveResult.RecommendedAction}",
                verifiedBytes, false);
        }

        // Lock / in-use probe (never force-delete locked files).
        var (lockStatus, lockError) = ProbeWriteLock(path, isDir);
        if (lockStatus != CleanupItemStatus.Eligible)
        {
            return new CleanupPreviewItem(
                req, lockStatus, liveResult.Category,
                liveResult.Reason, liveResult.Consequences, lockError,
                verifiedBytes, liveResult.Category == DeletabilityCategory.ReviewBeforeDeleting);
        }

        var isReview = liveResult.Category == DeletabilityCategory.ReviewBeforeDeleting;
        return new CleanupPreviewItem(
            req, CleanupItemStatus.Eligible, liveResult.Category,
            liveResult.Reason, liveResult.Consequences,
            isReview ? "Requires explicit confirmation before deletion." : null,
            verifiedBytes, isReview);
    }

    private static (CleanupItemStatus Status, string? Message) ProbeWriteLock(string path, bool isDirectory)
    {
        if (!isDirectory)
        {
            return TryOpenExclusive(path);
        }

        try
        {
            var opts = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
                RecurseSubdirectories = true
            };

            var count = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var file in Directory.EnumerateFiles(path, "*", opts))
            {
                if (++count > MaxLockProbeFiles || sw.Elapsed >= MaxLockProbeDurationPerFolder)
                {
                    break;
                }

                var (status, msg) = TryOpenExclusive(file);
                if (status != CleanupItemStatus.Eligible)
                {
                    return (status, $"{Path.GetFileName(file)}: {msg}");
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return (CleanupItemStatus.Blocked, "Access denied while checking files inside folder.");
        }
        catch (IOException ex)
        {
            return (CleanupItemStatus.InUse, $"Folder appears in use: {ex.Message}");
        }

        return (CleanupItemStatus.Eligible, null);
    }

    private static (CleanupItemStatus Status, string? Message) TryOpenExclusive(string filePath)
    {
        try
        {
            using var fs = new FileStream(
                NativeMethods.ToExtendedPath(filePath),
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);
            return (CleanupItemStatus.Eligible, null);
        }
        catch (IOException)
        {
            return (CleanupItemStatus.InUse, "Currently in use by another process. Close the owning app and retry.");
        }
        catch (UnauthorizedAccessException)
        {
            return (CleanupItemStatus.Blocked, "Access denied. File may be read-only or owned by another account.");
        }
    }

    private static CleanupItemOutcome DeleteItemSafely(
        CleanupRequestItem req,
        CleanupPreviewItem live,
        CleanupAction action,
        DateTime executedAt,
        Action<string, long>? onFileDeleted = null,
        CancellationToken ct = default)
    {
        var path = PathUtil.Normalize(req.FullPath);
        try
        {
            if (action == CleanupAction.RecycleBin)
            {
                var (ok, errCode, aborted) = NativeMethods.SendToRecycleBin(path);
                var stillExists = File.Exists(path) || Directory.Exists(path);
                if (!ok || stillExists)
                {
                    var status = errCode is 0x20 or 0x21 or 0x78 ? CleanupItemStatus.InUse : CleanupItemStatus.Failed;
                    var msg = aborted
                        ? "Recycle Bin operation was aborted."
                        : errCode != 0
                            ? $"Recycle Bin failed (Win32 error 0x{errCode:X}). Item was not removed."
                            : "Item still exists after Recycle Bin call.";
                    return new CleanupItemOutcome(path, req.Name, req.IsDirectory, live.VerifiedBytes, 0,
                        live.LiveClassification, action, status, msg, executedAt);
                }

                return new CleanupItemOutcome(path, req.Name, req.IsDirectory, live.VerifiedBytes, live.VerifiedBytes,
                    live.LiveClassification, action, CleanupItemStatus.Succeeded, "Moved to Recycle Bin.", executedAt);
            }
            else
            {
                if (live.Request.IsDirectory || Directory.Exists(path))
                {
                    DeleteDirectoryWithoutFollowingReparsePoints(path, onFileDeleted, ct);
                }
                else
                {
                    var extFile = NativeMethods.ToExtendedPath(path);
                    long len = 0;
                    try { len = new FileInfo(extFile).Length; } catch { }
                    File.Delete(extFile);
                    onFileDeleted?.Invoke(path, len);
                }

                if (File.Exists(path) || Directory.Exists(path))
                {
                    return new CleanupItemOutcome(path, req.Name, req.IsDirectory, live.VerifiedBytes, 0,
                        live.LiveClassification, action, CleanupItemStatus.Failed,
                        "Item still exists after deletion attempt.", executedAt);
                }

                return new CleanupItemOutcome(path, req.Name, req.IsDirectory, live.VerifiedBytes, live.VerifiedBytes,
                    live.LiveClassification, action, CleanupItemStatus.Succeeded, "Permanently deleted.", executedAt);
            }
        }
        catch (IOException ex)
        {
            return new CleanupItemOutcome(path, req.Name, req.IsDirectory, live.VerifiedBytes, 0,
                live.LiveClassification, action, CleanupItemStatus.InUse,
                $"File in use or I/O error: {ex.Message}", executedAt);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new CleanupItemOutcome(path, req.Name, req.IsDirectory, live.VerifiedBytes, 0,
                live.LiveClassification, action, CleanupItemStatus.Blocked,
                $"Access denied: {ex.Message}", executedAt);
        }
        catch (Exception ex)
        {
            return new CleanupItemOutcome(path, req.Name, req.IsDirectory, live.VerifiedBytes, 0,
                live.LiveClassification, action, CleanupItemStatus.Failed, ex.Message, executedAt);
        }
    }

    private static void DeleteDirectoryWithoutFollowingReparsePoints(string dirPath, Action<string, long>? onFileDeleted = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var extPath = NativeMethods.ToExtendedPath(dirPath);
        var attrs = File.GetAttributes(extPath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            // Refuse to recurse into junctions/symlinks.
            throw new IOException($"Refused to recursively delete reparse point '{dirPath}'.");
        }

        foreach (var file in Directory.EnumerateFiles(extPath))
        {
            ct.ThrowIfCancellationRequested();
            long len = 0;
            try { len = new FileInfo(file).Length; } catch { }
            var fAttrs = File.GetAttributes(file);
            if ((fAttrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, fAttrs & ~FileAttributes.ReadOnly);
            }

            File.Delete(file);
            onFileDeleted?.Invoke(file, len);
        }

        foreach (var subDir in Directory.EnumerateDirectories(extPath))
        {
            ct.ThrowIfCancellationRequested();
            var dAttrs = File.GetAttributes(subDir);
            if ((dAttrs & FileAttributes.ReparsePoint) != 0)
            {
                // Unlink junction itself only if needed? Safer: leave target untouched and throw cleanly.
                throw new IOException($"Stopped at nested reparse point '{subDir}' to prevent deleting external targets.");
            }

            DeleteDirectoryWithoutFollowingReparsePoints(subDir, onFileDeleted, ct);
        }

        Directory.Delete(extPath, recursive: false);
    }

    private async Task RecordHistoryAsync(string batchId, long? scanSessionId, CleanupItemOutcome outcome, CancellationToken ct)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            INSERT INTO cleanup_history (
                batch_id, scan_session_id, full_path, name, is_directory,
                target_bytes, freed_bytes, classification, action, status, message, executed_at
            ) VALUES (
                @BatchId, @ScanSessionId, @FullPath, @Name, @IsDirectory,
                @TargetBytes, @FreedBytes, @Classification, @Action, @Status, @Message, @ExecutedAt
            );
            """,
            new
            {
                BatchId = batchId,
                ScanSessionId = scanSessionId,
                outcome.FullPath,
                outcome.Name,
                IsDirectory = outcome.IsDirectory ? 1 : 0,
                outcome.TargetBytes,
                outcome.FreedBytes,
                Classification = (int)outcome.Classification,
                Action = (int)outcome.Action,
                Status = (int)outcome.Status,
                outcome.Message,
                ExecutedAt = new DateTimeOffset(DateTime.SpecifyKind(outcome.ExecutedAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
            }).ConfigureAwait(false);
    }

    private async Task RemoveClassificationByPathAsync(string fullPath, CancellationToken ct)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            "DELETE FROM scan_classifications WHERE full_path = @path COLLATE NOCASE;",
            new { path = PathUtil.Normalize(fullPath) }).ConfigureAwait(false);
    }

    private sealed class HistoryRow
    {
        public long Id { get; set; }
        public string BatchId { get; set; } = string.Empty;
        public long? ScanSessionId { get; set; }
        public string FullPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int IsDirectory { get; set; }
        public long TargetBytes { get; set; }
        public long FreedBytes { get; set; }
        public int Classification { get; set; }
        public int Action { get; set; }
        public int Status { get; set; }
        public string Message { get; set; } = string.Empty;
        public long ExecutedAt { get; set; }
    }
}
