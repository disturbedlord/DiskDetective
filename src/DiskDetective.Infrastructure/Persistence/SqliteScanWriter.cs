using System.Collections.Concurrent;
using System.Globalization;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using Microsoft.Data.Sqlite;

namespace DiskDetective.Infrastructure.Persistence;

public sealed class SqliteScanWriter : IScanWriter
{
    public const int QueueCapacity = 20_000;
    public const int BatchSize = 5_000;
    public const int MaxIssuesPerScan = 10_000;

    private readonly SqliteConnectionFactory _factory;
    private readonly long _scanId;
    private readonly CancellationToken _ct;
    private readonly Action<SqliteCommand>? _beforeExecuteHook; // internal fault-injection hook for tests
    private readonly BlockingCollection<object> _queue = new(QueueCapacity);
    private readonly Task _consumerTask;

    private Exception? _consumerException;
    private int _issuesWritten;
    private volatile bool _aborted;
    private bool _completed;
    private bool _disposed;

    public SqliteScanWriter(SqliteConnectionFactory factory, long scanId, CancellationToken ct)
        : this(factory, scanId, ct, beforeExecuteHook: null)
    {
    }

    internal SqliteScanWriter(
        SqliteConnectionFactory factory,
        long scanId,
        CancellationToken ct,
        Action<SqliteCommand>? beforeExecuteHook)
    {
        _factory = factory;
        _scanId = scanId;
        _ct = ct;
        _beforeExecuteHook = beforeExecuteHook;

        _consumerTask = Task.Factory.StartNew(
            ConsumeLoop,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public void WriteEntry(in ScanEntryRecord record)
    {
        if (_aborted)
        {
            return;
        }

        ThrowIfFaulted();
        try
        {
            _queue.Add(record, _ct);
        }
        catch (InvalidOperationException)
        {
            ThrowIfFaulted();
        }
    }

    public void WriteIssue(ScanIssue issue)
    {
        if (_aborted)
        {
            return;
        }

        if (Interlocked.Increment(ref _issuesWritten) > MaxIssuesPerScan)
        {
            return;
        }

        ThrowIfFaulted();
        try
        {
            _queue.Add(issue, _ct);
        }
        catch (InvalidOperationException)
        {
            ThrowIfFaulted();
        }
    }

    public async Task CompleteAsync()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _queue.CompleteAdding();
        await _consumerTask.ConfigureAwait(false);

        if (_consumerException is not null)
        {
            throw new IOException("Database writer failed during scan.", _consumerException);
        }
    }

    public void Abort()
    {
        if (_aborted)
        {
            return;
        }

        _aborted = true;
        _queue.CompleteAdding();
        while (_queue.TryTake(out _))
        {
            // Drain queued items quickly so any blocked producer wakes up.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_completed && !_aborted)
        {
            Abort();
        }

        try
        {
            await _consumerTask.ConfigureAwait(false);
        }
        catch
        {
            // Surfaced via CompleteAsync if caller awaited it.
        }

        _queue.Dispose();
    }

    private void ThrowIfFaulted()
    {
        var ex = Volatile.Read(ref _consumerException);
        if (ex is not null)
        {
            throw new IOException("Database writer failed.", ex);
        }
    }

    private void ConsumeLoop()
    {
        try
        {
            using var conn = _factory.OpenConnection();
            using var entryCmd = CreatePreparedEntryCommand(conn, out var ep);
            using var issueCmd = CreatePreparedIssueCommand(conn, out var ip);

            var batch = new List<object>(BatchSize);
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                if (_aborted)
                {
                    return;
                }

                batch.Add(item);
                if (batch.Count >= BatchSize)
                {
                    FlushBatch(conn, entryCmd, ep, issueCmd, ip, batch);
                    batch.Clear();
                }
            }

            if (!_aborted && batch.Count > 0)
            {
                FlushBatch(conn, entryCmd, ep, issueCmd, ip, batch);
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _consumerException, ex);
            _queue.CompleteAdding();
            while (_queue.TryTake(out _))
            {
                // Drain so producers don't deadlock on full queue.
            }
        }
    }

    private void FlushBatch(
        SqliteConnection conn,
        SqliteCommand entryCmd,
        EntryParams ep,
        SqliteCommand issueCmd,
        IssueParams ip,
        List<object> batch)
    {
        using var tx = conn.BeginTransaction();
        entryCmd.Transaction = tx;
        issueCmd.Transaction = tx;

        foreach (var item in batch)
        {
            if (_aborted)
            {
                tx.Rollback();
                return;
            }

            if (item is ScanEntryRecord rec)
            {
                ep.EntryId.Value = rec.EntryId;
                ep.ParentEntryId.Value = rec.ParentEntryId.HasValue ? rec.ParentEntryId.Value : DBNull.Value;
                ep.FullPath.Value = rec.FullPath;
                ep.Name.Value = rec.Name;
                ep.Extension.Value = rec.Extension is not null ? rec.Extension : DBNull.Value;
                ep.IsDirectory.Value = rec.IsDirectory ? 1 : 0;
                ep.LogicalSize.Value = rec.LogicalSize;
                ep.AllocatedSize.Value = rec.AllocatedSize;
                ep.AllocatedSource.Value = (int)rec.AllocatedSource;
                ep.FileCount.Value = rec.FileCount;
                ep.SubdirectoryCount.Value = rec.SubdirectoryCount;
                ep.DirectFileCount.Value = rec.DirectFileCount;
                ep.DirectFileBytes.Value = rec.DirectFileBytes;
                ep.CreatedAt.Value = rec.CreatedUtc.HasValue ? new DateTimeOffset(rec.CreatedUtc.Value, TimeSpan.Zero).ToUnixTimeMilliseconds() : DBNull.Value;
                ep.ModifiedAt.Value = rec.ModifiedUtc.HasValue ? new DateTimeOffset(rec.ModifiedUtc.Value, TimeSpan.Zero).ToUnixTimeMilliseconds() : DBNull.Value;
                ep.Attributes.Value = (int)rec.Attributes;
                ep.Flags.Value = (int)rec.Flags;

                _beforeExecuteHook?.Invoke(entryCmd);
                entryCmd.ExecuteNonQuery();
            }
            else if (item is ScanIssue issue)
            {
                ip.Path.Value = issue.Path;
                ip.Kind.Value = (int)issue.Kind;
                ip.Message.Value = issue.Message ?? string.Empty;
                ip.OccurredAt.Value = (issue.OccurredAt ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

                _beforeExecuteHook?.Invoke(issueCmd);
                issueCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    private SqliteCommand CreatePreparedEntryCommand(SqliteConnection conn, out EntryParams p)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO file_entries (
                scan_session_id, entry_id, parent_entry_id, full_path, name, extension,
                is_directory, logical_size, allocated_size, allocated_source,
                file_count, subdirectory_count, direct_file_count, direct_file_bytes,
                created_at, modified_at, attributes, flags
            ) VALUES (
                @sessionId, @entryId, @parentEntryId, @fullPath, @name, @extension,
                @isDirectory, @logicalSize, @allocatedSize, @allocatedSource,
                @fileCount, @subDirCount, @directFileCount, @directFileBytes,
                @createdAt, @modifiedAt, @attributes, @flags
            );
            """;

        cmd.Parameters.AddWithValue("@sessionId", _scanId);
        p = new EntryParams(
            cmd.Parameters.Add("@entryId", SqliteType.Integer),
            cmd.Parameters.Add("@parentEntryId", SqliteType.Integer),
            cmd.Parameters.Add("@fullPath", SqliteType.Text),
            cmd.Parameters.Add("@name", SqliteType.Text),
            cmd.Parameters.Add("@extension", SqliteType.Text),
            cmd.Parameters.Add("@isDirectory", SqliteType.Integer),
            cmd.Parameters.Add("@logicalSize", SqliteType.Integer),
            cmd.Parameters.Add("@allocatedSize", SqliteType.Integer),
            cmd.Parameters.Add("@allocatedSource", SqliteType.Integer),
            cmd.Parameters.Add("@fileCount", SqliteType.Integer),
            cmd.Parameters.Add("@subDirCount", SqliteType.Integer),
            cmd.Parameters.Add("@directFileCount", SqliteType.Integer),
            cmd.Parameters.Add("@directFileBytes", SqliteType.Integer),
            cmd.Parameters.Add("@createdAt", SqliteType.Integer),
            cmd.Parameters.Add("@modifiedAt", SqliteType.Integer),
            cmd.Parameters.Add("@attributes", SqliteType.Integer),
            cmd.Parameters.Add("@flags", SqliteType.Integer));

        cmd.Prepare();
        return cmd;
    }

    private SqliteCommand CreatePreparedIssueCommand(SqliteConnection conn, out IssueParams p)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO scan_issues (scan_session_id, path, kind, message, occurred_at)
            VALUES (@sessionId, @path, @kind, @message, @occurredAt);
            """;

        cmd.Parameters.AddWithValue("@sessionId", _scanId);
        p = new IssueParams(
            cmd.Parameters.Add("@path", SqliteType.Text),
            cmd.Parameters.Add("@kind", SqliteType.Integer),
            cmd.Parameters.Add("@message", SqliteType.Text),
            cmd.Parameters.Add("@occurredAt", SqliteType.Text));

        cmd.Prepare();
        return cmd;
    }

    private readonly record struct EntryParams(
        SqliteParameter EntryId,
        SqliteParameter ParentEntryId,
        SqliteParameter FullPath,
        SqliteParameter Name,
        SqliteParameter Extension,
        SqliteParameter IsDirectory,
        SqliteParameter LogicalSize,
        SqliteParameter AllocatedSize,
        SqliteParameter AllocatedSource,
        SqliteParameter FileCount,
        SqliteParameter SubdirectoryCount,
        SqliteParameter DirectFileCount,
        SqliteParameter DirectFileBytes,
        SqliteParameter CreatedAt,
        SqliteParameter ModifiedAt,
        SqliteParameter Attributes,
        SqliteParameter Flags);

    private readonly record struct IssueParams(
        SqliteParameter Path,
        SqliteParameter Kind,
        SqliteParameter Message,
        SqliteParameter OccurredAt);
}
