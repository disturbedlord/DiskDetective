using System.Collections.Concurrent;
using System.Text.Json;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Services;

public sealed class ScanCoordinator : IScanCoordinator
{
    private readonly IDiskScanner _scanner;
    private readonly IScanRepository _repository;
    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<ScanCoordinator> _logger;
    private readonly IFileClassificationService? _classificationService;

    private readonly ConcurrentDictionary<string, ActiveScan> _activeByRoot = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, ActiveScan> _activeById = new();

    public IReadOnlyList<ScanProgress> ActiveScans =>
        _activeById.Values.Select(a => a.LastProgress).Where(p => p is not null).Cast<ScanProgress>().ToList();

    public event EventHandler<ScanProgress>? ProgressChanged;
    public event EventHandler<ScanSessionInfo>? ScanFinished;

    public ScanCoordinator(
        IDiskScanner scanner,
        IScanRepository repository,
        IDriveDiscoveryService driveDiscovery,
        ISettingsService settingsService,
        ILogger<ScanCoordinator> logger,
        IFileClassificationService? classificationService = null)
    {
        _scanner = scanner;
        _repository = repository;
        _driveDiscovery = driveDiscovery;
        _settingsService = settingsService;
        _logger = logger;
        _classificationService = classificationService;
    }

    public async Task<ScanSessionInfo> StartScanAsync(string rootPath, CancellationToken ct = default)
    {
        var normalizedRoot = PathUtil.Normalize(rootPath);
        if (string.IsNullOrWhiteSpace(normalizedRoot))
        {
            throw new ArgumentException("Root path cannot be empty.", nameof(rootPath));
        }

        if (_activeByRoot.ContainsKey(normalizedRoot))
        {
            throw new InvalidOperationException($"A scan is already running for '{normalizedRoot}'.");
        }

        var driveRoot = PathUtil.GetDriveRoot(normalizedRoot);
        var drives = await _driveDiscovery.GetDrivesAsync(ct).ConfigureAwait(false);
        var drive = drives.FirstOrDefault(d => d.RootPath.Equals(driveRoot, StringComparison.OrdinalIgnoreCase));
        if (drive is null || !drive.IsReady)
        {
            throw new IOException($"Drive '{driveRoot}' is not available or not ready.");
        }

        var driveId = await _repository.UpsertDriveAsync(drive, ct).ConfigureAwait(false);
        var settings = _settingsService.Current;
        var parallelism = settings.ScanParallelism > 0
            ? settings.ScanParallelism
            : (drive.MediaType == DriveMediaType.Hdd ? 1 : Math.Min(4, Math.Max(1, Environment.ProcessorCount)));

        var skipCompression = settings.SkipCompressionQueriesOnHdd && drive.MediaType == DriveMediaType.Hdd;
        var options = new ScanOptions(
            normalizedRoot,
            settings.ExcludedPaths,
            settings.LargeFileThresholdBytes,
            parallelism,
            settings.HardLinkMode,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            SkipCompressionQueries: skipCompression);

        var optionsJson = JsonSerializer.Serialize(options);
        var session = await _repository.CreateSessionAsync(driveId, drive, options, optionsJson, ct).ConfigureAwait(false);

        var active = new ActiveScan(session, driveId, normalizedRoot, settings.DetailedScansToKeepPerDrive);
        if (!_activeByRoot.TryAdd(normalizedRoot, active))
        {
            active.Dispose();
            await _repository.CompleteSessionAsync(session.Id, ScanStatus.Cancelled, null, "Duplicate scan request", hasDetails: false, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException($"A scan is already running for '{normalizedRoot}'.");
        }

        _activeById[session.Id] = active;
        active.LastProgress = new ScanProgress(session.Id, ScanStatus.Running, 0, 0, 0, 0, 0, 0, normalizedRoot, TimeSpan.Zero, 0, 0);
        ProgressChanged?.Invoke(this, active.LastProgress);

        active.RunTask = Task.Run(() => ExecuteScanAsync(active, options), CancellationToken.None);
        return session;
    }

    public void Pause(long scanId)
    {
        if (_activeById.TryGetValue(scanId, out var active))
        {
            active.PauseToken.Pause();
            if (active.LastProgress is not null)
            {
                active.LastProgress = active.LastProgress with { Status = ScanStatus.Paused };
                ProgressChanged?.Invoke(this, active.LastProgress);
            }

            _ = Task.Run(async () =>
            {
                try { await _repository.UpdateSessionStatusAsync(scanId, ScanStatus.Paused).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogDebug(ex, "Failed to persist Paused status for scan {ScanId}.", scanId); }
            });
        }
    }

    public void Resume(long scanId)
    {
        if (_activeById.TryGetValue(scanId, out var active))
        {
            active.PauseToken.Resume();
            if (active.LastProgress is not null)
            {
                active.LastProgress = active.LastProgress with { Status = ScanStatus.Running };
                ProgressChanged?.Invoke(this, active.LastProgress);
            }

            _ = Task.Run(async () =>
            {
                try { await _repository.UpdateSessionStatusAsync(scanId, ScanStatus.Running).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogDebug(ex, "Failed to persist Running status for scan {ScanId}.", scanId); }
            });
        }
    }

    public void Cancel(long scanId)
    {
        if (_activeById.TryGetValue(scanId, out var active))
        {
            active.Cts.Cancel();
            active.PauseToken.Resume(); // Unblock if paused.
        }
    }

    public async Task CancelAllAsync(TimeSpan timeout)
    {
        var all = _activeById.Values.ToList();
        foreach (var active in all)
        {
            active.Cts.Cancel();
            active.PauseToken.Resume();
        }

        var tasks = all.Select(a => a.RunTask).Where(t => t is not null).Cast<Task>().ToList();
        if (tasks.Count > 0)
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(timeout)).ConfigureAwait(false);
        }
    }

    private async Task ExecuteScanAsync(ActiveScan active, ScanOptions options)
    {
        var session = active.Session;
        var finalStatus = ScanStatus.Failed;
        ScanResult? result = null;
        string? errorMessage = null;
        var hasDetails = false;

        await using var writer = _repository.CreateWriter(session.Id, active.Cts.Token);
        var progress = new InlineProgress(p =>
        {
            active.LastProgress = p;
            ProgressChanged?.Invoke(this, p);
        });

        try
        {
            result = _scanner.Scan(session.Id, options, writer, progress, active.PauseToken, active.Cts.Token);
            await writer.CompleteAsync().ConfigureAwait(false);
            finalStatus = ScanStatus.Completed;
            hasDetails = true;

            await _repository.CompleteSessionAsync(session.Id, finalStatus, result, null, hasDetails: true, CancellationToken.None).ConfigureAwait(false);
            await _repository.PruneDetailedScansAsync(active.DriveId, active.KeepDetailedScans, CancellationToken.None).ConfigureAwait(false);

            if (_classificationService is not null)
            {
                try
                {
                    await _classificationService.ClassifyScanAsync(session.Id, forceReclassify: true, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception classEx)
                {
                    _logger.LogWarning(classEx, "Post-scan classification failed for scan {ScanId}.", session.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Scan {ScanId} on {Root} was cancelled.", session.Id, active.RootPath);
            writer.Abort();
            finalStatus = ScanStatus.Cancelled;
            var last = active.LastProgress;
            result = last is null
                ? null
                : new ScanResult(last.FilesScanned, last.DirectoriesScanned, last.LogicalBytes, last.AllocatedBytes,
                    last.ErrorCount, last.SkippedCount, last.Elapsed, [], []);

            try
            {
                await _repository.DeleteSessionEntriesAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
                await _repository.CompleteSessionAsync(session.Id, finalStatus, result, "Cancelled by user", hasDetails: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to clean up cancelled scan {ScanId}.", session.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan {ScanId} on {Root} failed.", session.Id, active.RootPath);
            writer.Abort();
            finalStatus = ScanStatus.Failed;
            errorMessage = ex.Message;

            try
            {
                await _repository.DeleteSessionEntriesAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
                await _repository.CompleteSessionAsync(session.Id, finalStatus, null, errorMessage, hasDetails: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogError(cleanupEx, "Failed to record failure state for scan {ScanId}.", session.Id);
            }
        }
        finally
        {
            _activeByRoot.TryRemove(active.RootPath, out _);
            _activeById.TryRemove(session.Id, out _);

            var finishedInfo = session with
            {
                CompletedAt = DateTimeOffset.UtcNow,
                Status = finalStatus,
                TotalFiles = result?.Files ?? 0,
                TotalDirectories = result?.Directories ?? 0,
                TotalBytesScanned = result?.LogicalBytes ?? 0,
                TotalAllocatedBytes = result?.AllocatedBytes ?? 0,
                ErrorCount = result?.Errors ?? 0,
                SkippedCount = result?.Skipped ?? 0,
                DurationMs = result is not null ? (long)result.Elapsed.TotalMilliseconds : null,
                FilesPerSecond = result is not null && result.Elapsed.TotalSeconds > 0 ? result.Files / result.Elapsed.TotalSeconds : null,
                DirectoriesPerSecond = result is not null && result.Elapsed.TotalSeconds > 0 ? result.Directories / result.Elapsed.TotalSeconds : null,
                HasDetails = hasDetails,
                ErrorMessage = errorMessage
            };

            active.Dispose();
            ScanFinished?.Invoke(this, finishedInfo);
        }
    }

    private sealed class ActiveScan : IDisposable
    {
        public ScanSessionInfo Session { get; }
        public long DriveId { get; }
        public string RootPath { get; }
        public int KeepDetailedScans { get; }
        public CancellationTokenSource Cts { get; } = new();
        public PauseToken PauseToken { get; } = new();
        public ScanProgress? LastProgress { get; set; }
        public Task? RunTask { get; set; }

        public ActiveScan(ScanSessionInfo session, long driveId, string rootPath, int keepDetailedScans)
        {
            Session = session;
            DriveId = driveId;
            RootPath = rootPath;
            KeepDetailedScans = keepDetailedScans;
        }

        public void Dispose()
        {
            PauseToken.Dispose();
            Cts.Dispose();
        }
    }

    private sealed class InlineProgress(Action<ScanProgress> callback) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => callback(value);
    }
}
