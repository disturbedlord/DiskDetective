using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Infrastructure.Persistence;

internal static class ScanSessionMapper
{
    public static ScanSessionInfo ToModel(ScanSessionRow r)
    {
        Enum.TryParse<ScanStatus>(r.Status, out var status);
        var started = DateTimeOffset.TryParse(r.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var s)
            ? s
            : DateTimeOffset.UtcNow;
        DateTimeOffset? completed = !string.IsNullOrWhiteSpace(r.CompletedAt) &&
                                    DateTimeOffset.TryParse(r.CompletedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var c)
            ? c
            : null;

        return new ScanSessionInfo(
            r.Id, r.DriveId, r.DriveLetter, r.RootPath, started, completed, status,
            r.TotalFiles, r.TotalDirectories, r.TotalBytesScanned, r.TotalAllocatedBytes,
            r.ErrorCount, r.SkippedCount, r.DurationMs, r.FilesPerSecond, r.DirectoriesPerSecond,
            r.DriveTotalBytes, r.DriveFreeBytes, r.LargeFileThresholdBytes,
            r.HasDetails != 0, r.OptionsJson, r.ErrorMessage);
    }

    public static EntryView ToEntryView(FileEntryRow r) => new(
        r.ScanSessionId,
        r.EntryId,
        r.ParentEntryId,
        r.FullPath,
        r.Name,
        r.Extension,
        r.IsDirectory != 0,
        r.LogicalSize,
        r.AllocatedSize,
        (AllocatedSizeSource)r.AllocatedSource,
        r.FileCount,
        r.SubdirectoryCount,
        r.DirectFileCount,
        r.DirectFileBytes,
        r.CreatedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(r.CreatedAt.Value).UtcDateTime : null,
        r.ModifiedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(r.ModifiedAt.Value).UtcDateTime : null,
        (FileAttributes)r.Attributes,
        (EntryFlags)r.Flags);

