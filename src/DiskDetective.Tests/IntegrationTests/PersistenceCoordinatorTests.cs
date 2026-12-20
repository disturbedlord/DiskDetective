using DiskDetective.Core.Classification;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.Services;
using DiskDetective.Infrastructure.Settings;
using DiskDetective.Infrastructure.Windows;
using DiskDetective.Scanner.DirectoryScanning;
using DiskDetective.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiskDetective.Tests.IntegrationTests;

public sealed class PersistenceCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteScanRepository _repo;
    private readonly SqliteStorageStatisticsService _stats;
    private readonly SqliteScanHistoryService _history;

    public PersistenceCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskDetectiveDbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
        _factory = new SqliteConnectionFactory(_dbPath);
        _repo = new SqliteScanRepository(_factory, NullLogger<SqliteScanRepository>.Instance);
        _stats = new SqliteStorageStatisticsService(_factory);
        _history = new SqliteScanHistoryService(_factory);
    }

    [Fact]
    public async Task Migrations_AreIdempotent()
    {
        await _repo.InitializeAsync();
        await _repo.InitializeAsync();

        await using var conn = await _factory.OpenConnectionAsync();
        var version = await SchemaMigrator.GetUserVersionAsync(conn);
        Assert.Equal(8, version);
    }

    [Fact]
    public async Task CompactAsync_TruncatesWalAndDoesNotIncreaseSize()
    {
        await _repo.InitializeAsync();
        var maint = new SqliteDatabaseMaintenance(_factory);
        var before = maint.GetDatabaseSizeBytes();
        await maint.CompactAsync();
        var after = maint.GetDatabaseSizeBytes();
        Assert.True(after <= before, $"Expected compacted size ({after}) <= before ({before}).");
    }

    [Fact]
    public async Task ReconcileMissingEntries_RemovesEmptiedCleanupFolderFromClassifications()
    {
        await _repo.InitializeAsync();
        var cacheDir = Path.Combine(_tempDir, "my-app", "node_modules");
        Directory.CreateDirectory(cacheDir);
        var tempFile = Path.Combine(cacheDir, "bundle.js");
        await File.WriteAllBytesAsync(tempFile, new byte[2 * 1024 * 1024]);

        var drive = new DriveSnapshot(PathUtil.GetDriveRoot(cacheDir), "OS", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 1_000_000_000, 500_000_000, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var session = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(drive.RootPath, [], 0, 1, HardLinkMode.Off, null), "{}");
        var now = DateTime.UtcNow;

        await using (var writer = _repo.CreateWriter(session.Id))
        {
            writer.WriteEntry(new ScanEntryRecord(1, null, drive.RootPath, drive.RootPath, null, true, 2 * 1024 * 1024, 2 * 1024 * 1024, AllocatedSizeSource.Estimated, 1, 1, 0, 0, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(2, 1, cacheDir, "node_modules", null, true, 2 * 1024 * 1024, 2 * 1024 * 1024, AllocatedSizeSource.Estimated, 1, 0, 1, 2 * 1024 * 1024, now, now, FileAttributes.Directory, EntryFlags.None));
            await writer.CompleteAsync();
        }

        await _repo.CompleteSessionAsync(session.Id, ScanStatus.Completed, new ScanResult(1, 2, 2 * 1024 * 1024, 2 * 1024 * 1024, 0, 0, TimeSpan.FromMilliseconds(10), [], []), null, hasDetails: true);

        var clsService = new SqliteClassificationService(_factory, new ClassificationEngine(), NullLogger<SqliteClassificationService>.Instance);
        await clsService.ClassifyScanAsync(session.Id, forceReclassify: true);
        var before = await clsService.QueryItemsAsync(new ClassificationQuery(session.Id));
        Assert.Contains(before, i => i.FullPath.Equals(cacheDir, StringComparison.OrdinalIgnoreCase));

        // User deletes the contents of the folder (leaving the empty folder on disk).
        File.Delete(tempFile);
        Assert.True(Directory.Exists(cacheDir));

        var reconciled = await _repo.ReconcileMissingEntriesAsync(session.Id, [cacheDir]);
        Assert.True(reconciled >= 1);

        var remaining = await clsService.QueryItemsAsync(new ClassificationQuery(session.Id));
        Assert.DoesNotContain(remaining, i => i.FullPath.Equals(cacheDir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ApplicationDiscoveryService_PersistsAndLoadsProfiles()
    {
        await _repo.InitializeAsync();
        var drive = new DriveSnapshot(@"C:\", "OS", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 1_000_000_000, 500_000_000, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var session = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(@"C:\", [], 0, 1, HardLinkMode.Off, null), "{}");
        const long mb = 1024L * 1024L;
        var now = DateTime.UtcNow;

        await using (var writer = _repo.CreateWriter(session.Id))
        {
            writer.WriteEntry(new ScanEntryRecord(1, null, @"C:\", @"C:\", null, true, 500 * mb, 500 * mb, AllocatedSizeSource.Estimated, 3, 2, 1, 100 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(2, 1, @"C:\Users\dev\AppData\Local\npm-cache", "npm-cache", null, true, 200 * mb, 200 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 200 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(3, 1, @"C:\Program Files\MyApp", "MyApp", null, true, 150 * mb, 150 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 150 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            await writer.CompleteAsync();
        }
        await _repo.CompleteSessionAsync(session.Id, ScanStatus.Completed, new ScanResult(2, 3, 500 * mb, 500 * mb, 0, 0, TimeSpan.FromSeconds(1), [], []), null, hasDetails: true);

        var provider = new StubInstalledAppsProvider([new InstalledAppRegistration("MyApp Suite", "Acme", "1.0", @"C:\Program Files\MyApp", null)]);
        var service = new SqliteApplicationDiscoveryService(_factory, provider, NullLogger<SqliteApplicationDiscoveryService>.Instance);

        var first = await service.DiscoverAsync(session.Id);
        Assert.Equal(2, first.Count);
        Assert.Contains(first, p => p.ApplicationName == "Node.js & Web Projects" && p.TotalAllocatedBytes == 200 * mb);
        Assert.Contains(first, p => p.ApplicationName == "MyApp Suite" && p.Publisher == "Acme" && p.TotalAllocatedBytes == 150 * mb);

        // Cached reload from SQLite returns identical profiles
        var cached = await service.DiscoverAsync(session.Id, forceRefresh: false);
        Assert.Equal(first.Count, cached.Count);
        var summary = await service.GetSummaryAsync(session.Id);
        Assert.Equal(350 * mb, summary.TotalAppBytes);
    }

    [Fact]
    public async Task PruneDeletedPaths_AndReconcileMissing_RemovesStaleRowsAndUpdatesParentSizes()
    {
        await _repo.InitializeAsync();
        using var tree = new TestTree();
        var keepFile = tree.CreateFile(@"keep\stay.bin", 10 * 1024);
        var goneFile = tree.CreateFile(@"gone\remove.bin", 20 * 1024);
        var siblingDir = tree.CreateFile(@"gone2\sibling.bin", 15 * 1024);
        var goneDir = Path.GetDirectoryName(goneFile)!;
        var gone2Dir = Path.GetDirectoryName(siblingDir)!;

        var drive = new DriveSnapshot(PathUtil.GetDriveRoot(tree.RootPath), "Test", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 1_000_000_000, 500_000_000, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var session = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(tree.RootPath, [], 0, 1, HardLinkMode.Off, null), "{}");
        var now = DateTime.UtcNow;

        await using (var writer = _repo.CreateWriter(session.Id))
        {
            writer.WriteEntry(new ScanEntryRecord(1, null, tree.RootPath, "root", null, true, 45 * 1024, 45 * 1024, AllocatedSizeSource.Estimated, 3, 3, 0, 0, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(2, 1, Path.GetDirectoryName(keepFile)!, "keep", null, true, 10 * 1024, 10 * 1024, AllocatedSizeSource.Estimated, 1, 0, 1, 10 * 1024, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(3, 2, keepFile, "stay.bin", "bin", false, 10 * 1024, 10 * 1024, AllocatedSizeSource.Estimated, 1, 0, 0, 0, now, now, FileAttributes.Normal, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(4, 1, goneDir, "gone", null, true, 20 * 1024, 20 * 1024, AllocatedSizeSource.Estimated, 1, 0, 1, 20 * 1024, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(5, 4, goneFile, "remove.bin", "bin", false, 20 * 1024, 20 * 1024, AllocatedSizeSource.Estimated, 1, 0, 0, 0, now, now, FileAttributes.Normal, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(6, 1, gone2Dir, "gone2", null, true, 15 * 1024, 15 * 1024, AllocatedSizeSource.Estimated, 1, 0, 1, 15 * 1024, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(7, 6, siblingDir, "sibling.bin", "bin", false, 15 * 1024, 15 * 1024, AllocatedSizeSource.Estimated, 1, 0, 0, 0, now, now, FileAttributes.Normal, EntryFlags.None));
            await writer.CompleteAsync();
        }
        await _repo.CompleteSessionAsync(session.Id, ScanStatus.Completed, new ScanResult(3, 4, 45 * 1024, 45 * 1024, 0, 0, TimeSpan.FromSeconds(1), [], []), null, hasDetails: true);

        // Delete 'gone' externally, leaving 'gone2' (sibling prefix!) and 'keep' intact.
        Directory.Delete(goneDir, recursive: true);

        var pruned = await _repo.ReconcileMissingEntriesAsync(session.Id, [goneDir, gone2Dir, keepFile]);
        Assert.Equal(1, pruned);

        // Root size decremented from 45 KB to 25 KB
        var root = await _stats.GetRootEntryAsync(session.Id);
        Assert.NotNull(root);
        Assert.Equal(25 * 1024, root!.AllocatedSize);

        // Sibling 'gone2' MUST NOT be touched by prefix match on 'gone'
        Assert.NotNull(await _stats.GetEntryAsync(session.Id, 6));
        Assert.NotNull(await _stats.GetEntryAsync(session.Id, 7));
        // 'gone' and its child MUST be removed
        Assert.Null(await _stats.GetEntryAsync(session.Id, 4));
        Assert.Null(await _stats.GetEntryAsync(session.Id, 5));
    }

    private sealed class StubInstalledAppsProvider(IReadOnlyList<InstalledAppRegistration> apps) : IInstalledAppsProvider
    {
        public IReadOnlyList<InstalledAppRegistration> GetInstalledApps() => apps;
    }

    [Fact]
    public async Task ClassificationService_PersistsResultsAndRespectsCustomRules()
    {
        await _repo.InitializeAsync();
        var cls = new SqliteClassificationService(_factory, new ClassificationEngine(), NullLogger<SqliteClassificationService>.Instance);

        var drive = new DriveSnapshot(@"C:\", "OS", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 1_000_000_000, 500_000_000, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var session = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(@"C:\", [], 0, 1, HardLinkMode.Off, null), "{}");
        const long mb = 1024L * 1024L;
        var now = DateTime.UtcNow;

        await using (var writer = _repo.CreateWriter(session.Id))
        {
            writer.WriteEntry(new ScanEntryRecord(1, null, @"C:\", @"C:\", null, true, 500 * mb, 500 * mb, AllocatedSizeSource.Estimated, 5, 4, 1, 100 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(2, 1, @"C:\Windows\WinSxS", "WinSxS", null, true, 200 * mb, 200 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 200 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(3, 1, @"C:\Users\dev\AppData\Local\Temp", "Temp", null, true, 120 * mb, 120 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 120 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(4, 1, @"C:\Projects\web\node_modules", "node_modules", null, true, 80 * mb, 80 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 80 * mb, now.AddDays(-120), now.AddDays(-120), FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(5, 1, @"C:\Custom\ScratchCache", "ScratchCache", null, true, 50 * mb, 50 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 50 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            await writer.CompleteAsync();
        }
        await _repo.CompleteSessionAsync(session.Id, ScanStatus.Completed, new ScanResult(4, 5, 500 * mb, 500 * mb, 0, 0, TimeSpan.FromSeconds(1), [], []), null, hasDetails: true);

        var summary = await cls.ClassifyScanAsync(session.Id);
        Assert.Equal(120 * mb, summary.SafeBytes);
        Assert.Equal(1, summary.SafeCount);
        Assert.Equal(80 * mb, summary.ReviewBytes);
        Assert.Equal(1, summary.StaleBuildCount);
        Assert.Equal(200 * mb, summary.ProtectedBytes);

        var staleItems = await cls.QueryItemsAsync(new ClassificationQuery(session.Id, StaleBuildsOnly: true));
        Assert.Single(staleItems);
        Assert.Equal("node_modules", staleItems[0].Name);

        // Save custom rule scoped to \Custom\ScratchCache and re-classify
        await cls.SaveCustomRuleAsync(new ClassificationRuleDefinition(
            "custom.scratch", "Custom Scratch Cache", "Test", DeletabilityCategory.SafeToDelete,
            ClassificationPatternKind.PathContains, @"\Custom\ScratchCache", null, null,
            true, false, true, 0.9, "Scratch cache", "Regenerated", "Clean", null,
            IsBuiltIn: false, IsEnabled: true, Priority: 850));

        var updated = await cls.ClassifyScanAsync(session.Id, forceReclassify: true);
        Assert.Equal(170 * mb, updated.SafeBytes);

        // Reject unscoped SafeToDelete rule
        await Assert.ThrowsAsync<ArgumentException>(() => cls.SaveCustomRuleAsync(new ClassificationRuleDefinition(
            "custom.unsafe", "Unsafe", "", DeletabilityCategory.SafeToDelete,
            ClassificationPatternKind.FileExtensionInFolder, "log", null, null,
            false, true, true, 0.9, "logs", "risk", "del", null,
            IsBuiltIn: false, IsEnabled: true, Priority: 500)));

        // Cleanup custom rule
        await cls.DeleteCustomRuleAsync("custom.scratch");
        var rules = await cls.GetRulesAsync();
        Assert.DoesNotContain(rules, r => r.RuleId == "custom.scratch");
    }

    [Fact]
    public async Task GetRebuildableArtifactsAsync_DetectsReactAndDotNetProjects()
    {
        await _repo.InitializeAsync();
        using var tree = new TestTree();
        tree.CreateFile(@"react-app\node_modules\pkg\bundle.js", 12 * 1024 * 1024);
        tree.CreateFile(@"react-app\.next\cache.bin", 11 * 1024 * 1024);

        var settings = new JsonSettingsService(_tempDir);
        await settings.SaveAsync(new AppSettings
        {
            LargeFileThresholdBytes = 1024 * 1024,
            HardLinkMode = HardLinkMode.Off
        });

        var resolver = new StorageCategoryResolver(new KnownFolders(null, null, null, null, null));
        var scanner = new FileSystemScanner(new WindowsFileAllocationInfo(), resolver, NullLogger<FileSystemScanner>.Instance);
        var discovery = new WindowsDriveDiscoveryService(new DriveMediaTypeDetector(), _repo, NullLogger<WindowsDriveDiscoveryService>.Instance);
        var coordinator = new ScanCoordinator(scanner, _repo, discovery, settings, NullLogger<ScanCoordinator>.Instance);

        var done = new TaskCompletionSource<ScanSessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.ScanFinished += (_, info) => done.TrySetResult(info);

        var session = await coordinator.StartScanAsync(tree.RootPath);
        var finished = await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ScanStatus.Completed, finished.Status);

        var artifacts = await _stats.GetRebuildableArtifactsAsync(session.Id, minAllocatedBytes: 10L * 1024 * 1024);
        Assert.Contains(artifacts, a => a.Entry.Name == "node_modules" && a.Origin == ArtifactOrigin.ReinstallableDependencies);
        Assert.Contains(artifacts, a => a.Entry.Name == ".next" && a.Origin == ArtifactOrigin.RebuildableOutput);

        // Verify paired .NET bin + obj detection through SQLite query (outside AppData\Local\Temp)
        var drive = new DriveSnapshot(@"C:\", "OS", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 1000, 500, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var dotnetSession = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(@"C:\", [], 0, 1, HardLinkMode.Off, null), "{}");
        const long mb = 1024L * 1024L;
        await using (var writer = _repo.CreateWriter(dotnetSession.Id))
        {
            writer.WriteEntry(new ScanEntryRecord(1, null, @"C:\Projects\dotnet-app", "dotnet-app", null, true, 24 * mb, 24 * mb, AllocatedSizeSource.Estimated, 2, 2, 0, 0, null, null, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(2, 1, @"C:\Projects\dotnet-app\bin", "bin", null, true, 12 * mb, 12 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 12 * mb, null, null, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(3, 1, @"C:\Projects\dotnet-app\obj", "obj", null, true, 12 * mb, 12 * mb, AllocatedSizeSource.Estimated, 1, 0, 1, 12 * mb, null, null, FileAttributes.Directory, EntryFlags.None));
            await writer.CompleteAsync();
        }
        await _repo.CompleteSessionAsync(dotnetSession.Id, ScanStatus.Completed, new ScanResult(2, 3, 24 * mb, 24 * mb, 0, 0, TimeSpan.FromSeconds(1), [], []), null, hasDetails: true);

        var dotnetArtifacts = await _stats.GetRebuildableArtifactsAsync(dotnetSession.Id, minAllocatedBytes: 10L * 1024 * 1024);
        Assert.Contains(dotnetArtifacts, a => a.Entry.Name == "bin" && a.Origin == ArtifactOrigin.RebuildableOutput);
        Assert.Contains(dotnetArtifacts, a => a.Entry.Name == "obj" && a.Origin == ArtifactOrigin.RebuildableOutput);
    }

    [Fact]
    public async Task SearchEntriesAsync_SupportsTextExtensionSizeAndDateFilters()
    {
        await _repo.InitializeAsync();
        var drive = new DriveSnapshot(@"S:\", "SearchTest", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 100_000, 50_000, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var session = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(@"S:\", [], 0, 1, HardLinkMode.Off, null), "{}");

        const long mb = 1024L * 1024L;
        var now = DateTime.UtcNow;
        await using (var writer = _repo.CreateWriter(session.Id))
        {
            writer.WriteEntry(new ScanEntryRecord(1, null, @"S:\", @"S:\", null, true, 1600 * mb, 1600 * mb, AllocatedSizeSource.Estimated, 3, 0, 3, 1600 * mb, now, now, FileAttributes.Directory, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(2, 1, @"S:\movie.mp4", "movie.mp4", "mp4", false, 1200 * mb, 1200 * mb, AllocatedSizeSource.Estimated, 1, 0, 0, 0, now.AddMonths(-8), now.AddMonths(-8), FileAttributes.Normal, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(3, 1, @"S:\archive.zip", "archive.zip", "zip", false, 300 * mb, 300 * mb, AllocatedSizeSource.Estimated, 1, 0, 0, 0, now.AddDays(-2), now.AddDays(-2), FileAttributes.Normal, EntryFlags.None));
            writer.WriteEntry(new ScanEntryRecord(4, 1, @"S:\notes.zip", "notes.zip", "zip", false, 100 * mb, 100 * mb, AllocatedSizeSource.Estimated, 1, 0, 0, 0, now.AddDays(-30), now.AddDays(-30), FileAttributes.Normal, EntryFlags.None));
            await writer.CompleteAsync();
        }
        await _repo.CompleteSessionAsync(session.Id, ScanStatus.Completed, new ScanResult(3, 1, 1600 * mb, 1600 * mb, 0, 0, TimeSpan.FromSeconds(1), [], []), null, hasDetails: true);

        // Text search
        var byText = await _stats.SearchEntriesAsync(new SearchEntriesQuery(session.Id, SearchText: "movie"));
        Assert.Single(byText.Items);
        Assert.Equal("movie.mp4", byText.Items[0].Name);

        // Extension filter
        var byExt = await _stats.SearchEntriesAsync(new SearchEntriesQuery(session.Id, Extension: ".ZIP"));
        Assert.Equal(2, byExt.TotalCount);
        Assert.Equal("archive.zip", byExt.Items[0].Name);

        // Min/Max size filter
        var bySize = await _stats.SearchEntriesAsync(new SearchEntriesQuery(session.Id, MinBytes: 200 * mb, MaxBytes: 500 * mb));
        Assert.Single(bySize.Items);
        Assert.Equal("archive.zip", bySize.Items[0].Name);

        // ModifiedBefore 6 months
        var oldFiles = await _stats.SearchEntriesAsync(new SearchEntriesQuery(session.Id, ModifiedBeforeUtc: now.AddMonths(-6)));
        Assert.Single(oldFiles.Items);
        Assert.Equal("movie.mp4", oldFiles.Items[0].Name);

        // ModifiedAfter 7 days
        var recentFiles = await _stats.SearchEntriesAsync(new SearchEntriesQuery(session.Id, ModifiedAfterUtc: now.AddDays(-7)));
        Assert.Single(recentFiles.Items);
        Assert.Equal("archive.zip", recentFiles.Items[0].Name);
    }

    [Fact]
    public async Task FolderSnapshots_SurvivePruning_AndComputeScanToScanGrowth()
    {
        await _repo.InitializeAsync();
        using var tree = new TestTree();
        tree.CreateFile(@"Alpha\base.bin", 12 * 1024 * 1024);
        tree.CreateFile(@"Stable\keep.bin", 12 * 1024 * 1024);

        var settings = new JsonSettingsService(_tempDir);
        await settings.SaveAsync(new AppSettings
        {
            LargeFileThresholdBytes = 1024 * 1024,
            DetailedScansToKeepPerDrive = 1,
            HardLinkMode = HardLinkMode.Off
        });

        var resolver = new StorageCategoryResolver(new KnownFolders(null, null, null, null, null));
        var scanner = new FileSystemScanner(new WindowsFileAllocationInfo(), resolver, NullLogger<FileSystemScanner>.Instance);
        var discovery = new WindowsDriveDiscoveryService(new DriveMediaTypeDetector(), _repo, NullLogger<WindowsDriveDiscoveryService>.Instance);
        var coordinator = new ScanCoordinator(scanner, _repo, discovery, settings, NullLogger<ScanCoordinator>.Instance);

        async Task<ScanSessionInfo> RunScanAsync()
        {
            var tcs = new TaskCompletionSource<ScanSessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? _, ScanSessionInfo info) => tcs.TrySetResult(info);
            coordinator.ScanFinished += Handler;
            try
            {
                await coordinator.StartScanAsync(tree.RootPath);
                return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally
            {
                coordinator.ScanFinished -= Handler;
            }
        }

        // First scan: baseline
        var scan1 = await RunScanAsync();
        Assert.Equal(ScanStatus.Completed, scan1.Status);

        var reportAfterOne = await _stats.GetFolderGrowthAsync(tree.RootPath, minDeltaBytes: 10L * 1024 * 1024);
        Assert.False(reportAfterOne.HasComparison);
        Assert.NotNull(reportAfterOne.LatestScan);

        // Grow Alpha by +30 MB and add a brand-new 20 MB folder Beta before second scan.
        tree.CreateFile(@"Alpha\extra.bin", 30 * 1024 * 1024);
        tree.CreateFile(@"Beta\fresh.bin", 20 * 1024 * 1024);

        var scan2 = await RunScanAsync();
        Assert.Equal(ScanStatus.Completed, scan2.Status);

        // Confirm scan 1's detailed file_entries were pruned while folder_snapshots survived.
        var recent = await _stats.GetRecentCompletedScansAsync(tree.RootPath, 5);
        Assert.True(recent.Count >= 2);
        var older = recent.First(s => s.Id == scan1.Id);
        Assert.False(older.HasDetails);

        var growth = await _stats.GetFolderGrowthAsync(tree.RootPath, minDeltaBytes: 10L * 1024 * 1024);
        Assert.True(growth.HasComparison);
        Assert.Equal(scan2.Id, growth.LatestScan!.Id);
        Assert.Equal(scan1.Id, growth.PreviousScan!.Id);
        Assert.True(growth.SnapshotFolderCountPrevious >= 2);
        Assert.True(growth.SnapshotFolderCountLatest >= 3);

        var alpha = growth.GrowingFolders.FirstOrDefault(g => g.Name == "Alpha");
        Assert.NotNull(alpha);
        Assert.True(alpha!.DeltaBytes >= 29L * 1024 * 1024);
        Assert.False(alpha.IsNew);
        Assert.NotNull(alpha.DeltaPercent);
        Assert.True(alpha.DeltaPercent!.Value > 200.0);

        var beta = growth.GrowingFolders.FirstOrDefault(g => g.Name == "Beta");
        Assert.NotNull(beta);
        Assert.True(beta!.IsNew);
        Assert.Null(beta.DeltaPercent);
        Assert.True(beta.DeltaBytes >= 19L * 1024 * 1024);

        // Verify lookup by path works against latest scan.
        var alphaEntryId = await _stats.FindEntryIdByPathAsync(scan2.Id, alpha.FullPath);
        Assert.NotNull(alphaEntryId);
    }

    [Fact]
    public async Task CoordinatorScan_PersistsQueriesAndPrunesOldScans()
    {
        await _repo.InitializeAsync();
        using var tree = new TestTree();
        tree.CreateFile(@"Alpha\big.bin", 2_000_000);
        tree.CreateFile(@"Alpha\small.txt", 500);
        tree.CreateFile(@"Beta\mid.bin", 1_200_000);

        var settings = new JsonSettingsService(_tempDir);
        await settings.SaveAsync(new AppSettings
        {
            LargeFileThresholdBytes = 1024 * 1024,
            DetailedScansToKeepPerDrive = 1,
            HardLinkMode = HardLinkMode.Off
        });

        var resolver = new StorageCategoryResolver(new KnownFolders(null, null, null, null, null));
        var scanner = new FileSystemScanner(new WindowsFileAllocationInfo(), resolver, NullLogger<FileSystemScanner>.Instance);
        var driveDiscovery = new WindowsDriveDiscoveryService(new DriveMediaTypeDetector(), _repo, NullLogger<WindowsDriveDiscoveryService>.Instance);
        var coordinator = new ScanCoordinator(scanner, _repo, driveDiscovery, settings, NullLogger<ScanCoordinator>.Instance);

        var finishedTcs = new TaskCompletionSource<ScanSessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.ScanFinished += (_, info) => finishedTcs.TrySetResult(info);

        var session1 = await coordinator.StartScanAsync(tree.RootPath);
        var finished1 = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ScanStatus.Completed, finished1.Status);
        Assert.Equal(3, finished1.TotalFiles);

        var root = await _stats.GetRootEntryAsync(session1.Id);
        Assert.NotNull(root);

        var children = await _stats.GetChildrenAsync(session1.Id, root!.EntryId, EntrySortField.LogicalSize, true, 1, 10);
        Assert.Equal(2, children.Items.Count);
        Assert.Equal("Alpha", children.Items[0].Name);

        var largest = await _stats.GetLargestFilesAsync(session1.Id, null, 0, 1, 10);
        Assert.Equal(2, largest.Items.Count);
        Assert.Equal("big.bin", largest.Items[0].Name);

        var crumbs = await _stats.GetBreadcrumbAsync(session1.Id, children.Items[0].EntryId);
        Assert.Equal(2, crumbs.Count);

        var extStats = await _stats.GetExtensionUsageAsync(session1.Id, 10);
        Assert.Contains(extStats, e => e.Extension == "bin");

        // Second scan prunes session1 detailed entries while keeping summary row
        finishedTcs = new TaskCompletionSource<ScanSessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session2 = await coordinator.StartScanAsync(tree.RootPath);
        var finished2 = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ScanStatus.Completed, finished2.Status);

        var sessions = await _history.GetSessionsAsync(1, 10);
        Assert.Equal(2, sessions.TotalCount);
        Assert.True(sessions.Items.Single(s => s.Id == session2.Id).HasDetails);
        Assert.False(sessions.Items.Single(s => s.Id == session1.Id).HasDetails);
        Assert.Null(await _stats.GetRootEntryAsync(session1.Id));

        var recentCompleted = await _stats.GetRecentCompletedScansAsync(tree.RootPath, 5);
        Assert.Equal(2, recentCompleted.Count);
        Assert.Equal(session2.Id, recentCompleted[0].Id);
        Assert.Equal(session1.Id, recentCompleted[1].Id);
    }

    [Fact]
    public async Task InitializeAsync_MarksUnfinishedSessionsAsInterruptedAndDeletesPartialEntries()
    {
        await _repo.InitializeAsync();
        var drive = new DriveSnapshot(@"Z:\", "Test", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 1000, 500, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var session = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(@"Z:\", [], 0, 1, HardLinkMode.Off, null), "{}");

        await using (var writer = _repo.CreateWriter(session.Id))
        {
            writer.WriteEntry(new ScanEntryRecord(1, null, @"Z:\", @"Z:\", null, true, 100, 100, AllocatedSizeSource.Exact, 1, 0, 1, 100, null, null, FileAttributes.Directory, EntryFlags.None));
            await writer.CompleteAsync();
        }

        await _repo.InitializeAsync();

        var sessions = await _history.GetSessionsAsync(1, 10);
        var updated = sessions.Items.Single(s => s.Id == session.Id);
        Assert.Equal(ScanStatus.Interrupted, updated.Status);
        Assert.False(updated.HasDetails);
        Assert.Null(await _stats.GetRootEntryAsync(session.Id));
    }

    [Fact]
    public async Task WriterFault_SurfacesOnCompleteAsync()
    {
        await _repo.InitializeAsync();
        var drive = new DriveSnapshot(@"Y:\", "Test", "NTFS", DriveType.Fixed, DriveMediaType.Ssd, 1000, 500, true, null, null);
        var driveId = await _repo.UpsertDriveAsync(drive);
        var session = await _repo.CreateSessionAsync(driveId, drive, new ScanOptions(@"Y:\", [], 0, 1, HardLinkMode.Off, null), "{}");

        await using var writer = new SqliteScanWriter(
            _factory,
            session.Id,
            CancellationToken.None,
            beforeExecuteHook: _ => throw new InvalidOperationException("Simulated SQLite write failure"));

        writer.WriteEntry(new ScanEntryRecord(1, null, @"Y:\", @"Y:\", null, true, 0, 0, AllocatedSizeSource.Exact, 0, 0, 0, 0, null, null, FileAttributes.Directory, EntryFlags.None));
        var ex = await Assert.ThrowsAsync<IOException>(() => writer.CompleteAsync());
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
