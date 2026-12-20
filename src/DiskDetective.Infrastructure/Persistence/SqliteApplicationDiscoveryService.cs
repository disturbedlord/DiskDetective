using Dapper;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Persistence;

public sealed class SqliteApplicationDiscoveryService : IApplicationDiscoveryService
{
    private const long MinCandidateDirBytes = 5L * 1024 * 1024; // 5 MB
    private const int MaxCandidateDirs = 8000;
    private const int MaxCandidateVdisks = 500;

    private readonly SqliteConnectionFactory _factory;
    private readonly IInstalledAppsProvider _appsProvider;
    private readonly ILogger<SqliteApplicationDiscoveryService> _logger;

    public SqliteApplicationDiscoveryService(
        SqliteConnectionFactory factory,
        IInstalledAppsProvider appsProvider,
        ILogger<SqliteApplicationDiscoveryService> logger)
    {
        _factory = factory;
        _appsProvider = appsProvider;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ApplicationStorageProfile>> DiscoverAsync(
        long scanSessionId,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            var cached = await LoadCachedProfilesAsync(scanSessionId, ct).ConfigureAwait(false);
            if (cached.Count > 0)
            {
                return cached;
            }
        }

        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        var dirRows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanSessionId AND is_directory = 1 AND allocated_size >= @minBytes
            ORDER BY allocated_size DESC
            LIMIT @limit;
            """,
            new { scanSessionId, minBytes = MinCandidateDirBytes, limit = MaxCandidateDirs }).ConfigureAwait(false);

        var vdiskRows = await conn.QueryAsync<ScanSessionMapper.FileEntryRow>(
            """
            SELECT * FROM file_entries
            WHERE scan_session_id = @scanSessionId AND is_directory = 0
              AND extension IN ('vhdx', 'vhd')
              AND allocated_size >= @minBytes
            ORDER BY allocated_size DESC
            LIMIT @limit;
            """,
            new { scanSessionId, minBytes = MinCandidateDirBytes, limit = MaxCandidateVdisks }).ConfigureAwait(false);

        var siblingRows = await conn.QueryAsync<SiblingRow>(
            """
            SELECT parent_entry_id, lower(name) AS lower_name
            FROM file_entries
            WHERE scan_session_id = @scanSessionId AND is_directory = 1
              AND parent_entry_id IS NOT NULL
              AND lower(name) IN ('bin', 'obj');
            """,
            new { scanSessionId }).ConfigureAwait(false);

        var siblings = new HashSet<(long ParentEntryId, string LowerName)>();
        foreach (var s in siblingRows)
        {
            siblings.Add((s.ParentEntryId, s.LowerName));
        }

        var candidates = new List<EntryView>();
        foreach (var r in dirRows) candidates.Add(ScanSessionMapper.ToEntryView(r));
        foreach (var r in vdiskRows) candidates.Add(ScanSessionMapper.ToEntryView(r));

        var installedApps = await Task.Run(() => _appsProvider.GetInstalledApps(), ct).ConfigureAwait(false);
        var profiles = ApplicationStorageAnalyzer.Analyze(candidates, siblings, installedApps);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM application_storage WHERE scan_session_id = @scanId;";
            del.Parameters.AddWithValue("@scanId", scanSessionId);
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO application_storage (
                    scan_session_id, application_name, kind, publisher, version,
                    entry_id, path, role, allocated_bytes, logical_bytes, file_count,
                    modified_at, is_virtual_disk, is_directory, cleanup_possibility,
                    recommended_method, suggested_command, virtual_disk_guidance, last_scanned_at
                ) VALUES (
                    @scanId, @appName, @kind, @publisher, @version,
                    @entryId, @path, @role, @allocated, @logical, @fileCount,
                    @modifiedAt, @isVdisk, @isDir, @cleanupPoss,
                    @recMethod, @cmd, @vdiskGuidance, @lastScannedAt
                );
                """;

            var pScanId = ins.Parameters.Add("@scanId", SqliteType.Integer);
            var pName = ins.Parameters.Add("@appName", SqliteType.Text);
            var pKind = ins.Parameters.Add("@kind", SqliteType.Integer);
            var pPub = ins.Parameters.Add("@publisher", SqliteType.Text);
            var pVer = ins.Parameters.Add("@version", SqliteType.Text);
            var pEntry = ins.Parameters.Add("@entryId", SqliteType.Integer);
            var pPath = ins.Parameters.Add("@path", SqliteType.Text);
            var pRole = ins.Parameters.Add("@role", SqliteType.Text);
            var pAlloc = ins.Parameters.Add("@allocated", SqliteType.Integer);
            var pLog = ins.Parameters.Add("@logical", SqliteType.Integer);
            var pFiles = ins.Parameters.Add("@fileCount", SqliteType.Integer);
            var pMod = ins.Parameters.Add("@modifiedAt", SqliteType.Integer);
            var pVdisk = ins.Parameters.Add("@isVdisk", SqliteType.Integer);
            var pDir = ins.Parameters.Add("@isDir", SqliteType.Integer);
            var pPoss = ins.Parameters.Add("@cleanupPoss", SqliteType.Text);
            var pMethod = ins.Parameters.Add("@recMethod", SqliteType.Text);
            var pCmd = ins.Parameters.Add("@cmd", SqliteType.Text);
            var pGuide = ins.Parameters.Add("@vdiskGuidance", SqliteType.Text);
            var pScanned = ins.Parameters.Add("@lastScannedAt", SqliteType.Integer);

            pScanId.Value = scanSessionId;
            pScanned.Value = nowMs;

            foreach (var profile in profiles)
            {
                pName.Value = profile.ApplicationName;
                pKind.Value = (int)profile.Kind;
                pPub.Value = profile.Publisher is null ? DBNull.Value : profile.Publisher;
                pVer.Value = profile.Version is null ? DBNull.Value : profile.Version;
                pPoss.Value = profile.CleanupPossibility;
                pMethod.Value = profile.RecommendedCleanupMethod;
                pCmd.Value = profile.SuggestedCommand is null ? DBNull.Value : profile.SuggestedCommand;
                pGuide.Value = profile.VirtualDiskGuidance is null ? DBNull.Value : profile.VirtualDiskGuidance;

                foreach (var loc in profile.Locations)
                {
                    pEntry.Value = loc.EntryId.HasValue ? loc.EntryId.Value : DBNull.Value;
                    pPath.Value = loc.FullPath;
                    pRole.Value = loc.Role;
                    pAlloc.Value = loc.AllocatedBytes;
                    pLog.Value = loc.LogicalBytes;
                    pFiles.Value = loc.FileCount;
                    pMod.Value = loc.ModifiedUtc.HasValue
                        ? new DateTimeOffset(DateTime.SpecifyKind(loc.ModifiedUtc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                        : DBNull.Value;
                    pVdisk.Value = loc.IsVirtualDisk ? 1 : 0;
                    pDir.Value = loc.IsDirectory ? 1 : 0;
                    await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        _logger.LogInformation("Discovered {Count} application/dev profiles for scan {ScanId}.", profiles.Count, scanSessionId);
        return profiles;
    }

    public async Task<ApplicationStorageSummary> GetSummaryAsync(long scanSessionId, CancellationToken ct = default)
    {
        var profiles = await DiscoverAsync(scanSessionId, forceRefresh: false, ct).ConfigureAwait(false);
        var dev = profiles.Where(p => p.Kind is ApplicationKind.DevEnvironment or ApplicationKind.AiAndRuntime).ToList();
        var vdiskBytes = profiles.SelectMany(p => p.Locations).Where(l => l.IsVirtualDisk).Sum(l => l.AllocatedBytes);

        return new ApplicationStorageSummary(
            scanSessionId,
            profiles.Count,
            dev.Count,
            profiles.Sum(p => p.TotalAllocatedBytes),
            dev.Sum(p => p.TotalAllocatedBytes),
            vdiskBytes,
            DateTime.UtcNow);
    }

    private async Task<IReadOnlyList<ApplicationStorageProfile>> LoadCachedProfilesAsync(long scanSessionId, CancellationToken ct)
    {
        await using var conn = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = (await conn.QueryAsync<AppStorageRow>(
            """
            SELECT * FROM application_storage
            WHERE scan_session_id = @scanSessionId
            ORDER BY application_name ASC, allocated_bytes DESC;
            """,
            new { scanSessionId }).ConfigureAwait(false)).ToList();

        if (rows.Count == 0) return [];

        return rows
            .GroupBy(r => r.ApplicationName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                var locs = g.Select(r => new ApplicationStorageLocation(
                    r.EntryId,
                    r.Path,
                    r.Role,
                    r.AllocatedBytes,
                    r.LogicalBytes,
                    r.FileCount,
                    r.ModifiedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(r.ModifiedAt.Value).UtcDateTime : null,
                    r.IsVirtualDisk != 0,
                    r.IsDirectory != 0)).OrderByDescending(l => l.AllocatedBytes).ToList();

                return new ApplicationStorageProfile(
                    first.ApplicationName,
                    (ApplicationKind)first.Kind,
                    first.Publisher,
                    first.Version,
                    locs.Sum(l => l.AllocatedBytes),
                    locs.Sum(l => l.LogicalBytes),
                    locs.Sum(l => l.FileCount),
                    locs.Where(l => l.ModifiedUtc.HasValue).Select(l => l.ModifiedUtc).Max(),
                    locs.Any(l => l.IsVirtualDisk),
                    first.CleanupPossibility,
                    first.RecommendedMethod,
                    first.SuggestedCommand,
                    first.VirtualDiskGuidance,
                    locs);
            })
            .OrderByDescending(p => p.TotalAllocatedBytes)
            .ToList();
    }

    private sealed class AppStorageRow
    {
        public string ApplicationName { get; set; } = string.Empty;
        public int Kind { get; set; }
        public string? Publisher { get; set; }
        public string? Version { get; set; }
        public long? EntryId { get; set; }
        public string Path { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public long AllocatedBytes { get; set; }
        public long LogicalBytes { get; set; }
        public long FileCount { get; set; }
        public long? ModifiedAt { get; set; }
        public int IsVirtualDisk { get; set; }
        public int IsDirectory { get; set; }
        public string CleanupPossibility { get; set; } = string.Empty;
        public string RecommendedMethod { get; set; } = string.Empty;
        public string? SuggestedCommand { get; set; }
        public string? VirtualDiskGuidance { get; set; }
    }

    private sealed class SiblingRow
    {
        public long ParentEntryId { get; set; }
        public string LowerName { get; set; } = string.Empty;
    }
}
