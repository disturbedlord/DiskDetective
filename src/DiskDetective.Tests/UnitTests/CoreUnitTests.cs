using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Settings;

namespace DiskDetective.Tests.UnitTests;

public sealed class StorageCategoryResolverTests
{
    private readonly StorageCategoryResolver _resolver = new(new KnownFolders(
        @"C:\Windows",
        @"C:\Program Files",
        @"C:\Program Files (x86)",
        @"C:\ProgramData",
        @"C:\Users"));

    [Fact]
    public void ResolvesLocationsAndPrecedence()
    {
        Assert.Equal(StorageCategory.Windows, _resolver.ResolveDirectory(@"C:\Windows\System32", "System32", StorageCategory.Other));
        Assert.Equal(StorageCategory.ProgramFiles, _resolver.ResolveDirectory(@"C:\Program Files\App", "App", StorageCategory.Other));
        Assert.Equal(StorageCategory.ProgramFiles, _resolver.ResolveDirectory(@"C:\Program Files (x86)\App", "App", StorageCategory.Other));
        Assert.Equal(StorageCategory.ProgramData, _resolver.ResolveDirectory(@"C:\ProgramData\Vendor", "Vendor", StorageCategory.Other));
        Assert.Equal(StorageCategory.Users, _resolver.ResolveDirectory(@"C:\Users\Alice\Documents", "Documents", StorageCategory.Other));
        Assert.Equal(StorageCategory.AppData, _resolver.ResolveDirectory(@"C:\Users\Alice\AppData\Local\Foo", "Foo", StorageCategory.Users));

        // Precedence overrides parent location
        Assert.Equal(StorageCategory.DevelopmentTools, _resolver.ResolveDirectory(@"C:\Users\Alice\code\node_modules", "node_modules", StorageCategory.Users));
        Assert.Equal(StorageCategory.DockerWsl, _resolver.ResolveDirectory(@"C:\Users\Alice\AppData\Local\Docker\wsl", "wsl", StorageCategory.AppData));
        Assert.Equal(StorageCategory.DockerWsl, _resolver.ResolveDirectory(@"C:\ProgramData\Docker", "Docker", StorageCategory.ProgramData));
        Assert.Equal(StorageCategory.DockerWsl, _resolver.ResolveFile(StorageCategory.Users, "vhdx"));
        Assert.Equal(StorageCategory.Users, _resolver.ResolveFile(StorageCategory.Users, "txt"));
    }
}

