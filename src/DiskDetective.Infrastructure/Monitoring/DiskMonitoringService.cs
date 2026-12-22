using System.Collections.Concurrent;
using System.Globalization;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.Windows;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Monitoring;

public sealed class DiskMonitoringService : IDiskMonitoringService, IDisposable
{
    private const int MaxTrackedFileSizes = 50_000;
    private const int MaxFileChangeEvents = 250_000;
    private const int MaxProcessActivityRows = 50_000;
    private const int FlushIntervalMs = 2_000;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan AlertCooldown = TimeSpan.FromMinutes(30);
    private DateTimeOffset _lastPruneUtc = DateTimeOffset.MinValue;

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<DiskMonitoringService> _logger;
    private readonly string _excludedSelfDir;
    private readonly string _excludedAppDir;

    private readonly object _stateLock = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentQueue<FileChangeRecord> _pendingEvents = new();
    private readonly ConcurrentDictionary<string, long> _knownFileSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentActiveFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastSnapshotUsedByDrive = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _alertCooldowns = new(StringComparer.OrdinalIgnoreCase);

    private Timer? _flushTimer;
    private Timer? _snapshotTimer;
    private Timer? _livePollTimer;
    private int _isFlushing;
    private int _isSnapshotting;
    private int _isLivePolling;
    private long _eventsCapturedSession;
    private int _unacknowledgedAlerts;
    private MonitoringState _state = MonitoringState.Stopped;
    private MonitoringEngineKind _engine = MonitoringEngineKind.FileSystemWatcherAndSnapshots;
    private List<string> _monitoredTargets = new();
    private bool _usnJournalActive;
    private string? _usnLimitationNote;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _lastSnapshotAt;
    private bool _disposed;

    public event EventHandler<MonitoringStatusSnapshot>? StatusChanged;
    public event EventHandler<DiskAlertRecord>? AlertRaised;
    public event EventHandler<int>? ChangesPersisted;

    public MonitoringStatusSnapshot Status
    {
        get
        {
            lock (_stateLock)
            {
                return BuildStatusUnsafe();
            }
        }
    }

    public DiskMonitoringService(
        SqliteConnectionFactory connectionFactory,
        ISettingsService settingsService,
        ILogger<DiskMonitoringService> logger)
    {
        _connectionFactory = connectionFactory;
        _settingsService = settingsService;
        _logger = logger;

        var dbDir = Path.GetDirectoryName(connectionFactory.DatabasePath);
        _excludedSelfDir = string.IsNullOrWhiteSpace(dbDir)
            ? string.Empty
            : PathUtil.Normalize(dbDir);
        _excludedAppDir = string.IsNullOrWhiteSpace(AppContext.BaseDirectory)
            ? string.Empty
            : PathUtil.Normalize(AppContext.BaseDirectory);
    }

