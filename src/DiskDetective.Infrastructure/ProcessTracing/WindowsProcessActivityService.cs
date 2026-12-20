using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.Windows;
using Microsoft.Data.Sqlite;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.ProcessTracing;

public sealed class WindowsProcessActivityService : IProcessActivityService, IDisposable
{
    private const string EtwSessionName = "DiskDetective-FileIO-Session";
    private const int IoSampleIntervalMs = 2_000;
    private const int PersistIntervalMs = 30_000;

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<WindowsProcessActivityService> _logger;
    private readonly int _currentPid = Environment.ProcessId;
    private readonly ProcessActivityAggregator _aggregator = new();
    private readonly ConcurrentDictionary<int, (string Name, string? ExePath)> _pidCache = new();
    private readonly ConcurrentDictionary<int, (ulong WriteBytes, ulong WriteOps)> _lastIoCounters = new();

    private readonly object _stateLock = new();
    private readonly bool _isElevated;
    private ProcessTracingState _state = ProcessTracingState.Stopped;
    private ProcessTracingMode _mode = ProcessTracingMode.ProcessIoCounters;
    private bool _etwActive;
    private string _limitationNote;
    private DateTimeOffset? _startedAt;

    private TraceEventSession? _etwSession;
    private Thread? _etwThread;
    private Timer? _ioSampleTimer;
    private Timer? _persistTimer;
    private int _isSampling;
    private int _isPersisting;
    private bool _disposed;

    public event EventHandler<ProcessTracingStatus>? StatusChanged;
    public event EventHandler? ActivityUpdated;

