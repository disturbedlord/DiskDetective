using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Monitoring;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DiskDetective.Tests.IntegrationTests;

public sealed class DiskMonitoringTests : IDisposable
{
    private readonly string _tempRoot;

    public DiskMonitoringTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskDetective_MonitorTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void DiskAlertEvaluator_DetectsLowSpaceHighUsageAndRapidGrowth()
    {
        var settings = new AppSettings
        {
            LowSpaceThresholdGb = 10.0,
            HighUsageThresholdPercent = 90.0,
            HourlyGrowthAlertGb = 5.0,
            RapidDirectoryGrowthAlertMb = 500.0
        };

        var now = DateTimeOffset.UtcNow;
        var total = 200L * 1024 * 1024 * 1024;
        var free = 5L * 1024 * 1024 * 1024; // 5 GB free (< 10 GB) -> 97.5% used (>= 90%)
        var snap = new StorageSnapshotRecord(1, @"C:\", now, total, total - free, free);
        var rate = new GrowthRateSummary(@"C:\", 6L * 1024 * 1024 * 1024, 12L * 1024 * 1024 * 1024, 4, snap);
        var folders = new List<FolderGrowthStat>
        {
            new(@"C:\Temp\BigLogs", "BigLogs", 600L * 1024 * 1024, 600L * 1024 * 1024, 12, now)
        };

        var alerts = DiskAlertEvaluator.Evaluate(settings, snap, rate, folders, now);

        Assert.Contains(alerts, a => a.Kind == DiskAlertKind.LowFreeSpace && a.Severity == AlertSeverity.Critical);
        Assert.Contains(alerts, a => a.Kind == DiskAlertKind.HighUsagePercent && a.Severity == AlertSeverity.Critical);
        Assert.Contains(alerts, a => a.Kind == DiskAlertKind.RapidHourlyGrowth && a.Severity == AlertSeverity.Warning);
        Assert.Contains(alerts, a => a.Kind == DiskAlertKind.RapidDirectoryGrowth && a.TargetPath == @"C:\Temp\BigLogs");
    }

    [Fact]
    public async Task DiskMonitoringService_CapturesRealFileChangesSnapshotsAndPrunes()
    {
        var dbDir = Path.Combine(_tempRoot, "db");
        var watchDir = Path.Combine(_tempRoot, "watch");
        Directory.CreateDirectory(dbDir);
        Directory.CreateDirectory(watchDir);

        var dbPath = Path.Combine(dbDir, "test.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await SchemaMigrator.MigrateAsync(factory, NullLogger.Instance);

        var settingsService = new JsonSettingsService(dbDir);
        using var service = new DiskMonitoringService(factory, settingsService, NullLogger<DiskMonitoringService>.Instance);

        await service.StartAsync([watchDir]);
        Assert.Equal(MonitoringState.Running, service.Status.State);

        var testFile = Path.Combine(watchDir, "sample.log");
        await File.WriteAllBytesAsync(testFile, new byte[64 * 1024]);
        await Task.Delay(300);
        using (var fs = new FileStream(testFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            await fs.WriteAsync(new byte[32 * 1024]);
        }
        await Task.Delay(400);

        var driveRoot = PathUtil.GetDriveRoot(watchDir);
        var changes = await service.GetRecentChangesAsync(driveRoot, limit: 50);
        Assert.Contains(changes, c => c.FullPath.Equals(testFile, StringComparison.OrdinalIgnoreCase));

        var folders = await service.GetTopGrowingFoldersAsync(driveRoot, TimeSpan.FromHours(1), 10);
        Assert.Contains(folders, f => f.DirectoryPath.Equals(watchDir, StringComparison.OrdinalIgnoreCase));

        var exts = await service.GetTopGrowingExtensionsAsync(driveRoot, TimeSpan.FromHours(1), 10);
        Assert.Contains(exts, e => e.Extension.Equals("log", StringComparison.OrdinalIgnoreCase));

        var snap = await service.CaptureSnapshotNowAsync(driveRoot);
        Assert.NotNull(snap);

        var timeline = await service.GetTimelineAsync(driveRoot, TimeSpan.FromHours(1));
        Assert.True(timeline.Count >= 1);

        service.Pause();
        Assert.Equal(MonitoringState.Paused, service.Status.State);

        service.Resume();
        Assert.Equal(MonitoringState.Running, service.Status.State);

        await service.StopAsync();
        Assert.Equal(MonitoringState.Stopped, service.Status.State);

        var pruned = await service.PruneExpiredDataAsync(retentionDays: 14);
        Assert.True(pruned >= 0);
    }
}
