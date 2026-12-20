using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.Services;
using DiskDetective.Infrastructure.Settings;
using DiskDetective.Infrastructure.Windows;
using DiskDetective.Scanner.DirectoryScanning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace DiskDetective.Tests.IntegrationTests;

public sealed class RealDriveSmokeTests
{
    private readonly ITestOutputHelper _output;

    public RealDriveSmokeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task RealDriveScan_ReadOnlySmokeTest()
    {
        var root = Environment.GetEnvironmentVariable("DISKDETECTIVE_REAL_SCAN");
        if (string.IsNullOrWhiteSpace(root))
        {
            _output.WriteLine("Skipped RealDriveSmokeTests (set DISKDETECTIVE_REAL_SCAN e.g. 'C:\\' to run).");
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "DiskDetectiveRealSmoke_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "smoke.db");
            var factory = new SqliteConnectionFactory(dbPath);
            var repo = new SqliteScanRepository(factory, NullLogger<SqliteScanRepository>.Instance);
            await repo.InitializeAsync();

            var settings = new JsonSettingsService(tempDir);
            await settings.SaveAsync(new AppSettings
            {
                LargeFileThresholdBytes = 1024L * 1024L, // 1 MiB
                HardLinkMode = HardLinkMode.WindowsDirectoryOnly,
                DetailedScansToKeepPerDrive = 1
            });

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var resolver = new StorageCategoryResolver(new KnownFolders(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                string.IsNullOrWhiteSpace(userProfile) ? null : Path.GetDirectoryName(userProfile)));

            var scanner = new FileSystemScanner(new WindowsFileAllocationInfo(), resolver, NullLogger<FileSystemScanner>.Instance);
            var discovery = new WindowsDriveDiscoveryService(new DriveMediaTypeDetector(), repo, NullLogger<WindowsDriveDiscoveryService>.Instance);
            var coordinator = new ScanCoordinator(scanner, repo, discovery, settings, NullLogger<ScanCoordinator>.Instance);

            var done = new TaskCompletionSource<ScanSessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.ScanFinished += (_, info) => done.TrySetResult(info);

            await coordinator.StartScanAsync(root);
            var result = await done.Task.WaitAsync(TimeSpan.FromMinutes(15));

            var dbSize = new SqliteDatabaseMaintenance(factory).GetDatabaseSizeBytes();
            _output.WriteLine($"Drive={result.RootPath} Status={result.Status}");
            _output.WriteLine($"Files={result.TotalFiles:N0} Dirs={result.TotalDirectories:N0}");
            _output.WriteLine($"Logical={PathUtil.FormatBytes(result.TotalBytesScanned)} Allocated={PathUtil.FormatBytes(result.TotalAllocatedBytes)}");
            _output.WriteLine($"Speed={result.FilesPerSecond:0} files/s Errors={result.ErrorCount:N0} Skipped={result.SkippedCount:N0}");
            _output.WriteLine($"Duration={result.Duration} DbSize={PathUtil.FormatBytes(dbSize)}");

            Assert.Equal(ScanStatus.Completed, result.Status);
            Assert.True(result.TotalFiles > 10_000, $"Expected > 10,000 files, got {result.TotalFiles}");
            Assert.True(result.TotalBytesScanned > 0);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }
}