    public async Task StartAsync(IReadOnlyList<string>? pathsToWatch = null, CancellationToken ct = default)
    {
        await StopAsync(ct).ConfigureAwait(false);

        var targets = ResolveWatchTargets(pathsToWatch);
        if (targets.Count == 0)
        {
            _logger.LogWarning("No ready drives or directories available to monitor.");
            return;
        }

        // Probe USN Change Journal on drive targets (honest fallback to FileSystemWatcher + Snapshots when non-admin).
        var anyUsn = false;
        string? limitationNote = null;
        foreach (var target in targets)
        {
            var driveRoot = PathUtil.GetDriveRoot(target);
            var probe = WindowsUsnJournalProbe.Probe(driveRoot);
            if (probe.IsAvailable)
            {
                anyUsn = true;
            }
            else if (limitationNote is null && !string.IsNullOrWhiteSpace(probe.LimitationNote))
            {
                limitationNote = probe.LimitationNote;
            }
        }

        var createdWatchers = new List<FileSystemWatcher>();
        var activeTargets = new List<string>();
        foreach (var target in targets)
        {
            if (!Directory.Exists(target))
            {
                continue;
            }

            try
            {
                var watcher = CreateWatcher(target);
                createdWatchers.Add(watcher);
                activeTargets.Add(target);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to attach FileSystemWatcher to {Target}.", target);
            }
        }

        if (createdWatchers.Count == 0)
        {
            return;
        }

        var settings = _settingsService.Current;
        var intervalMs = Math.Max(1, settings.SnapshotIntervalMinutes) * 60_000;

        lock (_stateLock)
        {
            _watchers.AddRange(createdWatchers);
            _monitoredTargets = activeTargets;
            _usnJournalActive = anyUsn;
            _usnLimitationNote = anyUsn
                ? "NTFS USN Journal detected (elevated). Capturing live changes with FileSystemWatcher + periodic snapshots."
                : limitationNote ?? "Standard user mode: using FileSystemWatcher + periodic snapshots.";
            _engine = anyUsn
                ? MonitoringEngineKind.UsnJournalAndWatcher
                : MonitoringEngineKind.FileSystemWatcherAndSnapshots;
            _state = MonitoringState.Running;
            _startedAt = DateTimeOffset.UtcNow;
            Interlocked.Exchange(ref _eventsCapturedSession, 0);

            _flushTimer = new Timer(_ => _ = FlushPendingEventsAsync(), null, FlushIntervalMs, FlushIntervalMs);
            _snapshotTimer = new Timer(_ => _ = RunPeriodicSnapshotAsync(), null, intervalMs, intervalMs);
            _livePollTimer = new Timer(_ => _ = PollActiveFilesAndDriveDeltaAsync(), null, 3_000, 3_000);
        }

        foreach (var watcher in createdWatchers)
        {
            watcher.EnableRaisingEvents = true;
        }

        try
        {
            await PruneExpiredDataAsync(settings.MonitoringRetentionDays, ct).ConfigureAwait(false);
            await RunPeriodicSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Initial monitoring snapshot/prune encountered an error.");
        }

        await RefreshUnacknowledgedCountAsync(ct).ConfigureAwait(false);
        RaiseStatusChanged();
        _logger.LogInformation("Disk monitoring started for {Targets} (Engine={Engine}).",
            string.Join(", ", activeTargets), _engine);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        List<FileSystemWatcher> toDispose;
        Timer? flushTimer;
        Timer? snapshotTimer;
        Timer? livePollTimer;

        lock (_stateLock)
        {
            toDispose = new List<FileSystemWatcher>(_watchers);
            _watchers.Clear();
            flushTimer = _flushTimer;
            _flushTimer = null;
            snapshotTimer = _snapshotTimer;
            _snapshotTimer = null;
            livePollTimer = _livePollTimer;
            _livePollTimer = null;
            _state = MonitoringState.Stopped;
            _startedAt = null;
        }

        foreach (var w in toDispose)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch
            {
            }
        }

