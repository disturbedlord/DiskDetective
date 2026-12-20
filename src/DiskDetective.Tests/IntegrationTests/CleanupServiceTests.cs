using DiskDetective.Core.Classification;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Infrastructure.Cleanup;
using DiskDetective.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiskDetective.Tests.IntegrationTests;

public sealed class CleanupServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dbPath;
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteScanRepository _repo;
    private readonly SqliteClassificationService _cls;
    private readonly WindowsCleanupService _cleanup;

    public CleanupServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskDetectiveCleanupTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Combine(_tempRoot, "cleanup_test.db");
        _factory = new SqliteConnectionFactory(_dbPath);
        _repo = new SqliteScanRepository(_factory, NullLogger<SqliteScanRepository>.Instance);
        var engine = new ClassificationEngine();
        _cls = new SqliteClassificationService(_factory, engine, NullLogger<SqliteClassificationService>.Instance);
        _cleanup = new WindowsCleanupService(_factory, engine, _cls, _repo, NullLogger<WindowsCleanupService>.Instance);
    }

    [Fact]
    public async Task PreviewAsync_AndExecutePermanentDelete_DeletesEligibleTempFolderAndRecordsHistory()
    {
        await _repo.InitializeAsync();
        var victimDir = Path.Combine(_tempRoot, "disposable_cache");
        Directory.CreateDirectory(victimDir);
        var victimFile = Path.Combine(victimDir, "data.bin");
        await File.WriteAllBytesAsync(victimFile, new byte[4096]);

        var req = new CleanupRequestItem(null, null, victimDir, "disposable_cache", true, 4096, DeletabilityCategory.SafeToDelete);
        var preview = await _cleanup.PreviewAsync([req]);

        Assert.Equal(1, preview.EligibleCount);
        Assert.False(preview.HasReviewItems);
        Assert.Equal(CleanupItemStatus.Eligible, preview.Items[0].Status);

        var result = await _cleanup.ExecuteAsync(preview, CleanupAction.PermanentDelete, reviewConfirmed: false);
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(0, result.FailedOrBlockedCount);
        Assert.False(Directory.Exists(victimDir));

        var history = await _cleanup.GetHistoryAsync();
        Assert.Single(history);
        Assert.Equal(CleanupItemStatus.Succeeded, history[0].Status);
        Assert.Equal(CleanupAction.PermanentDelete, history[0].Action);
        Assert.Equal(victimDir, history[0].FullPath);
    }

    [Fact]
    public async Task PreviewAsync_DetectsLockedFileAsInUse_AndDoesNotForceDelete()
    {
        await _repo.InitializeAsync();
        var lockedFile = Path.Combine(_tempRoot, "locked.tmp");
        await File.WriteAllBytesAsync(lockedFile, new byte[1024]);

        await using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var req = new CleanupRequestItem(null, null, lockedFile, "locked.tmp", false, 1024, DeletabilityCategory.SafeToDelete);
        var preview = await _cleanup.PreviewAsync([req]);

        Assert.Equal(0, preview.EligibleCount);
        Assert.Equal(1, preview.InUseCount);
        Assert.Equal(CleanupItemStatus.InUse, preview.Items[0].Status);
        Assert.True(File.Exists(lockedFile));
    }

    [Fact]
    public async Task ExecuteAsync_RequiresReviewConfirmation_WhenReviewItemsPresent()
    {
        await _repo.InitializeAsync();
        // Disable builtin.safe.user-temp inside this isolated test DB so node_modules inside %TEMP%
        // classifies as ReviewBeforeDeleting without touching any real folder outside %TEMP%.
        await _cls.SetRuleEnabledAsync("builtin.safe.user-temp", false);

        var nodeModules = Path.Combine(_tempRoot, "react-proj", "node_modules");
        Directory.CreateDirectory(nodeModules);
        await File.WriteAllBytesAsync(Path.Combine(nodeModules, "index.js"), new byte[512]);

        var req = new CleanupRequestItem(null, null, nodeModules, "node_modules", true, 512, DeletabilityCategory.ReviewBeforeDeleting);
        var preview = await _cleanup.PreviewAsync([req]);

        Assert.Equal(1, preview.EligibleCount);
        Assert.True(preview.HasReviewItems);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _cleanup.ExecuteAsync(preview, CleanupAction.PermanentDelete, reviewConfirmed: false));
        Assert.True(Directory.Exists(nodeModules));

        var res = await _cleanup.ExecuteAsync(preview, CleanupAction.PermanentDelete, reviewConfirmed: true);
        Assert.Equal(1, res.SucceededCount);
        Assert.False(Directory.Exists(nodeModules));
    }

    [Fact]
    public async Task PreviewAsync_BlocksProtectedPath_AndBlocksReparsePoint()
    {
        await _repo.InitializeAsync();

        // 1. Protected Windows path is blocked without touching disk.
        var winReq = new CleanupRequestItem(null, null, @"C:\Windows\System32", "System32", true, 1000, DeletabilityCategory.Protected);
        var winPreview = await _cleanup.PreviewAsync([winReq]);
        Assert.Equal(0, winPreview.EligibleCount);
        Assert.Equal(1, winPreview.BlockedCount);
        Assert.Equal(CleanupItemStatus.Blocked, winPreview.Items[0].Status);

        // 2. Directory junction inside disposable temp tree is blocked and target survives.
        var targetDir = Path.Combine(_tempRoot, "junction_target");
        Directory.CreateDirectory(targetDir);
        var sentinel = Path.Combine(targetDir, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "keep");

        var junctionDir = Path.Combine(_tempRoot, "junction_link");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionDir}\" \"{targetDir}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        }))
        {
            p?.WaitForExit(5000);
        }

        if (Directory.Exists(junctionDir))
        {
            var jReq = new CleanupRequestItem(null, null, junctionDir, "junction_link", true, 100, DeletabilityCategory.SafeToDelete);
            var jPreview = await _cleanup.PreviewAsync([jReq]);
            Assert.Equal(CleanupItemStatus.Blocked, jPreview.Items[0].Status);
            Assert.True(File.Exists(sentinel));
        }
    }

    public void Dispose()
    {
        try
        {
            // Clean up any junction safely without deleting target first.
            var junctionDir = Path.Combine(_tempRoot, "junction_link");
            if (Directory.Exists(junctionDir))
            {
                Directory.Delete(junctionDir, recursive: false);
            }

            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