    public sealed class ScanSessionRow
    {
        public long Id { get; set; }
        public long DriveId { get; set; }
        public string DriveLetter { get; set; } = string.Empty;
        public string RootPath { get; set; } = string.Empty;
        public string StartedAt { get; set; } = string.Empty;
        public string? CompletedAt { get; set; }
        public string Status { get; set; } = string.Empty;
        public long TotalFiles { get; set; }
        public long TotalDirectories { get; set; }
        public long TotalBytesScanned { get; set; }
        public long TotalAllocatedBytes { get; set; }
        public long ErrorCount { get; set; }
        public long SkippedCount { get; set; }
        public long? DurationMs { get; set; }
        public double? FilesPerSecond { get; set; }
        public double? DirectoriesPerSecond { get; set; }
        public long? DriveTotalBytes { get; set; }
        public long? DriveFreeBytes { get; set; }
        public long LargeFileThresholdBytes { get; set; }
        public int HasDetails { get; set; }
        public string? OptionsJson { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public sealed class FileEntryRow
    {
        public long ScanSessionId { get; set; }
        public long EntryId { get; set; }
        public long? ParentEntryId { get; set; }
        public string FullPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Extension { get; set; }
        public int IsDirectory { get; set; }
        public long LogicalSize { get; set; }
        public long AllocatedSize { get; set; }
        public int AllocatedSource { get; set; }
        public long FileCount { get; set; }
        public long SubdirectoryCount { get; set; }
        public long DirectFileCount { get; set; }
        public long DirectFileBytes { get; set; }
        public long? CreatedAt { get; set; }
        public long? ModifiedAt { get; set; }
        public int Attributes { get; set; }
        public int Flags { get; set; }
    }
}

public sealed class SqliteStorageStatisticsService : IStorageStatisticsService
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteStorageStatisticsService(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<ScanSessionInfo?> GetLatestCompletedScanAsync(string rootPath, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var driveLetter = PathUtil.GetDriveRoot(rootPath);
        if (string.IsNullOrEmpty(driveLetter))
        {
            driveLetter = PathUtil.Normalize(rootPath);
        }

        var row = await conn.QueryFirstOrDefaultAsync<ScanSessionMapper.ScanSessionRow>(
            """
            SELECT s.*, d.drive_letter
            FROM scan_sessions s
            JOIN drives d ON d.id = s.drive_id
            WHERE d.drive_letter = @driveLetter AND s.status = 'Completed' AND s.has_details = 1
            ORDER BY s.started_at DESC
            LIMIT 1;
            """,
            new { driveLetter }).ConfigureAwait(false);

        return row is null ? null : ScanSessionMapper.ToModel(row);
    }

    public async Task<IReadOnlyList<ScanSessionInfo>> GetRecentCompletedScansAsync(string rootPath, int count, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var driveLetter = PathUtil.GetDriveRoot(rootPath);
        if (string.IsNullOrEmpty(driveLetter))
        {
            driveLetter = PathUtil.Normalize(rootPath);
        }

        var rows = await conn.QueryAsync<ScanSessionMapper.ScanSessionRow>(
            """
            SELECT s.*, d.drive_letter
            FROM scan_sessions s
            JOIN drives d ON d.id = s.drive_id
            WHERE d.drive_letter = @driveLetter AND s.status = 'Completed'
            ORDER BY s.started_at DESC
            LIMIT @count;
            """,
            new { driveLetter, count = Math.Max(1, count) }).ConfigureAwait(false);

        return rows.Select(ScanSessionMapper.ToModel).ToList();
    }

    public async Task<IReadOnlyList<CategoryUsage>> GetCategoryUsageAsync(long scanId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<CategoryRow>(
            """
            SELECT category, file_count, logical_bytes, allocated_bytes
            FROM scan_category_stats
            WHERE scan_session_id = @scanId
            ORDER BY allocated_bytes DESC, logical_bytes DESC;
            """,
            new { scanId }).ConfigureAwait(false);

        return rows.Select(r =>
        {
            Enum.TryParse<StorageCategory>(r.Category, out var cat);
            return new CategoryUsage(cat, r.FileCount, r.LogicalBytes, r.AllocatedBytes);
        }).ToList();
    }

    public async Task<IReadOnlyList<ExtensionUsage>> GetExtensionUsageAsync(long scanId, int top = 25, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ExtensionUsage>(
            """
            SELECT extension, file_count, logical_bytes, allocated_bytes
            FROM scan_extension_stats
            WHERE scan_session_id = @scanId
            ORDER BY logical_bytes DESC
            LIMIT @top;
            """,
            new { scanId, top = Math.Max(1, top) }).ConfigureAwait(false);

        return rows.ToList();
    }

    public async Task<EntryView?> GetRootEntryAsync(long scanId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var row = await conn.QueryFirstOrDefaultAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanId AND parent_entry_id IS NULL
            LIMIT 1;
            """,
            new { scanId }).ConfigureAwait(false);

        return row is null ? null : ScanSessionMapper.ToEntryView(row);
    }

    public async Task<EntryView?> GetEntryAsync(long scanId, long entryId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var row = await conn.QueryFirstOrDefaultAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanId AND entry_id = @entryId
            LIMIT 1;
            """,
            new { scanId, entryId }).ConfigureAwait(false);

        return row is null ? null : ScanSessionMapper.ToEntryView(row);
    }

    public async Task<PagedResult<EntryView>> GetChildrenAsync(
        long scanId,
        long parentEntryId,
        EntrySortField sort,
        bool descending,
        int page,
        int pageSize,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 1000);
        var offset = (page - 1) * pageSize;

        var orderCol = sort switch
        {
            EntrySortField.AllocatedSize => "allocated_size",
            EntrySortField.FileCount => "file_count",
            EntrySortField.Modified => "modified_at",
            EntrySortField.Name => "name COLLATE NOCASE",
            _ => "logical_size"
        };
        var dir = descending ? "DESC" : "ASC";

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var total = await conn.ExecuteScalarAsync<long>(
            """
            SELECT COUNT(*) FROM file_entries
            WHERE scan_session_id = @scanId AND parent_entry_id = @parentEntryId;
            """,
            new { scanId, parentEntryId }).ConfigureAwait(false);

        var rows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            $"""
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanId AND parent_entry_id = @parentEntryId
            ORDER BY {orderCol} {dir}, entry_id ASC
            LIMIT @pageSize OFFSET @offset;
            """,
            new { scanId, parentEntryId, pageSize, offset }).ConfigureAwait(false);