public sealed class PathUtilTests
{
    [Fact]
    public void SiblingPrefixIsNotMatchedAsChild()
    {
        Assert.True(PathUtil.IsSameOrUnder(@"C:\Temp\sub\file.txt", @"C:\Temp"));
        Assert.True(PathUtil.IsSameOrUnder(@"C:\Temp", @"C:\Temp\"));
        Assert.False(PathUtil.IsSameOrUnder(@"C:\Temp2\file.txt", @"C:\Temp"));
    }

    [Fact]
    public void NormalizesRootsAndExtensions()
    {
        Assert.Equal(@"C:\", PathUtil.Normalize("c:"));
        Assert.Equal(@"C:\", PathUtil.GetDriveRoot(@"c:\foo\bar"));
        Assert.Equal("txt", PathUtil.GetExtension("readme.TXT"));
        Assert.Equal("(none)", PathUtil.GetExtension("Makefile"));
    }
}

public sealed class DriveHealthPolicyTests
{
    [Fact]
    public void EvaluatesThresholds()
    {
        const long gib = 1024L * 1024L * 1024L;
        Assert.Equal(DriveHealth.Healthy, DriveHealthPolicy.Evaluate(500 * gib, 200 * gib));
        Assert.Equal(DriveHealth.Low, DriveHealthPolicy.Evaluate(500 * gib, 90 * gib));       // 82% used
        Assert.Equal(DriveHealth.Low, DriveHealthPolicy.Evaluate(100 * gib, 22 * gib));       // < 25 GiB free
        Assert.Equal(DriveHealth.Critical, DriveHealthPolicy.Evaluate(500 * gib, 40 * gib));  // 92% used
        Assert.Equal(DriveHealth.Critical, DriveHealthPolicy.Evaluate(100 * gib, 8 * gib));   // < 10 GiB free
    }
}

public sealed class JsonSettingsServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DiskDetectiveSettings_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RoundTripsAndClampsValues()
    {
        var svc = new JsonSettingsService(_tempDir);
        await svc.SaveAsync(new AppSettings
        {
            Theme = "Light",
            LargeFileThresholdBytes = 100, // below 64 KiB -> clamped to 64 KiB
            ScanParallelism = 99,          // clamped to 16
            DetailedScansToKeepPerDrive = 0, // clamped to 1
            HardLinkMode = HardLinkMode.All,
            ExcludedPaths = [@"C:\Temp\", @"c:\temp"]
        });

        var reloaded = new JsonSettingsService(_tempDir).Current;
        Assert.Equal("Light", reloaded.Theme);
        Assert.Equal(JsonSettingsService.MinNonZeroThresholdBytes, reloaded.LargeFileThresholdBytes);
        Assert.Equal(16, reloaded.ScanParallelism);
        Assert.Equal(1, reloaded.DetailedScansToKeepPerDrive);
        Assert.Equal(HardLinkMode.All, reloaded.HardLinkMode);
        Assert.Single(reloaded.ExcludedPaths);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}

public sealed class SquarifiedTreemapTests
{
    [Fact]
    public void EmptyAndSingleItem_BehaveAsExpected()
    {
        var bounds = new TreemapRect(10, 20, 400, 300);
        Assert.Empty(SquarifiedTreemap.Layout([], bounds));

        var single = SquarifiedTreemap.Layout([42], bounds);
        Assert.Single(single);
        Assert.Equal(bounds, single[0]);
    }

    [Fact]
    public void StandardWeights_AreProportionalInBoundsAndNonOverlapping()
    {
        var bounds = new TreemapRect(0, 0, 600, 400);
        double[] weights = [6, 6, 4, 3, 2, 2, 1, 0];
        var rects = SquarifiedTreemap.Layout(weights, bounds);

        Assert.Equal(weights.Length, rects.Count);
        Assert.Equal(0, rects[^1].Area); // zero weight => zero rect

        var totalWeight = weights.Sum();
        var totalArea = bounds.Area;

        for (var i = 0; i < rects.Count - 1; i++)
        {
            var r = rects[i];
            Assert.True(r.X >= bounds.X - 1e-6);
            Assert.True(r.Y >= bounds.Y - 1e-6);
            Assert.True(r.X + r.Width <= bounds.X + bounds.Width + 1e-6);
            Assert.True(r.Y + r.Height <= bounds.Y + bounds.Height + 1e-6);

            var expectedFraction = weights[i] / totalWeight;
            var actualFraction = r.Area / totalArea;
            Assert.True(Math.Abs(expectedFraction - actualFraction) < 0.005,
                $"Rect {i} area fraction {actualFraction:0.0000} differs from weight fraction {expectedFraction:0.0000}");

            for (var j = i + 1; j < rects.Count - 1; j++)
            {
                var o = rects[j];
                var ix = Math.Max(0, Math.Min(r.X + r.Width, o.X + o.Width) - Math.Max(r.X, o.X));
                var iy = Math.Max(0, Math.Min(r.Y + r.Height, o.Y + o.Height) - Math.Max(r.Y, o.Y));
                Assert.True(ix * iy < 1e-6, $"Rects {i} and {j} overlap by {ix * iy}");
            }
        }
    }
}

public sealed class RebuildableArtifactDetectorTests
{
    private static EntryView Dir(long id, long? parentId, string fullPath, string name, long allocated) =>
        new(1, id, parentId, fullPath, name, null, true, allocated, allocated, AllocatedSizeSource.Estimated, 10, 1, 5, allocated, null, null, FileAttributes.Directory, EntryFlags.None);

    private static EntryView FileEntry(long id, long? parentId, string fullPath, string name, string ext, long allocated) =>
        new(1, id, parentId, fullPath, name, ext, false, allocated, allocated, AllocatedSizeSource.Estimated, 1, 0, 0, 0, null, null, FileAttributes.Normal, EntryFlags.None);

    [Fact]
    public void DetectsExpectedDevArtifactsAndRejectsFalsePositives()
    {
        const long mb = 1024L * 1024L;
        var candidates = new List<EntryView>
        {
            // Valid matches
            Dir(10, 1, @"C:\Projects\web\node_modules", "node_modules", 350 * mb),
            Dir(11, 1, @"C:\Projects\web\.next", ".next", 120 * mb),
            Dir(12, 2, @"C:\Users\Alice\AppData\Local\npm-cache", "npm-cache", 5000 * mb),
            Dir(13, 2, @"C:\Users\Alice\AppData\Local\pip\cache", "cache", 2000 * mb),
            Dir(14, 2, @"C:\Users\Alice\AppData\Local\uv\cache", "cache", 1200 * mb),
            Dir(15, 2, @"C:\Users\Alice\.nuget\packages", "packages", 990 * mb),
            Dir(16, 2, @"C:\Users\Alice\.gradle\caches", "caches", 1400 * mb),
            Dir(17, 50, @"C:\Projects\api\bin", "bin", 80 * mb),
            Dir(18, 50, @"C:\Projects\api\obj", "obj", 60 * mb),
            FileEntry(19, 3, @"C:\Users\Alice\AppData\Local\wsl\{guid}\ext4.vhdx", "ext4.vhdx", "vhdx", 4200 * mb),

            // False positives that MUST be rejected
            Dir(100, 99, @"C:\Program Files (x86)\Steam\bin", "bin", 700 * mb),
            Dir(101, 98, @"C:\Tools\bin", "bin", 300 * mb), // unpaired (no sibling obj)
            Dir(102, 97, @"C:\Users\Alice\AppData\Roaming\npm\node_modules", "node_modules", 860 * mb),
            Dir(103, 96, @"C:\Users\Alice\.vscode\extensions\ext-1.0\node_modules", "node_modules", 630 * mb),
            FileEntry(104, 95, @"C:\Program Files\WSL\system.vhd", "system.vhd", "vhd", 710 * mb)
        };

        var siblings = new HashSet<(long, string)>
        {
            (50, "bin"), (50, "obj"),
            (99, "bin"), (99, "obj"), // Even with sibling obj, Program Files must be excluded
            (98, "bin")
        };

        var matches = RebuildableArtifactDetector.DetectAndDeduplicate(candidates, siblings);

        Assert.Contains(matches, m => m.Entry.EntryId == 10 && m.Origin == ArtifactOrigin.ReinstallableDependencies);
        Assert.Contains(matches, m => m.Entry.EntryId == 11 && m.Origin == ArtifactOrigin.RebuildableOutput);
        Assert.Contains(matches, m => m.Entry.EntryId == 12 && m.Origin == ArtifactOrigin.RedownloadableCache);
        Assert.Contains(matches, m => m.Entry.EntryId == 13 && m.Origin == ArtifactOrigin.RedownloadableCache);
        Assert.Contains(matches, m => m.Entry.EntryId == 14 && m.Origin == ArtifactOrigin.RedownloadableCache);
        Assert.Contains(matches, m => m.Entry.EntryId == 15 && m.Origin == ArtifactOrigin.RedownloadableCache);
        Assert.Contains(matches, m => m.Entry.EntryId == 16 && m.Origin == ArtifactOrigin.RedownloadableCache);
        Assert.Contains(matches, m => m.Entry.EntryId == 17 && m.Origin == ArtifactOrigin.RebuildableOutput);
        Assert.Contains(matches, m => m.Entry.EntryId == 18 && m.Origin == ArtifactOrigin.RebuildableOutput);
        Assert.Contains(matches, m => m.Entry.EntryId == 19 && m.Origin == ArtifactOrigin.ContainerVirtualDisk && m.RequiresSpecialTool);

        Assert.DoesNotContain(matches, m => m.Entry.EntryId >= 100);
    }

    [Fact]
    public void DeduplicatesNestedMatches_PrefersDominantSpecificDescendant()
    {
        const long mb = 1024L * 1024L;
        var candidates = new List<EntryView>
        {
            // ext4.vhdx is 100% of wsl -> prefer ext4.vhdx
            Dir(1, null, @"C:\Users\Alice\AppData\Local\wsl", "wsl", 4200 * mb),
            FileEntry(2, 1, @"C:\Users\Alice\AppData\Local\wsl\{guid}\ext4.vhdx", "ext4.vhdx", "vhdx", 4200 * mb),

            // .nuget\packages is 99% of .nuget -> prefer .nuget\packages
            Dir(3, null, @"C:\Users\Alice\.nuget", ".nuget", 1000 * mb),
            Dir(4, 3, @"C:\Users\Alice\.nuget\packages", "packages", 990 * mb),

            // .gradle\caches is only 50% of .gradle -> keep .gradle ancestor, drop caches
            Dir(5, null, @"C:\Users\Alice\.gradle", ".gradle", 2000 * mb),
            Dir(6, 5, @"C:\Users\Alice\.gradle\caches", "caches", 1000 * mb)
        };

        var matches = RebuildableArtifactDetector.DetectAndDeduplicate(candidates);

        Assert.Equal(3, matches.Count);
        Assert.Contains(matches, m => m.Entry.EntryId == 2); // ext4.vhdx
        Assert.Contains(matches, m => m.Entry.EntryId == 4); // .nuget\packages
        Assert.Contains(matches, m => m.Entry.EntryId == 5); // .gradle

        // Verify invariant: no pair is ancestor/descendant of one another
        for (var i = 0; i < matches.Count; i++)
        {
            for (var j = i + 1; j < matches.Count; j++)
            {
                Assert.False(PathUtil.IsSameOrUnder(matches[i].Entry.FullPath, matches[j].Entry.FullPath));
                Assert.False(PathUtil.IsSameOrUnder(matches[j].Entry.FullPath, matches[i].Entry.FullPath));
            }
        }
    }

    [Fact]
    public void StaleBuildsAndSuggestedCommands_WorkDeterministically()
    {
        const long mb = 1024L * 1024L;
        var referenceUtc = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

        var staleNodeModules = new EntryView(1, 1, 0, @"C:\Projects\old-app\node_modules", "node_modules", null, true, 300 * mb, 300 * mb, AllocatedSizeSource.Estimated, 100, 10, 0, 0, null, referenceUtc.AddDays(-120), FileAttributes.Directory, EntryFlags.None);
        var freshNext = new EntryView(1, 2, 0, @"C:\Projects\active-app\.next", ".next", null, true, 100 * mb, 100 * mb, AllocatedSizeSource.Estimated, 20, 2, 0, 0, null, referenceUtc.AddDays(-10), FileAttributes.Directory, EntryFlags.None);
        var npmCache = new EntryView(1, 3, 0, @"C:\Users\Alice\AppData\Local\npm-cache", "npm-cache", null, true, 500 * mb, 500 * mb, AllocatedSizeSource.Estimated, 50, 5, 0, 0, null, referenceUtc.AddDays(-200), FileAttributes.Directory, EntryFlags.None);
        var pipCache = new EntryView(1, 4, 0, @"C:\Users\Alice\AppData\Local\pip\cache", "cache", null, true, 200 * mb, 200 * mb, AllocatedSizeSource.Estimated, 10, 1, 0, 0, null, referenceUtc.AddDays(-5), FileAttributes.Directory, EntryFlags.None);
        var wslVhdx = new EntryView(1, 5, 0, @"C:\Users\Alice\AppData\Local\wsl\{guid}\ext4.vhdx", "ext4.vhdx", "vhdx", false, 4000 * mb, 4000 * mb, AllocatedSizeSource.Estimated, 1, 0, 0, 0, null, referenceUtc.AddDays(-180), FileAttributes.Normal, EntryFlags.None);

        var mStale = RebuildableArtifactDetector.Evaluate(staleNodeModules, referenceUtc: referenceUtc)!;
        Assert.True(mStale.IsStaleBuild);
        Assert.Equal(120, mStale.DaysSinceModified);
        Assert.Equal("npm install", mStale.SuggestedCommand);

        var mFresh = RebuildableArtifactDetector.Evaluate(freshNext, referenceUtc: referenceUtc)!;
        Assert.False(mFresh.IsStaleBuild);
        Assert.Equal(10, mFresh.DaysSinceModified);
        Assert.Equal("npm run build", mFresh.SuggestedCommand);

        var mNpm = RebuildableArtifactDetector.Evaluate(npmCache, referenceUtc: referenceUtc)!;
        Assert.False(mNpm.IsStaleBuild); // caches aren't build outputs
        Assert.Equal("npm cache clean --force", mNpm.SuggestedCommand);

        var mPip = RebuildableArtifactDetector.Evaluate(pipCache, referenceUtc: referenceUtc)!;
        Assert.Equal("pip cache purge", mPip.SuggestedCommand);

        var mWsl = RebuildableArtifactDetector.Evaluate(wslVhdx, referenceUtc: referenceUtc)!;
        Assert.False(mWsl.IsStaleBuild);
        Assert.Equal("wsl --shutdown", mWsl.SuggestedCommand);
    }
}
