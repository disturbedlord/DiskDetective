using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Persistence;

public sealed class SchemaMigrator
{
    private static readonly (int Version, string Sql)[] Migrations =
    [
        (1, """
            CREATE TABLE drives (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                drive_letter TEXT NOT NULL UNIQUE COLLATE NOCASE,
                volume_name TEXT,
                total_bytes INTEGER NOT NULL DEFAULT 0,
                free_bytes INTEGER NOT NULL DEFAULT 0,
                file_system TEXT,
                drive_type TEXT,
                media_type TEXT,
                last_scanned_at TEXT,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE scan_sessions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                drive_id INTEGER NOT NULL REFERENCES drives(id),
                root_path TEXT NOT NULL,
                started_at TEXT NOT NULL,
                completed_at TEXT,
                status TEXT NOT NULL,
                total_files INTEGER NOT NULL DEFAULT 0,
                total_directories INTEGER NOT NULL DEFAULT 0,
                total_bytes_scanned INTEGER NOT NULL DEFAULT 0,
                total_allocated_bytes INTEGER NOT NULL DEFAULT 0,
                error_count INTEGER NOT NULL DEFAULT 0,
                skipped_count INTEGER NOT NULL DEFAULT 0,
                duration_ms INTEGER,
                files_per_second REAL,
                directories_per_second REAL,
                drive_total_bytes INTEGER,
                drive_free_bytes INTEGER,
                large_file_threshold_bytes INTEGER NOT NULL,
                has_details INTEGER NOT NULL DEFAULT 1,
                options_json TEXT,
                error_message TEXT
            );
            CREATE INDEX ix_scan_sessions_drive_started ON scan_sessions(drive_id, started_at DESC);

            CREATE TABLE file_entries (
                id INTEGER PRIMARY KEY,
                scan_session_id INTEGER NOT NULL REFERENCES scan_sessions(id) ON DELETE CASCADE,
                entry_id INTEGER NOT NULL,
                parent_entry_id INTEGER,
                full_path TEXT NOT NULL,
                name TEXT NOT NULL,
                extension TEXT,
                is_directory INTEGER NOT NULL,
                logical_size INTEGER NOT NULL,
                allocated_size INTEGER NOT NULL,
                allocated_source INTEGER NOT NULL,
                file_count INTEGER NOT NULL DEFAULT 0,
                subdirectory_count INTEGER NOT NULL DEFAULT 0,
                direct_file_count INTEGER NOT NULL DEFAULT 0,
                direct_file_bytes INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER,
                modified_at INTEGER,
                attributes INTEGER NOT NULL DEFAULT 0,
                flags INTEGER NOT NULL DEFAULT 0,
                classification INTEGER,
                confidence REAL
            );
            CREATE UNIQUE INDEX ux_file_entries_session_entry ON file_entries(scan_session_id, entry_id);
            CREATE INDEX ix_file_entries_children ON file_entries(scan_session_id, parent_entry_id, logical_size DESC);
            CREATE INDEX ix_file_entries_largest ON file_entries(scan_session_id, is_directory, logical_size DESC);

            CREATE TABLE scan_issues (
                id INTEGER PRIMARY KEY,
                scan_session_id INTEGER NOT NULL REFERENCES scan_sessions(id) ON DELETE CASCADE,
                path TEXT NOT NULL,
                kind INTEGER NOT NULL,
                message TEXT,
                occurred_at TEXT NOT NULL
            );
            CREATE INDEX ix_scan_issues_session ON scan_issues(scan_session_id, kind);

            CREATE TABLE scan_extension_stats (
                scan_session_id INTEGER NOT NULL REFERENCES scan_sessions(id) ON DELETE CASCADE,
                extension TEXT NOT NULL,
                file_count INTEGER NOT NULL,
                logical_bytes INTEGER NOT NULL,
                allocated_bytes INTEGER NOT NULL,
                PRIMARY KEY (scan_session_id, extension)
            );

            CREATE TABLE scan_category_stats (
                scan_session_id INTEGER NOT NULL REFERENCES scan_sessions(id) ON DELETE CASCADE,
                category TEXT NOT NULL,
                file_count INTEGER NOT NULL,
                logical_bytes INTEGER NOT NULL,
                allocated_bytes INTEGER NOT NULL,
                PRIMARY KEY (scan_session_id, category)
            );
            """),
        (2, """
            CREATE INDEX IF NOT EXISTS ix_file_entries_allocated
                ON file_entries(scan_session_id, is_directory, allocated_size DESC);
            """),
        (3, """
            CREATE TABLE IF NOT EXISTS folder_snapshots (
                scan_session_id INTEGER NOT NULL REFERENCES scan_sessions(id) ON DELETE CASCADE,
                full_path TEXT NOT NULL,
                name TEXT NOT NULL,
                allocated_size INTEGER NOT NULL,
                logical_size INTEGER NOT NULL,
                file_count INTEGER NOT NULL DEFAULT 0,
                modified_at INTEGER,
                PRIMARY KEY (scan_session_id, full_path)
            );
            CREATE INDEX IF NOT EXISTS ix_folder_snapshots_session_size
                ON folder_snapshots(scan_session_id, allocated_size DESC);

            INSERT OR IGNORE INTO folder_snapshots (
                scan_session_id, full_path, name, allocated_size, logical_size, file_count, modified_at
            )
            SELECT fe.scan_session_id, fe.full_path, fe.name, fe.allocated_size, fe.logical_size, fe.file_count, fe.modified_at
            FROM file_entries fe
            JOIN scan_sessions s ON s.id = fe.scan_session_id
            WHERE s.status = 'Completed'
              AND s.has_details = 1
              AND fe.is_directory = 1
              AND fe.allocated_size >= 10485760;
            """),
        (4, """
            CREATE TABLE IF NOT EXISTS classification_rules (
                rule_id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                description TEXT NOT NULL,
                category INTEGER NOT NULL,
                pattern_kind INTEGER NOT NULL,
                pattern TEXT NOT NULL,
                required_parent_path TEXT,
                min_age_days INTEGER,
                applies_to_dirs INTEGER NOT NULL,
                applies_to_files INTEGER NOT NULL,
                can_delete_directly INTEGER NOT NULL,
                confidence REAL NOT NULL,
                reason TEXT NOT NULL,
                consequences TEXT NOT NULL,
                recommended_action TEXT NOT NULL,
                suggested_command TEXT,
                is_built_in INTEGER NOT NULL,
                is_enabled INTEGER NOT NULL,
                priority INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS scan_classifications (
                scan_session_id INTEGER NOT NULL REFERENCES scan_sessions(id) ON DELETE CASCADE,
                entry_id INTEGER NOT NULL,
                parent_entry_id INTEGER,
                full_path TEXT NOT NULL,
                name TEXT NOT NULL,
                extension TEXT,
                is_directory INTEGER NOT NULL,
                logical_size INTEGER NOT NULL,
                allocated_size INTEGER NOT NULL,
                file_count INTEGER NOT NULL,
                modified_at INTEGER,
                classification INTEGER NOT NULL,
                confidence REAL NOT NULL,
                rule_id TEXT NOT NULL,
                rule_name TEXT NOT NULL,
                reason TEXT NOT NULL,
                consequences TEXT NOT NULL,
                recommended_action TEXT NOT NULL,
                suggested_command TEXT,
                can_delete_directly INTEGER NOT NULL,
                is_stale_build INTEGER NOT NULL,
                days_since_modified INTEGER,
                classified_at INTEGER NOT NULL,
                PRIMARY KEY (scan_session_id, entry_id)
            );

            CREATE INDEX IF NOT EXISTS ix_scan_class_session_cat_size
                ON scan_classifications(scan_session_id, classification, allocated_size DESC);
            CREATE INDEX IF NOT EXISTS ix_scan_class_session_stale
                ON scan_classifications(scan_session_id, is_stale_build, allocated_size DESC);
            """),
        (5, """
            CREATE TABLE IF NOT EXISTS cleanup_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                batch_id TEXT NOT NULL,
                scan_session_id INTEGER,
                full_path TEXT NOT NULL,
                name TEXT NOT NULL,
                is_directory INTEGER NOT NULL,
                target_bytes INTEGER NOT NULL,
                freed_bytes INTEGER NOT NULL,
                classification INTEGER NOT NULL,
                action INTEGER NOT NULL,
                status INTEGER NOT NULL,
                message TEXT NOT NULL,
                executed_at INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_cleanup_history_executed_at
                ON cleanup_history(executed_at DESC);
            """),
        (6, """
            CREATE TABLE IF NOT EXISTS application_storage (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                scan_session_id INTEGER NOT NULL REFERENCES scan_sessions(id) ON DELETE CASCADE,
                application_name TEXT NOT NULL,
                kind INTEGER NOT NULL,
                publisher TEXT,
                version TEXT,
                entry_id INTEGER,
                path TEXT NOT NULL,
                role TEXT NOT NULL,
                allocated_bytes INTEGER NOT NULL,
                logical_bytes INTEGER NOT NULL,
                file_count INTEGER NOT NULL,
                modified_at INTEGER,
                is_virtual_disk INTEGER NOT NULL,
                is_directory INTEGER NOT NULL,
                cleanup_possibility TEXT NOT NULL,
                recommended_method TEXT NOT NULL,
                suggested_command TEXT,
                virtual_disk_guidance TEXT,
                last_scanned_at INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_app_storage_session_app
                ON application_storage(scan_session_id, application_name);
            """),
        (7, """
            CREATE TABLE IF NOT EXISTS storage_snapshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                drive_root TEXT NOT NULL,
                timestamp TEXT NOT NULL,
                total_bytes INTEGER NOT NULL,
                used_bytes INTEGER NOT NULL,
                free_bytes INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_storage_snapshots_drive_ts
                ON storage_snapshots(drive_root, timestamp DESC);

            CREATE TABLE IF NOT EXISTS file_change_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                drive_root TEXT NOT NULL,
                full_path TEXT NOT NULL,
                directory_path TEXT NOT NULL,
                extension TEXT,
                change_type INTEGER NOT NULL,
                timestamp TEXT NOT NULL,
                previous_size INTEGER,
                current_size INTEGER,
                size_delta INTEGER NOT NULL,
                source TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_file_change_events_drive_ts
                ON file_change_events(drive_root, timestamp DESC);
            CREATE INDEX IF NOT EXISTS ix_file_change_events_dir
                ON file_change_events(directory_path, timestamp DESC);

            CREATE TABLE IF NOT EXISTS alert_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                drive_root TEXT NOT NULL,
                kind INTEGER NOT NULL,
                severity INTEGER NOT NULL,
                title TEXT NOT NULL,
                message TEXT NOT NULL,
                target_path TEXT,
                created_at TEXT NOT NULL,
                is_acknowledged INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_alert_history_created
                ON alert_history(created_at DESC);
            """),
        (8, """
            CREATE TABLE IF NOT EXISTS process_activity (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                process_id INTEGER NOT NULL,
                process_name TEXT NOT NULL,
                executable_path TEXT,
                bytes_written INTEGER NOT NULL,
                write_operations INTEGER NOT NULL,
                primary_location TEXT,
                timestamp TEXT NOT NULL,
                attribution_confidence INTEGER NOT NULL,
                source TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_process_activity_ts
                ON process_activity(timestamp DESC);
            """),
        (9, """
            -- One-time storage budget cleanup: drop tiny individual file rows (< 1 MB) from existing scans
            -- (folder totals, treemaps, extension stats, and classifications are unaffected),
            -- and cap monitoring event/process history.
            DELETE FROM file_entries
            WHERE is_directory = 0
              AND allocated_size < 1048576
              AND logical_size < 1048576;

            DELETE FROM file_change_events
            WHERE id NOT IN (
                SELECT id FROM file_change_events
                ORDER BY id DESC
                LIMIT 250000
            );

            DELETE FROM process_activity
            WHERE id NOT IN (
                SELECT id FROM process_activity
                ORDER BY id DESC
                LIMIT 50000
            );
            """)
    ];

    public static async Task MigrateAsync(SqliteConnectionFactory factory, ILogger logger, CancellationToken ct = default)
    {
        factory.InitializePragmasForNewDatabase();

        await using var conn = await factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        var currentVersion = await GetUserVersionAsync(conn, ct).ConfigureAwait(false);

        foreach (var (version, sql) in Migrations)
        {
            if (version <= currentVersion)
            {
                continue;
            }

            logger.LogInformation("Applying SQLite schema migration v{Version}...", version);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var verCmd = conn.CreateCommand())
            {
                verCmd.Transaction = tx;
                verCmd.CommandText = $"PRAGMA user_version = {version};";
                await verCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            currentVersion = version;

            // Migration v9 prunes bulk historical rows; switch to INCREMENTAL auto-vacuum and VACUUM once
            // outside the transaction so the .db file shrinks immediately on disk.
            if (version == 9)
            {
                logger.LogInformation("Reclaiming disk space after v9 storage budget cleanup (VACUUM)...");
                await using var vacCmd = conn.CreateCommand();
                vacCmd.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;";
                await vacCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    public static async Task<int> GetUserVersionAsync(SqliteConnection conn, CancellationToken ct = default)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }
}
