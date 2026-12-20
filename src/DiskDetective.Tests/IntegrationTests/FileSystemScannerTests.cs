using System.Security.AccessControl;
using System.Security.Principal;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Windows;
using DiskDetective.Scanner.DirectoryScanning;
using DiskDetective.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace DiskDetective.Tests.IntegrationTests;

public sealed class FileSystemScannerTests
{
    private readonly ITestOutputHelper _output;
    private readonly WindowsFileAllocationInfo _alloc = new();
    private readonly StorageCategoryResolver _resolver = new(new KnownFolders(null, null, null, null, null));

    public FileSystemScannerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private FileSystemScanner CreateScanner() =>
        new(_alloc, _resolver, NullLogger<FileSystemScanner>.Instance);

    [Fact]
    public void StandardTree_RollsUpSizesPreventsLoopsAndRespectsThreshold()
    {
        using var tree = new TestTree();
        tree.BuildStandardTree();

        var expectedLogical = 0L + 100 + 5_000 + 1_500_000 + 3_000_000 + 2_000 + 4_000;
        var sink = new InMemoryScanSink();
        var options = new ScanOptions(tree.RootPath, [], 1_000_000, 2, HardLinkMode.Off, null);

        var result = CreateScanner().Scan(1, options, sink, null, new PauseToken(), CancellationToken.None);

        Assert.Equal(7, result.Files);
        Assert.Equal(expectedLogical, result.LogicalBytes);
        Assert.True(result.AllocatedBytes >= result.LogicalBytes);

        // Threshold 1 MB -> only large1.bin (1.5 MB) and large2.vhdx (3 MB) emitted as files
        var files = sink.Entries.Where(e => !e.IsDirectory).ToList();
        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.Name == "large1.bin");
        Assert.Contains(files, f => f.Name == "large2.vhdx");

        // EmptyDir flagged
        var emptyDir = sink.Entries.Single(e => e.IsDirectory && e.Name == "EmptyDir");
        Assert.True(emptyDir.Flags.HasFlag(EntryFlags.EmptyDirectory));

        // Junctions skipped & not traversed (no infinite loop)
        Assert.Contains(sink.Issues, i => i.Kind == ScanIssueKind.ReparsePointSkipped && i.Path == tree.JunctionPath);
        Assert.Contains(sink.Issues, i => i.Kind == ScanIssueKind.ReparsePointSkipped && i.Path == tree.LoopJunctionPath);
        if (tree.SymlinksSupported && tree.SymlinkPath is not null)
        {
            Assert.Contains(sink.Issues, i => i.Kind == ScanIssueKind.ReparsePointSkipped && i.Path == tree.SymlinkPath);
        }
        else
        {
            _output.WriteLine("Symlink assertion skipped: OS/user does not permit creating directory symlinks.");
        }

        // Cluster size rounding check for 5,000-byte file (using threshold 0)
        var sinkAll = new InMemoryScanSink();
        var resAll = CreateScanner().Scan(2, new ScanOptions(tree.RootPath, [], 0, 1, HardLinkMode.Off, null), sinkAll, null, new PauseToken(), CancellationToken.None);
        Assert.Equal(7, sinkAll.Entries.Count(e => !e.IsDirectory));
        var cluster = _alloc.GetClusterSize(tree.RootPath);
        Assert.True(cluster > 0);
        var med = sinkAll.Entries.Single(e => e.Name == "medium.bin");
        Assert.Equal(PathUtil.RoundUpToCluster(5_000, cluster), med.AllocatedSize);
        Assert.Equal(AllocatedSizeSource.Estimated, med.AllocatedSource);

        // Category & extension stats sum to total logical bytes
        Assert.Equal(resAll.LogicalBytes, resAll.Categories.Sum(c => c.LogicalBytes));
        Assert.Equal(resAll.LogicalBytes, resAll.Extensions.Sum(e => e.LogicalBytes));