        if (livePollTimer is not null)
        {
            await livePollTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (flushTimer is not null)
        {
            await flushTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (snapshotTimer is not null)
        {
            await snapshotTimer.DisposeAsync().ConfigureAwait(false);
        }

        await FlushPendingEventsAsync(ct).ConfigureAwait(false);
        RaiseStatusChanged();
    }

    public void Pause()
    {
        lock (_stateLock)
        {
            if (_state != MonitoringState.Running)
            {
                return;
            }

            foreach (var w in _watchers)
            {
                try { w.EnableRaisingEvents = false; } catch { }
            }

            _state = MonitoringState.Paused;
        }

        RaiseStatusChanged();
    }

    public void Resume()
    {
        lock (_stateLock)
        {
            if (_state != MonitoringState.Paused)
            {
                return;
            }

            foreach (var w in _watchers)
            {
                try { w.EnableRaisingEvents = true; } catch { }
            }

            _state = MonitoringState.Running;
        }

        RaiseStatusChanged();
    }

    public async Task<StorageSnapshotRecord?> CaptureSnapshotNowAsync(string driveRoot, CancellationToken ct = default)
    {
        var normalizedRoot = PathUtil.GetDriveRoot(driveRoot);
        if (string.IsNullOrWhiteSpace(normalizedRoot))
        {
            return null;
        }

        DriveInfo driveInfo;
        try
        {
            driveInfo = new DriveInfo(normalizedRoot);
            if (!driveInfo.IsReady)
            {
                return null;
            }
        }
        catch
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var total = driveInfo.TotalSize;
        var free = driveInfo.AvailableFreeSpace;
        var used = Math.Max(0, total - free);

        long id;
        await using (var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO storage_snapshots (drive_root, timestamp, total_bytes, used_bytes, free_bytes)
                VALUES ($drive, $ts, $total, $used, $free);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$drive", normalizedRoot);
            cmd.Parameters.AddWithValue("$ts", now.ToString("O"));
            cmd.Parameters.AddWithValue("$total", total);
            cmd.Parameters.AddWithValue("$used", used);
            cmd.Parameters.AddWithValue("$free", free);

            id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }

        var record = new StorageSnapshotRecord(id, normalizedRoot, now, total, used, free);
        _lastSnapshotUsedByDrive[normalizedRoot] = used;
        lock (_stateLock)
        {
            _lastSnapshotAt = now;
        }

        await EvaluateAndPersistAlertsAsync(record, ct).ConfigureAwait(false);
        RaiseStatusChanged();
        return record;
    }

    public async Task<IReadOnlyList<StorageSnapshotRecord>> GetTimelineAsync(string driveRoot, TimeSpan window, CancellationToken ct = default)
    {
        var normalizedRoot = PathUtil.GetDriveRoot(driveRoot);
        var since = DateTimeOffset.UtcNow - window;
        var list = new List<StorageSnapshotRecord>();

        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, drive_root, timestamp, total_bytes, used_bytes, free_bytes
            FROM storage_snapshots
            WHERE drive_root = $drive AND timestamp >= $since
            ORDER BY timestamp ASC;
            """;
        cmd.Parameters.AddWithValue("$drive", normalizedRoot);
        cmd.Parameters.AddWithValue("$since", since.ToString("O"));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new StorageSnapshotRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5)));
        }

        return list;
    }

    public async Task<GrowthRateSummary> GetGrowthRateAsync(string driveRoot, CancellationToken ct = default)
    {
        var normalizedRoot = PathUtil.GetDriveRoot(driveRoot);
        var timeline = await GetTimelineAsync(normalizedRoot, TimeSpan.FromHours(24), ct).ConfigureAwait(false);
        if (timeline.Count == 0)
        {
            return new GrowthRateSummary(normalizedRoot, null, null, 0, null);
        }

        var latest = timeline[^1];
        long? growth24h = timeline.Count >= 2 ? latest.UsedBytes - timeline[0].UsedBytes : null;

        var hourCutoff = latest.Timestamp - TimeSpan.FromHours(1);
        var hourBaseline = timeline.FirstOrDefault(p => p.Timestamp >= hourCutoff);
        long? growth1h = hourBaseline is not null && hourBaseline.Id != latest.Id
            ? latest.UsedBytes - hourBaseline.UsedBytes
            : null;

        return new GrowthRateSummary(normalizedRoot, growth1h, growth24h, timeline.Count, latest);
    }

    public async Task<IReadOnlyList<FileChangeRecord>> GetRecentChangesAsync(
        string? driveRoot,
        int limit = 200,
        long minSizeBytes = 0,
        CancellationToken ct = default)
    {
        await FlushPendingEventsAsync(ct).ConfigureAwait(false);

        var list = new List<FileChangeRecord>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        var hasDrive = !string.IsNullOrWhiteSpace(driveRoot);
        var normalizedDrive = hasDrive ? PathUtil.GetDriveRoot(driveRoot!) : string.Empty;

        cmd.CommandText = $"""
            SELECT id, drive_root, full_path, directory_path, extension, change_type, timestamp,
                   previous_size, current_size, size_delta, source
            FROM file_change_events
            WHERE ($hasDrive = 0 OR drive_root = $drive)
              AND ($minSize <= 0 OR COALESCE(current_size, 0) >= $minSize OR ABS(size_delta) >= $minSize)
            ORDER BY id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$hasDrive", hasDrive ? 1 : 0);
        cmd.Parameters.AddWithValue("$drive", normalizedDrive);
        cmd.Parameters.AddWithValue("$minSize", minSizeBytes);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new FileChangeRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                (DiskChangeType)reader.GetInt32(5),
                DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture),
                reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.GetInt64(9),
                reader.GetString(10)));
        }

        return list;
    }

    public async Task<IReadOnlyList<FolderGrowthStat>> GetTopGrowingFoldersAsync(
        string? driveRoot,
        TimeSpan window,
        int limit = 25,
        CancellationToken ct = default)
    {
        await FlushPendingEventsAsync(ct).ConfigureAwait(false);

        var since = (DateTimeOffset.UtcNow - window).ToString("O");
        var hasDrive = !string.IsNullOrWhiteSpace(driveRoot);
        var normalizedDrive = hasDrive ? PathUtil.GetDriveRoot(driveRoot!) : string.Empty;

        var byDir = new Dictionary<string, (long Net, long Gross, int Events, DateTimeOffset LastTs)>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.directory_path,
                   e.full_path,
                   SUM(e.size_delta) AS net_bytes,
                   SUM(CASE WHEN e.size_delta > 0 THEN e.size_delta ELSE 0 END) AS gross_bytes,
                   COUNT(*) AS event_count,
                   MAX(e.timestamp) AS last_ts
            FROM file_change_events e
            WHERE e.timestamp >= $since
              AND LENGTH(e.directory_path) > 3
              AND ($hasDrive = 0 OR e.drive_root = $drive)
            GROUP BY e.directory_path, e.full_path
            HAVING SUM(e.size_delta) > 0
            ORDER BY net_bytes DESC
            LIMIT 500;
            """;
        cmd.Parameters.AddWithValue("$since", since);
        cmd.Parameters.AddWithValue("$hasDrive", hasDrive ? 1 : 0);
        cmd.Parameters.AddWithValue("$drive", normalizedDrive);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var dirPath = reader.GetString(0);
            var fullPath = reader.GetString(1);
            var netBytes = reader.GetInt64(2);
            var grossBytes = reader.GetInt64(3);
            var eventCount = reader.GetInt32(4);
            var lastTs = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture);

            // Reconcile against live disk state: drop deleted/temp-renamed files and cap
            // each file's reported growth at its actual current size on disk.
            long effectiveNet;
            try
            {
                var fi = new FileInfo(fullPath);
                if (!fi.Exists)
                {
                    continue;
                }

                effectiveNet = Math.Min(netBytes, fi.Length);
                if (effectiveNet <= 0)
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            if (byDir.TryGetValue(dirPath, out var acc))
            {
                byDir[dirPath] = (
                    acc.Net + effectiveNet,
                    acc.Gross + grossBytes,
                    acc.Events + eventCount,
                    lastTs > acc.LastTs ? lastTs : acc.LastTs);
            }
            else
            {
                byDir[dirPath] = (effectiveNet, grossBytes, eventCount, lastTs);
            }
        }

        return byDir
            .OrderByDescending(kvp => kvp.Value.Net)
            .ThenByDescending(kvp => kvp.Value.Events)
            .Take(Math.Clamp(limit, 1, 200))
            .Select(kvp =>
            {
                var dirPath = kvp.Key;
                var name = Path.GetFileName(dirPath.TrimEnd('\\'));
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = dirPath;
                }

                return new FolderGrowthStat(
                    dirPath,
                    name,
                    kvp.Value.Net,
                    kvp.Value.Gross,
                    kvp.Value.Events,
                    kvp.Value.LastTs);
            })
            .ToList();
    }

    public async Task<IReadOnlyList<ExtensionGrowthStat>> GetTopGrowingExtensionsAsync(
        string? driveRoot,
        TimeSpan window,
        int limit = 15,
        CancellationToken ct = default)
    {
        await FlushPendingEventsAsync(ct).ConfigureAwait(false);

        var since = (DateTimeOffset.UtcNow - window).ToString("O");
        var hasDrive = !string.IsNullOrWhiteSpace(driveRoot);
        var normalizedDrive = hasDrive ? PathUtil.GetDriveRoot(driveRoot!) : string.Empty;

        var list = new List<ExtensionGrowthStat>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(NULLIF(extension, ''), '(none)') AS ext,
                   SUM(size_delta) AS net_bytes,
                   COUNT(*) AS event_count
            FROM file_change_events
            WHERE timestamp >= $since
              AND ($hasDrive = 0 OR drive_root = $drive)
            GROUP BY ext
            HAVING SUM(size_delta) > 0
            ORDER BY net_bytes DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$since", since);
        cmd.Parameters.AddWithValue("$hasDrive", hasDrive ? 1 : 0);
        cmd.Parameters.AddWithValue("$drive", normalizedDrive);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ExtensionGrowthStat(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt32(2)));
        }

        return list;
    }

    public async Task<IReadOnlyList<DiskAlertRecord>> GetAlertsAsync(bool unacknowledgedOnly = false, int limit = 100, CancellationToken ct = default)
    {
        var list = new List<DiskAlertRecord>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, drive_root, kind, severity, title, message, target_path, created_at, is_acknowledged
            FROM alert_history
            WHERE ($unackOnly = 0 OR is_acknowledged = 0)
            ORDER BY id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$unackOnly", unacknowledgedOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DiskAlertRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                (DiskAlertKind)reader.GetInt32(2),
                (AlertSeverity)reader.GetInt32(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
                reader.GetInt32(8) != 0));
        }

        return list;
    }

    public async Task AcknowledgeAlertAsync(long alertId, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_history SET is_acknowledged = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", alertId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await RefreshUnacknowledgedCountAsync(ct).ConfigureAwait(false);
        RaiseStatusChanged();
    }

    public async Task AcknowledgeAllAlertsAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_history SET is_acknowledged = 1 WHERE is_acknowledged = 0;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        Interlocked.Exchange(ref _unacknowledgedAlerts, 0);
        RaiseStatusChanged();
    }

    public async Task<int> PruneExpiredDataAsync(int retentionDays, CancellationToken ct = default)
    {
        var days = Math.Max(1, retentionDays);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToString("O");
        var totalRemoved = 0;

        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM storage_snapshots WHERE timestamp < $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            totalRemoved += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM file_change_events WHERE timestamp < $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            totalRemoved += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM alert_history WHERE created_at < $cutoff AND is_acknowledged = 1;";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            totalRemoved += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Enforce hard row cap on file_change_events so heavy builds/downloads cannot bloat the DB.
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM file_change_events
                WHERE id NOT IN (
                    SELECT id FROM file_change_events
                    ORDER BY id DESC
                    LIMIT $maxRows
                );
                """;
            cmd.Parameters.AddWithValue("$maxRows", MaxFileChangeEvents);
            totalRemoved += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Prune old process_activity rows and enforce row cap.
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM process_activity
                WHERE timestamp < $cutoff
                   OR id NOT IN (
                       SELECT id FROM process_activity
                       ORDER BY id DESC
                       LIMIT $maxProcRows
                   );
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            cmd.Parameters.AddWithValue("$maxProcRows", MaxProcessActivityRows);
            totalRemoved += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        _lastPruneUtc = DateTimeOffset.UtcNow;

        if (totalRemoved > 0)
        {
            await using var vac = conn.CreateCommand();
            vac.CommandText = "PRAGMA incremental_vacuum;";
            await vac.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return totalRemoved;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    private List<string> ResolveWatchTargets(IReadOnlyList<string>? pathsToWatch)
    {
        if (pathsToWatch is { Count: > 0 })
        {
            return pathsToWatch
                .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var configured = _settingsService.Current.MonitoredDrives;
        if (configured is { Count: > 0 })
        {
            var valid = configured.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (valid.Count > 0)
            {
                return valid;
            }
        }

        return DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
            .Select(d => d.RootDirectory.FullName)
            .ToList();
    }

    private FileSystemWatcher CreateWatcher(string targetPath)
    {
        var watcher = new FileSystemWatcher(targetPath)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 65_536,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
        };

        watcher.Created += (_, e) => EnqueueChange(e.FullPath, DiskChangeType.Created);
        watcher.Changed += (_, e) => EnqueueChange(e.FullPath, DiskChangeType.Modified);
        watcher.Deleted += (_, e) => EnqueueChange(e.FullPath, DiskChangeType.Deleted);
        watcher.Renamed += (_, e) => EnqueueRename(e.OldFullPath, e.FullPath);
        watcher.Error += (_, e) => _logger.LogWarning(e.GetException(), "FileSystemWatcher buffer error on {Target}.", targetPath);

        return watcher;
    }

    private void EnqueueRename(string oldFullPath, string newFullPath)
    {
        // Cancel out bytes under the old temp/source filename (e.g. .crdownload)
        // and attribute the file's current size to its new filename.
        if (!string.IsNullOrWhiteSpace(oldFullPath))
        {
            EnqueueChange(oldFullPath, DiskChangeType.Deleted);
        }

        EnqueueChange(newFullPath, DiskChangeType.Renamed);
    }

    private void EnqueueChange(string fullPath, DiskChangeType changeType)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        // Ignore OS virtual memory/root system files and Recycle Bin / System Volume Information.
        var fileName = Path.GetFileName(fullPath);
        if (fileName.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("DumpStack.log.tmp", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Exclude Disk Detective's own SQLite/log directory to prevent self-write feedback loops,
        // and optionally exclude its installation/runtime directory when HideSelfFromMonitoring is enabled.
        if (!string.IsNullOrEmpty(_excludedSelfDir) && PathUtil.IsSameOrUnder(fullPath, _excludedSelfDir))
        {
            return;
        }

        if (_settingsService.Current.HideSelfFromMonitoring &&
            !string.IsNullOrEmpty(_excludedAppDir) &&
            PathUtil.IsSameOrUnder(fullPath, _excludedAppDir))
        {
            return;
        }

        var driveRoot = PathUtil.GetDriveRoot(fullPath);
        var dirPath = Path.GetDirectoryName(fullPath) ?? driveRoot;
        var ext = PathUtil.GetExtension(Path.GetFileName(fullPath));

        long? prevSize = _knownFileSizes.TryGetValue(fullPath, out var cached) ? cached : null;
        long? currSize = null;

        if (changeType != DiskChangeType.Deleted)
        {
            try
            {
                var fi = new FileInfo(fullPath);
                if (fi.Exists)
                {
                    currSize = fi.Length;
                    TrackFileSize(fullPath, currSize.Value);
                    if (_recentActiveFiles.Count < 256)
                    {
                        _recentActiveFiles[fullPath] = DateTimeOffset.UtcNow;
                    }
                }
            }
            catch
            {
                // File may be locked or transient; still record the event.
            }
        }
        else
        {
            _knownFileSizes.TryRemove(fullPath, out _);
        }

        long delta = changeType switch
        {
            DiskChangeType.Created => currSize ?? 0,
            DiskChangeType.Deleted => prevSize.HasValue ? -prevSize.Value : 0,
            DiskChangeType.Renamed => (currSize.HasValue && prevSize.HasValue)
                ? currSize.Value - prevSize.Value
                : (currSize ?? 0),
            _ => (currSize.HasValue && prevSize.HasValue)
                ? currSize.Value - prevSize.Value
                : (currSize is >= 1024L * 1024L ? currSize.Value : 0)
        };

        var record = new FileChangeRecord(
            0,
            driveRoot,
            fullPath,
            dirPath,
            ext,
            changeType,
            DateTimeOffset.UtcNow,
            prevSize,
            currSize,
            delta,
            "Watcher");

        _pendingEvents.Enqueue(record);
        Interlocked.Increment(ref _eventsCapturedSession);
    }

    private void TrackFileSize(string path, long size)
    {
        if (_knownFileSizes.Count >= MaxTrackedFileSizes)
        {
            _knownFileSizes.Clear();
        }

        _knownFileSizes[path] = size;
    }

    private async Task PollActiveFilesAndDriveDeltaAsync()
    {
        if (Interlocked.Exchange(ref _isLivePolling, 1) == 1)
        {
            return;
        }

        try
        {
            List<string> drives;
            lock (_stateLock)
            {
                if (_state != MonitoringState.Running)
                {
                    return;
                }

                drives = _monitoredTargets
                    .Select(PathUtil.GetDriveRoot)
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var now = DateTimeOffset.UtcNow;
            var staleCutoff = now - TimeSpan.FromMinutes(10);

            // 1. Poll recently active open files (e.g. .crdownload / .part) whose NTFS Changed event is deferred until handle close.
            foreach (var kv in _recentActiveFiles)
            {
                if (kv.Value < staleCutoff)
                {
                    _recentActiveFiles.TryRemove(kv.Key, out _);
                    continue;
                }

                try
                {
                    var fi = new FileInfo(kv.Key);
                    if (!fi.Exists)
                    {
                        _recentActiveFiles.TryRemove(kv.Key, out _);
                        continue;
                    }

                    var liveLen = fi.Length;
                    if (_knownFileSizes.TryGetValue(kv.Key, out var prevLen) && liveLen != prevLen)
                    {
                        var delta = liveLen - prevLen;
                        TrackFileSize(kv.Key, liveLen);
                        _recentActiveFiles[kv.Key] = now;

                        var driveRoot = PathUtil.GetDriveRoot(kv.Key);
                        var dirPath = Path.GetDirectoryName(kv.Key) ?? driveRoot;
                        var ext = PathUtil.GetExtension(fi.Name);
                        _pendingEvents.Enqueue(new FileChangeRecord(
                            0, driveRoot, kv.Key, dirPath, ext, DiskChangeType.Modified,
                            now, prevLen, liveLen, delta, "LivePoll"));
                        Interlocked.Increment(ref _eventsCapturedSession);
                    }
                }
                catch
                {
                }
            }

            // 2. If any monitored drive's live used space changed by >= 10 MB since last snapshot, capture a live snapshot immediately!
            const long liveSnapshotTriggerBytes = 10L * 1024 * 1024;
            foreach (var drive in drives)
            {
                try
                {
                    var di = new DriveInfo(drive);
                    if (!di.IsReady) continue;
                    var currUsed = Math.Max(0, di.TotalSize - di.AvailableFreeSpace);
                    if (!_lastSnapshotUsedByDrive.TryGetValue(drive, out var lastUsed) ||
                        Math.Abs(currUsed - lastUsed) >= liveSnapshotTriggerBytes)
                    {
                        await CaptureSnapshotNowAsync(drive).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _isLivePolling, 0);
        }
    }

    private async Task FlushPendingEventsAsync(CancellationToken ct = default)
    {
        if (_pendingEvents.IsEmpty || Interlocked.Exchange(ref _isFlushing, 1) == 1)
        {
            return;
        }

        try
        {
            var rawBatch = new List<FileChangeRecord>(256);
            while (rawBatch.Count < 1000 && _pendingEvents.TryDequeue(out var item))
            {
                rawBatch.Add(item);
            }

            if (rawBatch.Count == 0)
            {
                return;
            }

            // Debounce/coalesce bursty duplicate Modified events on the same file within this flush window.
            var batch = new List<FileChangeRecord>(rawBatch.Count);
            var modifiedByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var ev in rawBatch)
            {
                if (ev.ChangeType == DiskChangeType.Modified && modifiedByPath.TryGetValue(ev.FullPath, out var existingIdx))
                {
                    var prev = batch[existingIdx];
                    batch[existingIdx] = prev with
                    {
                        Timestamp = ev.Timestamp,
                        CurrentSize = ev.CurrentSize ?? prev.CurrentSize,
                        SizeDelta = prev.SizeDelta + ev.SizeDelta
                    };
                }
                else
                {
                    if (ev.ChangeType == DiskChangeType.Modified)
                    {
                        modifiedByPath[ev.FullPath] = batch.Count;
                    }

                    batch.Add(ev);
                }
            }

            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO file_change_events
                    (drive_root, full_path, directory_path, extension, change_type, timestamp, previous_size, current_size, size_delta, source)
                VALUES
                    ($drive, $path, $dir, $ext, $type, $ts, $prev, $curr, $delta, $src);
                """;

            var pDrive = cmd.Parameters.Add("$drive", SqliteType.Text);
            var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
            var pDir = cmd.Parameters.Add("$dir", SqliteType.Text);
            var pExt = cmd.Parameters.Add("$ext", SqliteType.Text);
            var pType = cmd.Parameters.Add("$type", SqliteType.Integer);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            var pPrev = cmd.Parameters.Add("$prev", SqliteType.Integer);
            var pCurr = cmd.Parameters.Add("$curr", SqliteType.Integer);
            var pDelta = cmd.Parameters.Add("$delta", SqliteType.Integer);
            var pSrc = cmd.Parameters.Add("$src", SqliteType.Text);

            foreach (var ev in batch)
            {
                pDrive.Value = ev.DriveRoot;
                pPath.Value = ev.FullPath;
                pDir.Value = ev.DirectoryPath;
                pExt.Value = (object?)ev.Extension ?? DBNull.Value;
                pType.Value = (int)ev.ChangeType;
                pTs.Value = ev.Timestamp.ToString("O");
                pPrev.Value = (object?)ev.PreviousSize ?? DBNull.Value;
                pCurr.Value = (object?)ev.CurrentSize ?? DBNull.Value;
                pDelta.Value = ev.SizeDelta;
                pSrc.Value = ev.Source;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            ChangesPersisted?.Invoke(this, batch.Count);
            RaiseStatusChanged();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush pending file change events.");
        }
        finally
        {
            Interlocked.Exchange(ref _isFlushing, 0);
        }
    }

    private async Task RunPeriodicSnapshotAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _isSnapshotting, 1) == 1)
        {
            return;
        }

        try
        {
            List<string> drives;
            lock (_stateLock)
            {
                if (_state != MonitoringState.Running)
                {
                    return;
                }

                drives = _monitoredTargets
                    .Select(PathUtil.GetDriveRoot)
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            foreach (var drive in drives)
            {
                await CaptureSnapshotNowAsync(drive, ct).ConfigureAwait(false);
            }

            if (DateTimeOffset.UtcNow - _lastPruneUtc >= PruneInterval)
            {
                await PruneExpiredDataAsync(_settingsService.Current.MonitoringRetentionDays, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Periodic storage snapshot failed.");
        }
        finally
        {
            Interlocked.Exchange(ref _isSnapshotting, 0);
        }
    }

    private async Task EvaluateAndPersistAlertsAsync(StorageSnapshotRecord snapshot, CancellationToken ct)
    {
        var settings = _settingsService.Current;
        var growthRate = await GetGrowthRateAsync(snapshot.DriveRoot, ct).ConfigureAwait(false);
        var topFolders = await GetTopGrowingFoldersAsync(snapshot.DriveRoot, TimeSpan.FromHours(1), 5, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        var candidates = DiskAlertEvaluator.Evaluate(settings, snapshot, growthRate, topFolders, now);
        if (candidates.Count == 0)
        {
            return;
        }

        foreach (var alert in candidates)
        {
            var key = $"{alert.DriveRoot}|{alert.Kind}|{alert.TargetPath}";
            if (_alertCooldowns.TryGetValue(key, out var lastRaised) && now - lastRaised < AlertCooldown)
            {
                continue;
            }

            _alertCooldowns[key] = now;
            long id;
            await using (var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO alert_history (drive_root, kind, severity, title, message, target_path, created_at, is_acknowledged)
                    VALUES ($drive, $kind, $sev, $title, $msg, $target, $ts, 0);
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("$drive", alert.DriveRoot);
                cmd.Parameters.AddWithValue("$kind", (int)alert.Kind);
                cmd.Parameters.AddWithValue("$sev", (int)alert.Severity);
                cmd.Parameters.AddWithValue("$title", alert.Title);
                cmd.Parameters.AddWithValue("$msg", alert.Message);
                cmd.Parameters.AddWithValue("$target", (object?)alert.TargetPath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ts", alert.CreatedAt.ToString("O"));

                id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            }

            Interlocked.Increment(ref _unacknowledgedAlerts);
            AlertRaised?.Invoke(this, alert with { Id = id });
        }
    }

    private async Task RefreshUnacknowledgedCountAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM alert_history WHERE is_acknowledged = 0;";
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            Interlocked.Exchange(ref _unacknowledgedAlerts, count);
        }
        catch
        {
        }
    }

    private MonitoringStatusSnapshot BuildStatusUnsafe() =>
        new(
            _state,
            _engine,
            _monitoredTargets.ToList(),
            _usnJournalActive,
            _usnLimitationNote,
            _startedAt,
            _lastSnapshotAt,
            Interlocked.Read(ref _eventsCapturedSession),
            Volatile.Read(ref _unacknowledgedAlerts));

    private void RaiseStatusChanged()
    {
        var snapshot = Status;
        StatusChanged?.Invoke(this, snapshot);
    }
}
