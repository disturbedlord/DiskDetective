using System.Globalization;
using Dapper;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Persistence;

public sealed class SqliteScanRepository : IScanRepository
{
    private readonly SqliteConnectionFactory _factory;
    private readonly ILogger<SqliteScanRepository> _logger;

    public SqliteScanRepository(SqliteConnectionFactory factory, ILogger<SqliteScanRepository> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await SchemaMigrator.MigrateAsync(_factory, _logger, ct).ConfigureAwait(false);

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var interruptedIds = (await conn.QueryAsync<long>(
            "SELECT id FROM scan_sessions WHERE status IN ('Running', 'Paused', 'Queued');").ConfigureAwait(false)).ToList();

        if (interruptedIds.Count > 0)
        {
            _logger.LogWarning("Marking {Count} unfinished scan session(s) as Interrupted and cleaning partial entries.", interruptedIds.Count);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var id in interruptedIds)
            {
                await conn.ExecuteAsync(
                    """
                    DELETE FROM file_entries WHERE scan_session_id = @id;
                    DELETE FROM scan_issues WHERE scan_session_id = @id;
                    UPDATE scan_sessions
                    SET status = 'Interrupted',
                        completed_at = @now,
                        has_details = 0,
                        error_message = 'Application closed during scan'
                    WHERE id = @id;
                    """,
                    new { id, now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) },
                    tx).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<long> UpsertDriveAsync(DriveSnapshot drive, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var letter = PathUtil.GetDriveRoot(drive.RootPath);
        if (string.IsNullOrEmpty(letter))
        {
            letter = PathUtil.Normalize(drive.RootPath);
        }

        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await conn.ExecuteAsync(
            """
            INSERT INTO drives (drive_letter, volume_name, total_bytes, free_bytes, file_system, drive_type, media_type, updated_at)
            VALUES (@Letter, @VolumeName, @TotalBytes, @FreeBytes, @FileSystem, @DriveType, @MediaType, @Now)
            ON CONFLICT(drive_letter) DO UPDATE SET
                volume_name = excluded.volume_name,
                total_bytes = excluded.total_bytes,
                free_bytes = excluded.free_bytes,
                file_system = excluded.file_system,
                drive_type = excluded.drive_type,
                media_type = excluded.media_type,
                updated_at = excluded.updated_at;
            """,
            new
            {
                Letter = letter,
                VolumeName = drive.VolumeLabel,
                TotalBytes = drive.TotalBytes,
                FreeBytes = drive.FreeBytes,
                FileSystem = drive.FileSystem,
                DriveType = drive.DriveType.ToString(),
                MediaType = drive.MediaType.ToString(),
                Now = now
            }).ConfigureAwait(false);

        return await conn.ExecuteScalarAsync<long>(
            "SELECT id FROM drives WHERE drive_letter = @Letter;",
            new { Letter = letter }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, (DateTimeOffset? LastScannedAt, long? LatestCompletedScanId)>> GetDriveScanMetadataAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<DriveMetaRow>(
            """
            SELECT d.drive_letter,
                   d.last_scanned_at,
                   (SELECT s.id FROM scan_sessions s
                    WHERE s.drive_id = d.id AND s.status = 'Completed' AND s.has_details = 1
                    ORDER BY s.started_at DESC LIMIT 1) AS latest_scan_id
            FROM drives d;
            """).ConfigureAwait(false);

        var dict = new Dictionary<string, (DateTimeOffset?, long?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            DateTimeOffset? last = null;
            if (!string.IsNullOrWhiteSpace(row.LastScannedAt) &&
                DateTimeOffset.TryParse(row.LastScannedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                last = parsed;
            }

            dict[row.DriveLetter] = (last, row.LatestScanId);
        }

        return dict;
    }

    public async Task<ScanSessionInfo> CreateSessionAsync(long driveId, DriveSnapshot drive, ScanOptions options, string optionsJson, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var startedAt = DateTimeOffset.UtcNow;
        var startedIso = startedAt.ToString("O", CultureInfo.InvariantCulture);
        var root = PathUtil.Normalize(options.RootPath);

        var id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scan_sessions (
                drive_id, root_path, started_at, status, drive_total_bytes, drive_free_bytes,
                large_file_threshold_bytes, has_details, options_json
            ) VALUES (
                @DriveId, @RootPath, @StartedAt, 'Running', @DriveTotalBytes, @DriveFreeBytes,
                @Threshold, 1, @OptionsJson
            );
            SELECT last_insert_rowid();
            """,
            new
            {
                DriveId = driveId,
                RootPath = root,
                StartedAt = startedIso,
                DriveTotalBytes = drive.TotalBytes,
                DriveFreeBytes = drive.FreeBytes,
                Threshold = options.LargeFileThresholdBytes,
                OptionsJson = optionsJson
            }).ConfigureAwait(false);

        return new ScanSessionInfo(
            id, driveId, drive.RootPath, root, startedAt, null, ScanStatus.Running,
            0, 0, 0, 0, 0, 0, null, null, null,
            drive.TotalBytes, drive.FreeBytes, options.LargeFileThresholdBytes,
            true, optionsJson, null);
    }

    public async Task UpdateSessionStatusAsync(long scanId, ScanStatus status, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            "UPDATE scan_sessions SET status = @Status WHERE id = @Id;",
            new { Id = scanId, Status = status.ToString() }).ConfigureAwait(false);
    }

    public IScanWriter CreateWriter(long scanId, CancellationToken ct = default) =>
        new SqliteScanWriter(_factory, scanId, ct);

    public async Task CompleteSessionAsync(
        long scanId,
        ScanStatus status,
        ScanResult? result,
        string? errorMessage,
        bool hasDetails,
        CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var nowIso = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        long durationMs = result is not null ? (long)result.Elapsed.TotalMilliseconds : 0;
        double? fps = result is not null && result.Elapsed.TotalSeconds > 0
            ? result.Files / result.Elapsed.TotalSeconds
            : null;
        double? dps = result is not null && result.Elapsed.TotalSeconds > 0
            ? result.Directories / result.Elapsed.TotalSeconds
            : null;

        await conn.ExecuteAsync(
            """
            UPDATE scan_sessions
            SET completed_at = @CompletedAt,
                status = @Status,
                total_files = @TotalFiles,
                total_directories = @TotalDirs,
                total_bytes_scanned = @TotalLogical,
                total_allocated_bytes = @TotalAllocated,
                error_count = @Errors,
                skipped_count = @Skipped,
                duration_ms = @DurationMs,
                files_per_second = @Fps,
                directories_per_second = @Dps,
                has_details = @HasDetails,
                error_message = @ErrorMessage
            WHERE id = @Id;
            """,
            new
            {
                Id = scanId,
                CompletedAt = nowIso,
                Status = status.ToString(),
                TotalFiles = result?.Files ?? 0,
                TotalDirs = result?.Directories ?? 0,
                TotalLogical = result?.LogicalBytes ?? 0,
                TotalAllocated = result?.AllocatedBytes ?? 0,
                Errors = result?.Errors ?? 0,
                Skipped = result?.Skipped ?? 0,
                DurationMs = result is not null ? (long?)durationMs : null,
                Fps = fps,
                Dps = dps,
                HasDetails = hasDetails ? 1 : 0,
                ErrorMessage = errorMessage
            },
            tx).ConfigureAwait(false);

        if (result is not null && status == ScanStatus.Completed)
        {
            await conn.ExecuteAsync("DELETE FROM scan_category_stats WHERE scan_session_id = @Id;", new { Id = scanId }, tx).ConfigureAwait(false);
            foreach (var cat in result.Categories)
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO scan_category_stats (scan_session_id, category, file_count, logical_bytes, allocated_bytes)
                    VALUES (@ScanId, @Category, @FileCount, @LogicalBytes, @AllocatedBytes);
                    """,
                    new
                    {
                        ScanId = scanId,
                        Category = cat.Category.ToString(),
                        cat.FileCount,
                        cat.LogicalBytes,
                        cat.AllocatedBytes
                    },
                    tx).ConfigureAwait(false);
            }

            await conn.ExecuteAsync("DELETE FROM scan_extension_stats WHERE scan_session_id = @Id;", new { Id = scanId }, tx).ConfigureAwait(false);
            foreach (var ext in result.Extensions)
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO scan_extension_stats (scan_session_id, extension, file_count, logical_bytes, allocated_bytes)
                    VALUES (@ScanId, @Extension, @FileCount, @LogicalBytes, @AllocatedBytes);
                    """,
                    new
                    {
                        ScanId = scanId,
                        ext.Extension,
                        ext.FileCount,
                        ext.LogicalBytes,
                        ext.AllocatedBytes
                    },
                    tx).ConfigureAwait(false);
            }

            await conn.ExecuteAsync(
                """
                DELETE FROM folder_snapshots WHERE scan_session_id = @ScanId;
                INSERT OR IGNORE INTO folder_snapshots (
                    scan_session_id, full_path, name, allocated_size, logical_size, file_count, modified_at
                )
                SELECT scan_session_id, full_path, name, allocated_size, logical_size, file_count, modified_at
                FROM file_entries
                WHERE scan_session_id = @ScanId
                  AND is_directory = 1
                  AND allocated_size >= @MinSnapshotBytes;
                """,
                new { ScanId = scanId, MinSnapshotBytes = FolderGrowthAnalyzer.SnapshotThresholdBytes },
                tx).ConfigureAwait(false);

            await conn.ExecuteAsync(
                """
                UPDATE drives
                SET last_scanned_at = @CompletedAt, updated_at = @CompletedAt
                WHERE id = (SELECT drive_id FROM scan_sessions WHERE id = @ScanId);
                """,
                new { ScanId = scanId, CompletedAt = nowIso },
                tx).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteSessionEntriesAsync(long scanId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("DELETE FROM file_entries WHERE scan_session_id = @scanId;", new { scanId }, tx).ConfigureAwait(false);
        await conn.ExecuteAsync("DELETE FROM scan_issues WHERE scan_session_id = @scanId;", new { scanId }, tx).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task PruneDetailedScansAsync(long driveId, int keep, CancellationToken ct = default)
    {
        var keepCount = Math.Max(1, keep);
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        var oldIds = (await conn.QueryAsync<long>(
            """
            SELECT id FROM scan_sessions
            WHERE drive_id = @driveId AND status = 'Completed' AND has_details = 1
            ORDER BY started_at DESC
            LIMIT -1 OFFSET @keepCount;
            """,
            new { driveId, keepCount }).ConfigureAwait(false)).ToList();

        if (oldIds.Count == 0)
        {
            return;
        }

        _logger.LogInformation("Pruning detailed entries from {Count} older scan session(s) for driveId={DriveId}.", oldIds.Count, driveId);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        foreach (var id in oldIds)
        {
            await conn.ExecuteAsync(
                """
                DELETE FROM file_entries WHERE scan_session_id = @id;
                DELETE FROM scan_issues WHERE scan_session_id = @id;
                UPDATE scan_sessions SET has_details = 0 WHERE id = @id;
                """,
                new { id },
                tx).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        await using var vac = conn.CreateCommand();
        vac.CommandText = "PRAGMA incremental_vacuum;";
        await vac.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> PruneDeletedPathsAsync(long scanSessionId, IReadOnlyList<string> deletedPaths, CancellationToken ct = default)
    {
        if (deletedPaths.Count == 0)
        {
            return 0;
        }

        // Normalize, deduplicate, and drop descendants whose ancestor is also in deletedPaths.
        var normalized = deletedPaths
            .Select(PathUtil.Normalize)
            .Where(p => p.Length > 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length)
            .ToList();

        if (normalized.Count == 0)
        {
            return 0;
        }

        var topLevel = new List<string>(normalized.Count);
        foreach (var p in normalized)
        {
            if (!topLevel.Any(ancestor =>
            {
                var pref = ancestor.EndsWith('\\') ? ancestor : ancestor + "\\";
                return p.StartsWith(pref, StringComparison.OrdinalIgnoreCase);
            }))
            {
                topLevel.Add(p);
            }
        }

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        long totalAllocDelta = 0;
        long totalLogDelta = 0;
        long totalFileDelta = 0;
        var prunedCount = 0;

        foreach (var path in topLevel)
        {
            ct.ThrowIfCancellationRequested();
            var prefixPattern = EscapeLikePattern(path.EndsWith('\\') ? path : path + "\\") + "%";

            var entry = await conn.QueryFirstOrDefaultAsync<PruneEntryRow>(
                """
                SELECT entry_id, parent_entry_id, logical_size, allocated_size, file_count, is_directory
                FROM file_entries
                WHERE scan_session_id = @scanId AND full_path = @path COLLATE NOCASE;
                """,
                new { scanId = scanSessionId, path }, tx).ConfigureAwait(false);

            var deletedAny = false;
            if (entry is not null)
            {
                var allocDelta = Math.Max(0, entry.AllocatedSize);
                var logDelta = Math.Max(0, entry.LogicalSize);
                var fileDelta = entry.IsDirectory != 0 ? Math.Max(0, entry.FileCount) : 1L;

                // Walk ancestors upward to keep parent folder sizes honest.
                var parentId = entry.ParentEntryId;
                var guard = 0;
                while (parentId.HasValue && guard++ < 128)
                {
                    var parent = await conn.QueryFirstOrDefaultAsync<ParentLinkRow>(
                        """
                        SELECT entry_id, parent_entry_id
                        FROM file_entries
                        WHERE scan_session_id = @scanId AND entry_id = @pid;
                        """,
                        new { scanId = scanSessionId, pid = parentId.Value }, tx).ConfigureAwait(false);

                    if (parent is null) break;

                    await conn.ExecuteAsync(
                        """
                        UPDATE file_entries
                        SET allocated_size = MAX(0, allocated_size - @allocDelta),
                            logical_size = MAX(0, logical_size - @logDelta),
                            file_count = MAX(0, file_count - @fileDelta)
                        WHERE scan_session_id = @scanId AND entry_id = @pid;
                        """,
                        new { scanId = scanSessionId, pid = parentId.Value, allocDelta, logDelta, fileDelta },
                        tx).ConfigureAwait(false);

                    parentId = parent.ParentEntryId;
                }

                await conn.ExecuteAsync(
                    """
                    DELETE FROM file_entries
                    WHERE scan_session_id = @scanId
                      AND (full_path = @path COLLATE NOCASE OR full_path LIKE @prefixPattern ESCAPE '|' COLLATE NOCASE);
                    """,
                    new { scanId = scanSessionId, path, prefixPattern }, tx).ConfigureAwait(false);

                totalAllocDelta += allocDelta;
                totalLogDelta += logDelta;
                totalFileDelta += fileDelta;
                deletedAny = true;
            }

            var classDeleted = await conn.ExecuteAsync(
                """
                DELETE FROM scan_classifications
                WHERE scan_session_id = @scanId
                  AND (full_path = @path COLLATE NOCASE OR full_path LIKE @prefixPattern ESCAPE '|' COLLATE NOCASE);
                """,
                new { scanId = scanSessionId, path, prefixPattern }, tx).ConfigureAwait(false);

            var appDeleted = await conn.ExecuteAsync(
                """
                DELETE FROM application_storage
                WHERE scan_session_id = @scanId
                  AND (path = @path COLLATE NOCASE OR path LIKE @prefixPattern ESCAPE '|' COLLATE NOCASE);
                """,
                new { scanId = scanSessionId, path, prefixPattern }, tx).ConfigureAwait(false);

            if (deletedAny || classDeleted > 0 || appDeleted > 0)
            {
                prunedCount++;
            }
        }

        if (totalAllocDelta > 0 || totalLogDelta > 0 || totalFileDelta > 0)
        {
            await conn.ExecuteAsync(
                """
                UPDATE scan_sessions
                SET total_allocated_bytes = MAX(0, total_allocated_bytes - @totalAllocDelta),
                    total_bytes_scanned = MAX(0, total_bytes_scanned - @totalLogDelta),
                    total_files = MAX(0, total_files - @totalFileDelta)
                WHERE id = @scanId;
                """,
                new { scanId = scanSessionId, totalAllocDelta, totalLogDelta, totalFileDelta },
                tx).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        if (prunedCount > 0)
        {
            _logger.LogInformation("Pruned {Count} deleted path(s) from scan {ScanId} ({Bytes} bytes).", prunedCount, scanSessionId, totalAllocDelta);
        }

        return prunedCount;
    }

    public async Task<int> ReconcileMissingEntriesAsync(
        long scanSessionId,
        IReadOnlyList<string>? extraPathsToCheck = null,
        CancellationToken ct = default)
    {
        var candidateSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (extraPathsToCheck is not null)
        {
            foreach (var p in extraPathsToCheck)
            {
                var norm = PathUtil.Normalize(p);
                if (norm.Length > 3) candidateSet.Add(norm);
            }
        }

        await using (var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false))
        {
            var classPaths = await conn.QueryAsync<string>(
                "SELECT full_path FROM scan_classifications WHERE scan_session_id = @scanId;",
                new { scanId = scanSessionId }).ConfigureAwait(false);
            foreach (var p in classPaths)
            {
                var norm = PathUtil.Normalize(p);
                if (norm.Length > 3) candidateSet.Add(norm);
            }

            var appPaths = await conn.QueryAsync<string>(
                "SELECT path FROM application_storage WHERE scan_session_id = @scanId;",
                new { scanId = scanSessionId }).ConfigureAwait(false);
            foreach (var p in appPaths)
            {
                var norm = PathUtil.Normalize(p);
                if (norm.Length > 3) candidateSet.Add(norm);
            }

            var topFilePaths = await conn.QueryAsync<string>(
                """
                SELECT full_path FROM file_entries
                WHERE scan_session_id = @scanId AND is_directory = 0
                ORDER BY allocated_size DESC
                LIMIT 200;
                """,
                new { scanId = scanSessionId }).ConfigureAwait(false);
            foreach (var p in topFilePaths)
            {
                var norm = PathUtil.Normalize(p);
                if (norm.Length > 3) candidateSet.Add(norm);
            }
        }

        if (candidateSet.Count == 0)
        {
            return 0;
        }

        var missingPaths = await Task.Run(() =>
        {
            var missing = new List<string>();
            foreach (var path in candidateSet)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!File.Exists(path) && !Directory.Exists(path))
                    {
                        missing.Add(path);
                    }
                }
                catch
                {
                    // Skip unreadable paths instead of falsely pruning them.
                }
            }

            return missing;
        }, ct).ConfigureAwait(false);

        var prunedCount = 0;
        if (missingPaths.Count > 0)
        {
            prunedCount += await PruneDeletedPathsAsync(scanSessionId, missingPaths, ct).ConfigureAwait(false);
        }

        // Also reconcile non-Protected cleanup candidates whose folder/file still exists on disk
        // (e.g. user emptied Temp / npm-cache / bin / obj or ran a cleanup CLI command).
        prunedCount += await ReconcileLiveClassificationSizesAsync(scanSessionId, ct).ConfigureAwait(false);
        return prunedCount;
    }

    private async Task<int> ReconcileLiveClassificationSizesAsync(long scanSessionId, CancellationToken ct)
    {
        const long minCandidateBytes = 1024L * 1024L; // 1 MiB
        const int perFolderBudgetMs = 4000;

        List<LiveClassRow> rows;
        await using (var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false))
        {
            rows = (await conn.QueryAsync<LiveClassRow>(
                """
                SELECT entry_id AS EntryId, full_path AS FullPath, is_directory AS IsDirectory,
                       logical_size AS LogicalSize, allocated_size AS AllocatedSize, file_count AS FileCount
                FROM scan_classifications
                WHERE scan_session_id = @scanId AND classification != @protectedCat;
                """,
                new { scanId = scanSessionId, protectedCat = (int)DeletabilityCategory.Protected }).ConfigureAwait(false)).ToList();
        }

        if (rows.Count == 0)
        {
            return 0;
        }

        var toRemove = new List<LiveClassUpdate>();
        var toUpdate = new List<LiveClassUpdate>();

        await Task.Run(() =>
        {
            var enumOpts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = true
            };

            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (row.IsDirectory == 0)
                {
                    try
                    {
                        var fi = new FileInfo(row.FullPath);
                        if (!fi.Exists)
                        {
                            toRemove.Add(new LiveClassUpdate(row.EntryId, 0, 0, 0));
                            continue;
                        }

                        var liveLen = fi.Length;
                        if (liveLen < minCandidateBytes)
                        {
                            toRemove.Add(new LiveClassUpdate(row.EntryId, liveLen, liveLen, 1));
                        }
                        else if (Math.Abs(liveLen - row.LogicalSize) >= 4096)
                        {
                            toUpdate.Add(new LiveClassUpdate(row.EntryId, liveLen, liveLen, 1));
                        }
                    }
                    catch
                    {
                    }

                    continue;
                }

                if (!Directory.Exists(row.FullPath))
                {
                    toRemove.Add(new LiveClassUpdate(row.EntryId, 0, 0, 0));
                    continue;
                }

                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    long liveBytes = 0;
                    long liveFiles = 0;
                    var completed = true;

                    // DirectoryInfo.EnumerateFiles reads WIN32_FIND_DATA directly (no extra per-file stat syscall).
                    var dirInfo = new DirectoryInfo(row.FullPath);
                    foreach (var fi in dirInfo.EnumerateFiles("*", enumOpts))
                    {
                        if ((liveFiles & 255) == 0 && sw.ElapsedMilliseconds >= perFolderBudgetMs)
                        {
                            completed = false;
                            break;
                        }

                        try
                        {
                            liveBytes += fi.Length;
                            liveFiles++;
                        }
                        catch
                        {
                        }
                    }

                    if (!completed)
                    {
                        continue;
                    }

                    if (liveFiles == 0 || liveBytes < minCandidateBytes)
                    {
                        toRemove.Add(new LiveClassUpdate(row.EntryId, liveBytes, liveBytes, liveFiles));
                    }
                    else if (Math.Abs(liveBytes - row.LogicalSize) >= 64 * 1024)
                    {
                        toUpdate.Add(new LiveClassUpdate(row.EntryId, liveBytes, liveBytes, liveFiles));
                    }
                }
                catch
                {
                }
            }
        }, ct).ConfigureAwait(false);

        if (toRemove.Count == 0 && toUpdate.Count == 0)
        {
            return 0;
        }

        await using (var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            foreach (var r in toRemove)
            {
                await conn.ExecuteAsync(
                    "DELETE FROM scan_classifications WHERE scan_session_id = @scanId AND entry_id = @entryId;",
                    new { scanId = scanSessionId, entryId = r.EntryId }, tx).ConfigureAwait(false);

                await conn.ExecuteAsync(
                    """
                    UPDATE file_entries
                    SET logical_size = @logSize, allocated_size = @allocSize, file_count = @fileCount
                    WHERE scan_session_id = @scanId AND entry_id = @entryId;
                    """,
                    new { scanId = scanSessionId, entryId = r.EntryId, logSize = r.LogicalSize, allocSize = r.AllocatedSize, fileCount = r.FileCount },
                    tx).ConfigureAwait(false);
            }

            foreach (var u in toUpdate)
            {
                await conn.ExecuteAsync(
                    """
                    UPDATE scan_classifications
                    SET logical_size = @logSize, allocated_size = @allocSize, file_count = @fileCount
                    WHERE scan_session_id = @scanId AND entry_id = @entryId;
                    """,
                    new { scanId = scanSessionId, entryId = u.EntryId, logSize = u.LogicalSize, allocSize = u.AllocatedSize, fileCount = u.FileCount },
                    tx).ConfigureAwait(false);

                await conn.ExecuteAsync(
                    """
                    UPDATE file_entries
                    SET logical_size = @logSize, allocated_size = @allocSize, file_count = @fileCount
                    WHERE scan_session_id = @scanId AND entry_id = @entryId;
                    """,
                    new { scanId = scanSessionId, entryId = u.EntryId, logSize = u.LogicalSize, allocSize = u.AllocatedSize, fileCount = u.FileCount },
                    tx).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        return toRemove.Count + toUpdate.Count;
    }

    private sealed class LiveClassRow
    {
        public long EntryId { get; set; }
        public string FullPath { get; set; } = string.Empty;
        public int IsDirectory { get; set; }
        public long LogicalSize { get; set; }
        public long AllocatedSize { get; set; }
        public long FileCount { get; set; }
    }

    private readonly record struct LiveClassUpdate(long EntryId, long LogicalSize, long AllocatedSize, long FileCount);

    private static string EscapeLikePattern(string value) =>
        value.Replace("|", "||").Replace("%", "|%").Replace("_", "|_");

    private sealed class PruneEntryRow
    {
        public long EntryId { get; set; }
        public long? ParentEntryId { get; set; }
        public long LogicalSize { get; set; }
        public long AllocatedSize { get; set; }
        public long FileCount { get; set; }
        public int IsDirectory { get; set; }
    }

    private sealed class ParentLinkRow
    {
        public long EntryId { get; set; }
        public long? ParentEntryId { get; set; }
    }

    private sealed class DriveMetaRow
    {
        public string DriveLetter { get; set; } = string.Empty;
        public string? LastScannedAt { get; set; }
        public long? LatestScanId { get; set; }
    }
}
