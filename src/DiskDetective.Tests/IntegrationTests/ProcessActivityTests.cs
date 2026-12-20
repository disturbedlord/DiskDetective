using DiskDetective.Core.Models;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.ProcessTracing;
using DiskDetective.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DiskDetective.Tests.IntegrationTests;

public sealed class ProcessActivityTests : IDisposable
{
    private readonly string _tempDir;

    public ProcessActivityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskDetective_ProcTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void ProcessActivityAggregator_TracksEtwPerFileAndIoCountersWithConfidence()
    {
        var agg = new ProcessActivityAggregator();
        var t0 = DateTimeOffset.UtcNow;

        agg.RecordEtwWrite(4242, "dockerd", @"C:\Program Files\Docker\dockerd.exe", @"C:\Users\dev\AppData\Local\Docker\wsl\data\ext4.vhdx", 500_000, t0);
        agg.RecordEtwWrite(4242, "dockerd", @"C:\Program Files\Docker\dockerd.exe", @"C:\Users\dev\AppData\Local\Docker\wsl\data\ext4.vhdx", 300_000, t0.AddSeconds(10));
        agg.RecordIoCounterDelta(9999, "chrome", @"C:\Program Files\Google\Chrome\chrome.exe", 200_000, 15, t0.AddSeconds(5));
        agg.RecordEtwWrite(4, "System", null, @"C:\pagefile.sys", 100_000, t0.AddSeconds(6));

        var top = agg.GetTopProcesses(10);
        Assert.Equal(3, top.Count);
        Assert.Equal(AttributionConfidence.Low, top[2].Confidence);

        var docker = top[0];
        Assert.Equal(4242, docker.ProcessId);
        Assert.Equal(800_000, docker.BytesWritten);
        Assert.Equal(2, docker.WriteOperations);
        Assert.Equal(AttributionConfidence.High, docker.Confidence);
        Assert.Equal(@"C:\Users\dev\AppData\Local\Docker\wsl\data", docker.PrimaryLocation);
        Assert.Single(docker.RecentFiles);

        var chrome = top[1];
        Assert.Equal(9999, chrome.ProcessId);
        Assert.Equal(200_000, chrome.BytesWritten);
        Assert.Equal(AttributionConfidence.Medium, chrome.Confidence);

        var deltas = agg.ConsumePendingPersistenceDeltas(t0.AddSeconds(15));
        Assert.Equal(3, deltas.Count);
        Assert.Empty(agg.ConsumePendingPersistenceDeltas(t0.AddSeconds(20)));

        agg.Reset();
        Assert.Empty(agg.GetTopProcesses(10));
    }

    [Fact]
    public async Task WindowsProcessActivityService_StartsSamplesStopsAndPersists()
    {
        var dbPath = Path.Combine(_tempDir, "proc.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await SchemaMigrator.MigrateAsync(factory, NullLogger.Instance);

        var settings = new JsonSettingsService(_tempDir);
        var updated = settings.Current.Clone();
        updated.HideSelfFromMonitoring = false;
        await settings.SaveAsync(updated);

        using var service = new WindowsProcessActivityService(factory, settings, NullLogger<WindowsProcessActivityService>.Instance);
        await service.StartAsync();
        Assert.Equal(ProcessTracingState.Running, service.Status.State);

        // Perform a real file write in this process so GetProcessIoCounters or ETW observes activity
        var tempFile = Path.Combine(_tempDir, "write_probe.bin");
        await File.WriteAllBytesAsync(tempFile, new byte[256 * 1024]);
        await Task.Delay(2500);

        await service.StopAsync();
        Assert.Equal(ProcessTracingState.Stopped, service.Status.State);

        var history = await service.GetPersistedHistoryAsync(50);
        Assert.NotNull(history);

        var pruned = await service.PruneHistoryAsync(14);
        Assert.True(pruned >= 0);
    }
}