        // Entry IDs unique & every non-root ParentEntryId references an emitted directory
        var dirIds = sinkAll.Entries.Where(e => e.IsDirectory).Select(e => e.EntryId).ToHashSet();
        Assert.Equal(sinkAll.Entries.Count, sinkAll.Entries.Select(e => e.EntryId).Distinct().Count());
        foreach (var e in sinkAll.Entries.Where(x => x.ParentEntryId.HasValue))
        {
            Assert.Contains(e.ParentEntryId!.Value, dirIds);
        }
    }

    [Fact]
    public void HardLinkDeduplication_AllVsOff()
    {
        using var tree = new TestTree();
        var orig = tree.CreateFile(@"links\original.bin", 2_000_000);
        var link = Path.Combine(tree.RootPath, @"links\hardlink.bin");
        if (!TestTree.TryCreateHardLink(link, orig))
        {
            _output.WriteLine("Hard link creation unsupported on this volume; skipping.");
            return;
        }

        var sinkDedup = new InMemoryScanSink();
        var resDedup = CreateScanner().Scan(1, new ScanOptions(tree.RootPath, [], 0, 1, HardLinkMode.All, null), sinkDedup, null, new PauseToken(), CancellationToken.None);
        Assert.Equal(2, resDedup.Files);
        Assert.Equal(2_000_000, resDedup.LogicalBytes);
        Assert.Single(sinkDedup.Entries.Where(e => e.Flags.HasFlag(EntryFlags.HardLinkDuplicate)));

        var sinkOff = new InMemoryScanSink();
        var resOff = CreateScanner().Scan(2, new ScanOptions(tree.RootPath, [], 0, 1, HardLinkMode.Off, null), sinkOff, null, new PauseToken(), CancellationToken.None);
        Assert.Equal(2, resOff.Files);
        Assert.Equal(4_000_000, resOff.LogicalBytes);
    }

    [Fact]
    public void ExcludedPath_IsSkippedWithIssue()
    {
        using var tree = new TestTree();
        tree.CreateFile(@"Keep\a.bin", 1_000);
        var excludedDir = tree.CreateDirectory("SkipMe");
        tree.CreateFile(@"SkipMe\b.bin", 5_000_000);

        var sink = new InMemoryScanSink();
        var result = CreateScanner().Scan(1, new ScanOptions(tree.RootPath, [excludedDir], 0, 1, HardLinkMode.Off, null), sink, null, new PauseToken(), CancellationToken.None);

        Assert.Equal(1, result.Files);
        Assert.Equal(1_000, result.LogicalBytes);
        Assert.Contains(sink.Issues, i => i.Kind == ScanIssueKind.Excluded && i.Path == excludedDir);
    }

    [Fact]
    public void AccessDeniedDirectory_HandledGracefullyAndMarksParentIncomplete()
    {
        using var tree = new TestTree();
        tree.CreateFile(@"ok\file.txt", 123);
        var lockedDir = tree.CreateDirectory(@"locked");
        tree.CreateFile(@"locked\secret.txt", 999);

        var currentUser = WindowsIdentity.GetCurrent().User!;
        var denyRule = new FileSystemAccessRule(currentUser, FileSystemRights.ListDirectory, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
        var dirInfo = new DirectoryInfo(lockedDir);
        var originalSecurity = dirInfo.GetAccessControl();
        var modifiedSecurity = dirInfo.GetAccessControl();
        modifiedSecurity.AddAccessRule(denyRule);

        try
        {
            dirInfo.SetAccessControl(modifiedSecurity);
            var sink = new InMemoryScanSink();
            var result = CreateScanner().Scan(1, new ScanOptions(tree.RootPath, [], 0, 1, HardLinkMode.Off, null), sink, null, new PauseToken(), CancellationToken.None);

            Assert.True(result.Errors >= 1);
            Assert.Contains(sink.Issues, i => i.Kind == ScanIssueKind.AccessDenied);
            var root = sink.Entries.Single(e => e.ParentEntryId is null);
            Assert.True(root.Flags.HasFlag(EntryFlags.Incomplete));
        }
        finally
        {
            try { dirInfo.SetAccessControl(originalSecurity); } catch { }
        }
    }

    [Fact]
    public void Cancellation_ThrowsOperationCanceledException()
    {
        using var tree = new TestTree();
        for (var i = 0; i < 600; i++)
        {
            tree.CreateFile($@"d{i}\f.txt", 10);
        }

        using var cts = new CancellationTokenSource();
        var sink = new CancelingSink(cts, cancelAfterCount: 5);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            CreateScanner().Scan(1, new ScanOptions(tree.RootPath, [], 0, 1, HardLinkMode.Off, null), sink, null, new PauseToken(), cts.Token));
    }

    [Fact]
    public async Task PauseAndResume_HaltsProgressUntilResumed()
    {
        using var tree = new TestTree();
        for (var i = 0; i < 1200; i++)
        {
            tree.CreateFile($@"p{i}\f.txt", 10);
        }

        using var pause = new PauseToken();
        var pausedAt = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        ScanProgress? latest = null;
        var progress = new SyncProgress(p =>
        {
            latest = p;
            if (!pause.IsPaused && p.DirectoriesScanned >= 5)
            {
                pause.Pause();
                pausedAt.TrySetResult(p.DirectoriesScanned);
            }
        });

        var scanTask = Task.Run(() =>
            CreateScanner().Scan(1, new ScanOptions(tree.RootPath, [], 0, 1, HardLinkMode.Off, null), new InMemoryScanSink(), progress, pause, CancellationToken.None));

        var winner = await Task.WhenAny(pausedAt.Task, scanTask);
        if (winner == pausedAt.Task)
        {
            await Task.Delay(350);
            var snap1 = latest?.DirectoriesScanned ?? 0;
            await Task.Delay(300);
            var snap2 = latest?.DirectoriesScanned ?? 0;
            Assert.Equal(snap1, snap2);
            pause.Resume();
        }

        var result = await scanTask;
        Assert.Equal(1200, result.Files);
    }

    [Fact]
    public async Task ConcurrentScans_ProduceIndependentAccurateTotals()
    {
        using var tree1 = new TestTree();
        using var tree2 = new TestTree();
        tree1.CreateFile("a.bin", 100_000);
        tree2.CreateFile("b.bin", 250_000);

        var t1 = Task.Run(() => CreateScanner().Scan(1, new ScanOptions(tree1.RootPath, [], 0, 2, HardLinkMode.Off, null), new InMemoryScanSink(), null, new PauseToken(), CancellationToken.None));
        var t2 = Task.Run(() => CreateScanner().Scan(2, new ScanOptions(tree2.RootPath, [], 0, 2, HardLinkMode.Off, null), new InMemoryScanSink(), null, new PauseToken(), CancellationToken.None));

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(100_000, results[0].LogicalBytes);
        Assert.Equal(250_000, results[1].LogicalBytes);
    }

    private sealed class SyncProgress(Action<ScanProgress> action) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => action(value);
    }

    private sealed class CancelingSink(CancellationTokenSource cts, int cancelAfterCount) : DiskDetective.Core.Interfaces.IScanSink
    {
        private int _count;

        public void WriteEntry(in ScanEntryRecord record)
        {
            if (Interlocked.Increment(ref _count) >= cancelAfterCount)
            {
                cts.Cancel();
            }
        }

        public void WriteIssue(ScanIssue issue) { }
    }
}