    public ProcessTracingStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return BuildStatusUnsafe();
            }
        }
    }

    public WindowsProcessActivityService(
        SqliteConnectionFactory connectionFactory,
        ISettingsService settingsService,
        ILogger<WindowsProcessActivityService> logger)
    {
        _connectionFactory = connectionFactory;
        _settingsService = settingsService;
        _logger = logger;
        _isElevated = DetectIsElevated();
        _limitationNote = _isElevated
            ? "Elevated mode: ready to start ETW Kernel FileIO tracing for exact per-file process attribution."
            : "Standard user mode: measures live per-process write bytes via Windows Process I/O Counters (GetProcessIoCounters). Exact per-file path attribution requires Administrator (ETW Kernel FileIO).";
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (_state == ProcessTracingState.Running)
            {
                return Task.CompletedTask;
            }

            _startedAt = DateTimeOffset.UtcNow;
            _state = ProcessTracingState.Running;

            if (_isElevated && TryStartEtwSessionUnsafe())
            {
                _mode = ProcessTracingMode.EtwKernelFileIo;
                _etwActive = true;
                _limitationNote = "ETW Kernel FileIO active (Elevated). Capturing per-process write bytes and exact file paths. Note: bytes written != net disk growth.";
            }
            else
            {
                _mode = ProcessTracingMode.ProcessIoCounters;
                _etwActive = false;
                _limitationNote = _isElevated
                    ? "ETW session unavailable; using Windows Process I/O Counters (process-level bytes only, no per-file paths)."
                    : "Standard user mode: measuring live per-process write bytes via Windows Process I/O Counters (GetProcessIoCounters). Exact per-file path attribution requires Administrator (ETW Kernel FileIO).";

                _lastIoCounters.Clear();
                SampleProcessIoCounters(isBaseline: true);
                _ioSampleTimer = new Timer(_ => SampleProcessIoCounters(isBaseline: false), null, IoSampleIntervalMs, IoSampleIntervalMs);
            }

            _persistTimer = new Timer(_ => _ = PersistPendingDeltasAsync(), null, PersistIntervalMs, PersistIntervalMs);
        }

        RaiseStatusChanged();
        _logger.LogInformation("Process activity tracing started (Mode={Mode}, Elevated={Elevated}).", _mode, _isElevated);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        TraceEventSession? etwSession;
        Timer? ioTimer;
        Timer? persistTimer;

        lock (_stateLock)
        {
            if (_state == ProcessTracingState.Stopped)
            {
                return;
            }

            _state = ProcessTracingState.Stopped;
            _etwActive = false;
            _startedAt = null;
            etwSession = _etwSession;
            _etwSession = null;
            _etwThread = null;
            ioTimer = _ioSampleTimer;
            _ioSampleTimer = null;
            persistTimer = _persistTimer;
            _persistTimer = null;
        }

        if (ioTimer is not null)
        {
            await ioTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (persistTimer is not null)
        {
            await persistTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (etwSession is not null)
        {
            try
            {
                etwSession.Stop(noThrow: true);
                etwSession.Dispose();
            }
            catch
            {
            }
        }

        await PersistPendingDeltasAsync(ct).ConfigureAwait(false);
        RaiseStatusChanged();
    }

    public void ResetSession()
    {
        _aggregator.Reset();
        _lastIoCounters.Clear();
        RaiseStatusChanged();
        ActivityUpdated?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<ProcessActivitySummary> GetLiveProcessActivity(int limit = 100) =>
        _aggregator.GetTopProcesses(limit);

    public async Task<IReadOnlyList<ProcessActivityHistoryRow>> GetPersistedHistoryAsync(int limit = 200, CancellationToken ct = default)
    {
        var list = new List<ProcessActivityHistoryRow>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, process_id, process_name, executable_path, bytes_written, write_operations,
                   primary_location, timestamp, attribution_confidence, source
            FROM process_activity
            ORDER BY id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ProcessActivityHistoryRow(
                reader.GetInt64(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
                (AttributionConfidence)reader.GetInt32(8),
                reader.GetString(9)));
        }

        return list;
    }

    public async Task<int> PruneHistoryAsync(int retentionDays, CancellationToken ct = default)
    {
        var days = Math.Max(1, retentionDays);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToString("O");
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM process_activity WHERE timestamp < $cutoff;";
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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

    private bool TryStartEtwSessionUnsafe()
    {
        try
        {
            var session = new TraceEventSession(EtwSessionName);
            session.EnableKernelProvider(
                KernelTraceEventParser.Keywords.FileIOInit |
                KernelTraceEventParser.Keywords.DiskFileIO);

            var kernel = session.Source.Kernel;
            kernel.FileIOWrite += data =>
            {
                if (_settingsService.Current.HideSelfFromMonitoring && data.ProcessID == _currentPid) return;
                var (name, exe) = ResolveProcessInfo(data.ProcessID, data.ProcessName);
                _aggregator.RecordEtwWrite(data.ProcessID, name, exe, data.FileName, Math.Max(0, data.IoSize), DateTimeOffset.UtcNow);
            };
            kernel.FileIOCreate += data =>
            {
                if (_settingsService.Current.HideSelfFromMonitoring && data.ProcessID == _currentPid) return;
                var (name, exe) = ResolveProcessInfo(data.ProcessID, data.ProcessName);
                _aggregator.RecordEtwWrite(data.ProcessID, name, exe, data.FileName, 0, DateTimeOffset.UtcNow);
            };

            _etwSession = session;
            _etwThread = new Thread(() =>
            {
                try
                {
                    session.Source.Process();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ETW kernel session processing ended.");
                }
            })
            {
                IsBackground = true,
                Name = "DiskDetective-ETW"
            };
            _etwThread.Start();

            // Periodic UI refresh timer while ETW is running
            _ioSampleTimer = new Timer(_ =>
            {
                RaiseStatusChanged();
                ActivityUpdated?.Invoke(this, EventArgs.Empty);
            }, null, IoSampleIntervalMs, IoSampleIntervalMs);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start ETW Kernel FileIO session; falling back to Process I/O Counters.");
            return false;
        }
    }

    private void SampleProcessIoCounters(bool isBaseline)
    {
        if (Interlocked.Exchange(ref _isSampling, 1) == 1)
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var anyUpdated = false;
            var seenPids = new HashSet<int>();

            foreach (var proc in Process.GetProcesses())
            {
                var pid = proc.Id;
                var procName = proc.ProcessName;
                proc.Dispose();

                if (pid <= 4 || (_settingsService.Current.HideSelfFromMonitoring && pid == _currentPid))
                {
                    continue;
                }

                seenPids.Add(pid);
                using var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (handle.IsInvalid)
                {
                    continue;
                }

                if (!NativeMethods.GetProcessIoCounters(handle, out var counters))
                {
                    continue;
                }

                var currBytes = counters.WriteTransferCount;
                var currOps = counters.WriteOperationCount;

                if (_lastIoCounters.TryGetValue(pid, out var prev))
                {
                    if (!isBaseline && currBytes >= prev.WriteBytes && currOps >= prev.WriteOps)
                    {
                        var deltaBytes = (long)Math.Min(long.MaxValue, currBytes - prev.WriteBytes);
                        var deltaOps = (long)Math.Min(long.MaxValue, currOps - prev.WriteOps);
                        if (deltaBytes > 0 || deltaOps > 0)
                        {
                            var exePath = QueryExePath(handle);
                            _aggregator.RecordIoCounterDelta(pid, procName, exePath, deltaBytes, deltaOps, now);
                            anyUpdated = true;
                        }
                    }
                }

                _lastIoCounters[pid] = (currBytes, currOps);
            }

            // Clean up exited PIDs from the baseline map
            foreach (var existingPid in _lastIoCounters.Keys)
            {
                if (!seenPids.Contains(existingPid))
                {
                    _lastIoCounters.TryRemove(existingPid, out _);
                }
            }

            if (anyUpdated)
            {
                RaiseStatusChanged();
                ActivityUpdated?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Process I/O counter sample encountered an error.");
        }
        finally
        {
            Interlocked.Exchange(ref _isSampling, 0);
        }
    }

    private (string Name, string? ExePath) ResolveProcessInfo(int pid, string? fallbackName)
    {
        if (_pidCache.TryGetValue(pid, out var cached))
        {
            return cached;
        }

        string name = string.IsNullOrWhiteSpace(fallbackName) ? $"PID {pid}" : fallbackName;
        string? exe = null;
        try
        {
            using var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (!handle.IsInvalid)
            {
                exe = QueryExePath(handle);
                if (!string.IsNullOrWhiteSpace(exe) && string.IsNullOrWhiteSpace(fallbackName))
                {
                    name = Path.GetFileNameWithoutExtension(exe);
                }
            }
        }
        catch
        {
        }

        if (_pidCache.Count > 4096)
        {
            _pidCache.Clear();
        }

        var info = (name, exe);
        _pidCache[pid] = info;
        return info;
    }

    private static string? QueryExePath(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var size = buffer.Length;
        return NativeMethods.QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0
            ? new string(buffer, 0, size)
            : null;
    }

    private async Task PersistPendingDeltasAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _isPersisting, 1) == 1)
        {
            return;
        }

        try
        {
            var deltas = _aggregator.ConsumePendingPersistenceDeltas(DateTimeOffset.UtcNow);
            if (deltas.Count == 0)
            {
                return;
            }

            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO process_activity
                    (process_id, process_name, executable_path, bytes_written, write_operations, primary_location, timestamp, attribution_confidence, source)
                VALUES
                    ($pid, $name, $exe, $bytes, $ops, $loc, $ts, $conf, $src);
                """;

            var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pExe = cmd.Parameters.Add("$exe", SqliteType.Text);
            var pBytes = cmd.Parameters.Add("$bytes", SqliteType.Integer);
            var pOps = cmd.Parameters.Add("$ops", SqliteType.Integer);
            var pLoc = cmd.Parameters.Add("$loc", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            var pConf = cmd.Parameters.Add("$conf", SqliteType.Integer);
            var pSrc = cmd.Parameters.Add("$src", SqliteType.Text);

            foreach (var d in deltas)
            {
                pPid.Value = d.ProcessId;
                pName.Value = d.ProcessName;
                pExe.Value = (object?)d.ExecutablePath ?? DBNull.Value;
                pBytes.Value = d.BytesWritten;
                pOps.Value = d.WriteOperations;
                pLoc.Value = (object?)d.PrimaryLocation ?? DBNull.Value;
                pTs.Value = d.Timestamp.ToString("O");
                pConf.Value = (int)d.Confidence;
                pSrc.Value = d.Source;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist process activity history.");
        }
        finally
        {
            Interlocked.Exchange(ref _isPersisting, 0);
        }
    }

    private ProcessTracingStatus BuildStatusUnsafe() =>
        new(
            _state,
            _mode,
            _isElevated,
            _etwActive,
            _limitationNote,
            _startedAt,
            _aggregator.ActiveProcessCount,
            _aggregator.TotalBytesWritten);

    private void RaiseStatusChanged() => StatusChanged?.Invoke(this, Status);

    private static bool DetectIsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