        return new PagedResult<EntryView>(rows.Select(ScanSessionMapper.ToEntryView).ToList(), total, page, pageSize);
    }

    public async Task<PagedResult<EntryView>> GetLargestFilesAsync(
        long scanId,
        string? extension,
        long minBytes,
        int page,
        int pageSize,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 1000);
        var offset = (page - 1) * pageSize;

        var conditions = new List<string> { "scan_session_id = @scanId", "is_directory = 0" };
        string? normExt = null;
        if (!string.IsNullOrWhiteSpace(extension))
        {
            normExt = extension.Trim().TrimStart('.').ToLowerInvariant();
            conditions.Add("extension = @ext");
        }

        if (minBytes > 0)
        {
            conditions.Add("logical_size >= @minBytes");
        }

        var where = string.Join(" AND ", conditions);
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var total = await conn.ExecuteScalarAsync<long>(
            $"SELECT COUNT(*) FROM file_entries WHERE {where};",
            new { scanId, ext = normExt, minBytes }).ConfigureAwait(false);

        var rows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            $"""
            SELECT * FROM file_entries
            WHERE {where}
            ORDER BY logical_size DESC, entry_id ASC
            LIMIT @pageSize OFFSET @offset;
            """,
            new { scanId, ext = normExt, minBytes, pageSize, offset }).ConfigureAwait(false);

        return new PagedResult<EntryView>(rows.Select(ScanSessionMapper.ToEntryView).ToList(), total, page, pageSize);
    }

    public async Task<IReadOnlyList<EntryView>> GetHotspotFoldersAsync(long scanId, int top = 10, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanId AND is_directory = 1 AND direct_file_bytes > 0
            ORDER BY direct_file_bytes DESC
            LIMIT @top;
            """,
            new { scanId, top = Math.Max(1, top) }).ConfigureAwait(false);

        return rows.Select(ScanSessionMapper.ToEntryView).ToList();
    }

    public async Task<IReadOnlyList<BreadcrumbItem>> GetBreadcrumbAsync(long scanId, long entryId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<BreadcrumbRow>(
            """
            WITH RECURSIVE trail(entry_id, parent_entry_id, name, depth) AS (
                SELECT entry_id, parent_entry_id, name, 0
                FROM file_entries
                WHERE scan_session_id = @scanId AND entry_id = @entryId
                UNION ALL
                SELECT p.entry_id, p.parent_entry_id, p.name, t.depth + 1
                FROM file_entries p
                JOIN trail t ON p.entry_id = t.parent_entry_id
                WHERE p.scan_session_id = @scanId
            )
            SELECT entry_id, name FROM trail ORDER BY depth DESC;
            """,
            new { scanId, entryId }).ConfigureAwait(false);

        return rows.Select(r => new BreadcrumbItem(r.EntryId, r.Name)).ToList();
    }

    public async Task<ListedFileStats> GetListedFileStatsAsync(long scanId, long parentEntryId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var row = await conn.QueryFirstOrDefaultAsync<ListedStatsRow>(
            """
            SELECT COUNT(*) AS count,
                   COALESCE(SUM(CASE WHEN (flags & 4) = 0 THEN logical_size ELSE 0 END), 0) AS logical_bytes,
                   COALESCE(SUM(CASE WHEN (flags & 4) = 0 THEN allocated_size ELSE 0 END), 0) AS allocated_bytes
            FROM file_entries
            WHERE scan_session_id = @scanId AND parent_entry_id = @parentEntryId AND is_directory = 0;
            """,
            new { scanId, parentEntryId }).ConfigureAwait(false);

        return row is null ? new ListedFileStats(0, 0, 0) : new ListedFileStats(row.Count, row.LogicalBytes, row.AllocatedBytes);
    }

    public async Task<IReadOnlyList<RebuildableArtifactMatch>> GetRebuildableArtifactsAsync(
        long scanId,
        long minAllocatedBytes = 10L * 1024 * 1024,
        int maxResults = 250,
        CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        var dirRows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanId AND is_directory = 1 AND allocated_size >= @minBytes
            ORDER BY allocated_size DESC
            LIMIT 4000;
            """,
            new { scanId, minBytes = Math.Max(0, minAllocatedBytes) }).ConfigureAwait(false);

        var vdiskRows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanId AND is_directory = 0
              AND extension IN ('vhdx', 'vhd')
              AND allocated_size >= @minBytes
            ORDER BY allocated_size DESC
            LIMIT 500;
            """,
            new { scanId, minBytes = Math.Max(0, minAllocatedBytes) }).ConfigureAwait(false);

        var siblingRows = await conn.QueryAsync<SiblingRow>(
            """
            SELECT parent_entry_id, lower(name) AS lower_name
            FROM file_entries
            WHERE scan_session_id = @scanId AND is_directory = 1
              AND parent_entry_id IS NOT NULL
              AND lower(name) IN ('bin', 'obj');
            """,
            new { scanId }).ConfigureAwait(false);

        var siblings = new HashSet<(long, string)>();
        foreach (var s in siblingRows)
        {
            siblings.Add((s.ParentEntryId, s.LowerName));
        }

        var candidates = new List<EntryView>();
        foreach (var r in dirRows)
        {
            candidates.Add(ScanSessionMapper.ToEntryView(r));
        }

        foreach (var r in vdiskRows)
        {
            candidates.Add(ScanSessionMapper.ToEntryView(r));
        }

        var matches = RebuildableArtifactDetector.DetectAndDeduplicate(candidates, siblings);
        return matches.Take(Math.Max(1, maxResults)).ToList();
    }

    public async Task<PagedResult<EntryView>> SearchEntriesAsync(SearchEntriesQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 10, 1000);
        var offset = (page - 1) * pageSize;

        var conditions = new List<string> { "scan_session_id = @scanId" };
        var parameters = new DynamicParameters();
        parameters.Add("scanId", query.ScanId);
        parameters.Add("pageSize", pageSize);
        parameters.Add("offset", offset);

        if (query.IsDirectory.HasValue)
        {
            conditions.Add("is_directory = @isDir");
            parameters.Add("isDir", query.IsDirectory.Value ? 1 : 0);
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            conditions.Add("(name LIKE @search OR full_path LIKE @search)");
            parameters.Add("search", $"%{query.SearchText.Trim()}%");
        }

        if (!string.IsNullOrWhiteSpace(query.Extension))
        {
            var normExt = query.Extension.Trim().TrimStart('.').ToLowerInvariant();
            if (normExt is "(none)" or "(no ext)" or "none")
            {
                conditions.Add("(extension IS NULL OR extension = '' OR extension = '(none)')");
            }
            else
            {
                conditions.Add("extension = @ext");
                parameters.Add("ext", normExt);
            }
        }

        if (query.MinBytes > 0)
        {
            conditions.Add("allocated_size >= @minBytes");
            parameters.Add("minBytes", query.MinBytes);
        }

        if (query.MaxBytes.HasValue)
        {
            conditions.Add("allocated_size <= @maxBytes");
            parameters.Add("maxBytes", query.MaxBytes.Value);
        }

        if (query.ModifiedBeforeUtc.HasValue)
        {
            var utc = query.ModifiedBeforeUtc.Value.Kind == DateTimeKind.Utc
                ? query.ModifiedBeforeUtc.Value
                : query.ModifiedBeforeUtc.Value.ToUniversalTime();
            conditions.Add("modified_at IS NOT NULL AND modified_at <= @modBefore");
            parameters.Add("modBefore", new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds());
        }

        if (query.ModifiedAfterUtc.HasValue)
        {
            var utc = query.ModifiedAfterUtc.Value.Kind == DateTimeKind.Utc
                ? query.ModifiedAfterUtc.Value
                : query.ModifiedAfterUtc.Value.ToUniversalTime();
            conditions.Add("modified_at IS NOT NULL AND modified_at >= @modAfter");
            parameters.Add("modAfter", new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds());
        }

        var orderCol = query.SortBy switch
        {
            EntrySortField.LogicalSize => "logical_size",
            EntrySortField.FileCount => "file_count",
            EntrySortField.Modified => "modified_at",
            EntrySortField.Name => "name COLLATE NOCASE",
            _ => "allocated_size"
        };
        var dir = query.Descending ? "DESC" : "ASC";
        var where = string.Join(" AND ", conditions);

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var total = await conn.ExecuteScalarAsync<long>(
            $"SELECT COUNT(*) FROM file_entries WHERE {where};",
            parameters).ConfigureAwait(false);

        var rows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            $"""
            SELECT * FROM file_entries
            WHERE {where}
            ORDER BY {orderCol} {dir}, entry_id ASC
            LIMIT @pageSize OFFSET @offset;
            """,
            parameters).ConfigureAwait(false);

        return new PagedResult<EntryView>(rows.Select(ScanSessionMapper.ToEntryView).ToList(), total, page, pageSize);
    }

    public async Task<DriveGrowthReport> GetFolderGrowthAsync(
        string rootPath,
        long minDeltaBytes = 25L * 1024 * 1024,
        int maxResults = 200,
        CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var driveLetter = PathUtil.GetDriveRoot(rootPath);
        if (string.IsNullOrEmpty(driveLetter))
        {
            driveLetter = PathUtil.Normalize(rootPath);
        }

        var sessionRows = (await conn.QueryAsync<ScanSessionMapper.ScanSessionRow>(
            """
            SELECT s.*, d.drive_letter
            FROM scan_sessions s
            JOIN drives d ON d.id = s.drive_id
            WHERE d.drive_letter = @driveLetter AND s.status = 'Completed'
            ORDER BY s.started_at DESC, s.id DESC
            LIMIT 2;
            """,
            new { driveLetter }).ConfigureAwait(false)).ToList();

        var latest = sessionRows.Count >= 1 ? ScanSessionMapper.ToModel(sessionRows[0]) : null;
        var previous = sessionRows.Count >= 2 ? ScanSessionMapper.ToModel(sessionRows[1]) : null;

        if (latest is null || previous is null)
        {
            return new DriveGrowthReport(
                driveLetter,
                latest,
                previous,
                HasComparison: false,
                NetDeltaBytes: 0,
                NetDeltaPercent: null,
                TotalTrackedGrowthBytes: 0,
                TotalTrackedShrinkBytes: 0,
                SnapshotFolderCountLatest: 0,
                SnapshotFolderCountPrevious: 0,
                GrowingFolders: [],
                ShrinkingFolders: []);
        }

        var latestRows = (await conn.QueryAsync<FolderSnapshotRow>(
            """
            SELECT full_path, name, allocated_size, logical_size, file_count, modified_at
            FROM folder_snapshots
            WHERE scan_session_id = @scanId;
            """,
            new { scanId = latest.Id }).ConfigureAwait(false)).ToList();

        var previousRows = (await conn.QueryAsync<FolderSnapshotRow>(
            """
            SELECT full_path, name, allocated_size, logical_size, file_count, modified_at
            FROM folder_snapshots
            WHERE scan_session_id = @scanId;
            """,
            new { scanId = previous.Id }).ConfigureAwait(false)).ToList();

        static FolderSnapshotEntry ToSnapshot(FolderSnapshotRow r) => new(
            r.FullPath,
            r.Name,
            r.AllocatedSize,
            r.LogicalSize,
            r.FileCount,
            r.ModifiedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(r.ModifiedAt.Value).UtcDateTime : null);

        var latestEntries = latestRows.Select(ToSnapshot).ToList();
        var previousEntries = previousRows.Select(ToSnapshot).ToList();

        var (growing, shrinking) = FolderGrowthAnalyzer.Analyze(
            previousEntries,
            latestEntries,
            minDeltaBytes,
            maxResults);

        var netDelta = latest.TotalAllocatedBytes - previous.TotalAllocatedBytes;
        double? netPct = previous.TotalAllocatedBytes > 0
            ? (double)netDelta / previous.TotalAllocatedBytes * 100.0
            : null;

        var totalGrowth = growing.Sum(g => g.DeltaBytes);
        var totalShrink = shrinking.Sum(s => s.DeltaBytes);

        return new DriveGrowthReport(
            driveLetter,
            latest,
            previous,
            HasComparison: true,
            NetDeltaBytes: netDelta,
            NetDeltaPercent: netPct,
            TotalTrackedGrowthBytes: totalGrowth,
            TotalTrackedShrinkBytes: totalShrink,
            SnapshotFolderCountLatest: latestEntries.Count,
            SnapshotFolderCountPrevious: previousEntries.Count,
            GrowingFolders: growing,
            ShrinkingFolders: shrinking);
    }

    public async Task<long?> FindEntryIdByPathAsync(long scanId, string fullPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        var norm = PathUtil.Normalize(fullPath);
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await conn.ExecuteScalarAsync<long?>(
            """
            SELECT entry_id FROM file_entries
            WHERE scan_session_id = @scanId AND full_path = @fullPath COLLATE NOCASE
            LIMIT 1;
            """,
            new { scanId, fullPath = norm }).ConfigureAwait(false);
    }

    private sealed class FolderSnapshotRow
    {
        public string FullPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long AllocatedSize { get; set; }
        public long LogicalSize { get; set; }
        public long FileCount { get; set; }
        public long? ModifiedAt { get; set; }
    }

    private sealed class SiblingRow
    {
        public long ParentEntryId { get; set; }
        public string LowerName { get; set; } = string.Empty;
    }

    private sealed class CategoryRow
    {
        public string Category { get; set; } = string.Empty;
        public long FileCount { get; set; }
        public long LogicalBytes { get; set; }
        public long AllocatedBytes { get; set; }
    }

    private sealed class BreadcrumbRow
    {
        public long EntryId { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class ListedStatsRow
    {
        public long Count { get; set; }
        public long LogicalBytes { get; set; }
        public long AllocatedBytes { get; set; }
    }
}

public sealed class SqliteScanHistoryService : IScanHistoryService
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteScanHistoryService(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<PagedResult<ScanSessionInfo>> GetSessionsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 500);
        var offset = (page - 1) * pageSize;

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var total = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM scan_sessions;").ConfigureAwait(false);
        var rows = await conn.QueryAsync<ScanSessionMapper.ScanSessionRow>(
            """
            SELECT s.*, d.drive_letter
            FROM scan_sessions s
            JOIN drives d ON d.id = s.drive_id
            ORDER BY s.started_at DESC
            LIMIT @pageSize OFFSET @offset;
            """,
            new { pageSize, offset }).ConfigureAwait(false);

        return new PagedResult<ScanSessionInfo>(rows.Select(ScanSessionMapper.ToModel).ToList(), total, page, pageSize);
    }

    public async Task<PagedResult<ScanIssue>> GetIssuesAsync(long scanId, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 500);
        var offset = (page - 1) * pageSize;

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var total = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM scan_issues WHERE scan_session_id = @scanId;",
            new { scanId }).ConfigureAwait(false);

        var rows = await conn.QueryAsync<IssueRow>(
            """
            SELECT path, kind, message, occurred_at
            FROM scan_issues
            WHERE scan_session_id = @scanId
            ORDER BY id ASC
            LIMIT @pageSize OFFSET @offset;
            """,
            new { scanId, pageSize, offset }).ConfigureAwait(false);

        var items = rows.Select(r =>
        {
            DateTimeOffset? occurred = DateTimeOffset.TryParse(r.OccurredAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                ? dto
                : null;
            return new ScanIssue(r.Path, (ScanIssueKind)r.Kind, r.Message ?? string.Empty, occurred);
        }).ToList();

        return new PagedResult<ScanIssue>(items, total, page, pageSize);
    }

    public async Task DeleteSessionAsync(long scanId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("DELETE FROM scan_sessions WHERE id = @scanId;", new { scanId }).ConfigureAwait(false);
    }

    private sealed class IssueRow
    {
        public string Path { get; set; } = string.Empty;
        public int Kind { get; set; }
        public string? Message { get; set; }
        public string? OccurredAt { get; set; }
    }
}

public sealed class SqliteDatabaseMaintenance : IDatabaseMaintenance
{
    private readonly SqliteConnectionFactory _factory;

    public string DatabasePath => _factory.DatabasePath;

    public SqliteDatabaseMaintenance(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public long GetDatabaseSizeBytes()
    {
        long total = 0;
        foreach (var path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                {
                    total += new FileInfo(path).Length;
                }
            }
            catch
            {
                // Ignore transient errors.
            }
        }

        return total;
    }

    public Task CompactAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        SqliteConnection.ClearAllPools();

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _factory.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        using (var conn = new SqliteConnection(csb.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 120;
            // Temporarily switch from WAL to DELETE journal mode before VACUUM so SQLite
            // flushes and removes -wal/-shm instead of duplicating the entire DB into -wal.
            cmd.CommandText = """
                PRAGMA busy_timeout = 10000;
                PRAGMA wal_checkpoint(TRUNCATE);
                PRAGMA journal_mode = DELETE;
                VACUUM;
                PRAGMA journal_mode = WAL;
                PRAGMA wal_checkpoint(TRUNCATE);
                """;
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }, ct);
}
