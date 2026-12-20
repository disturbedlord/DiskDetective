using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Tests.UnitTests;

public sealed class FolderGrowthAnalyzerTests
{
    private const long Mb = 1024L * 1024L;

    [Fact]
    public void Analyze_ComputesDeltaPercentNewAndRemoved()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var previous = new List<FolderSnapshotEntry>
        {
            new(@"C:\Projects\alpha", "alpha", 100 * Mb, 100 * Mb, 10, now.AddDays(-5)),
            new(@"C:\Projects\deleted-app", "deleted-app", 200 * Mb, 200 * Mb, 50, now.AddDays(-20)),
            new(@"C:\Projects\tiny-change", "tiny-change", 100 * Mb, 100 * Mb, 5, now.AddDays(-1))
        };

        var latest = new List<FolderSnapshotEntry>
        {
            new(@"C:\Projects\alpha", "alpha", 150 * Mb, 150 * Mb, 15, now),
            new(@"C:\Projects\new-app", "new-app", 80 * Mb, 80 * Mb, 20, now),
            new(@"C:\Projects\tiny-change", "tiny-change", 105 * Mb, 105 * Mb, 6, now)
        };

        var (growing, shrinking) = FolderGrowthAnalyzer.Analyze(previous, latest, minDeltaBytes: 25 * Mb, referenceUtc: now);

        Assert.Equal(2, growing.Count);
        Assert.Equal(@"C:\Projects\new-app", growing[0].FullPath);
        Assert.True(growing[0].IsNew);
        Assert.Equal(80 * Mb, growing[0].DeltaBytes);
        Assert.Null(growing[0].DeltaPercent);

        Assert.Equal(@"C:\Projects\alpha", growing[1].FullPath);
        Assert.False(growing[1].IsNew);
        Assert.Equal(50 * Mb, growing[1].DeltaBytes);
        Assert.NotNull(growing[1].DeltaPercent);
        Assert.Equal(50.0, growing[1].DeltaPercent!.Value, precision: 3);

        Assert.Single(shrinking);
        Assert.Equal(@"C:\Projects\deleted-app", shrinking[0].FullPath);
        Assert.True(shrinking[0].IsRemoved);
        Assert.Equal(-200 * Mb, shrinking[0].DeltaBytes);
        Assert.Equal(-100.0, shrinking[0].DeltaPercent!.Value, precision: 3);
    }

    [Fact]
    public void Analyze_CollapsesAncestorsWhenChildExplainsGrowth()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var previous = new List<FolderSnapshotEntry>
        {
            new(@"C:\", @"C:\", 1000 * Mb, 1000 * Mb, 100, now),
            new(@"C:\Users", "Users", 500 * Mb, 500 * Mb, 50, now),
            new(@"C:\Users\dev", "dev", 500 * Mb, 500 * Mb, 50, now),
            new(@"C:\Users\dev\AppData", "AppData", 400 * Mb, 400 * Mb, 40, now),
            new(@"C:\Users\dev\AppData\Local", "Local", 300 * Mb, 300 * Mb, 30, now),
            new(@"C:\Users\dev\AppData\Local\npm-cache", "npm-cache", 100 * Mb, 100 * Mb, 10, now)
        };

        // npm-cache grew by +300 MB, propagating the exact same +300 MB up the chain.
        var latest = new List<FolderSnapshotEntry>
        {
            new(@"C:\", @"C:\", 1300 * Mb, 1300 * Mb, 200, now),
            new(@"C:\Users", "Users", 800 * Mb, 800 * Mb, 150, now),
            new(@"C:\Users\dev", "dev", 800 * Mb, 800 * Mb, 150, now),
            new(@"C:\Users\dev\AppData", "AppData", 700 * Mb, 700 * Mb, 140, now),
            new(@"C:\Users\dev\AppData\Local", "Local", 600 * Mb, 600 * Mb, 130, now),
            new(@"C:\Users\dev\AppData\Local\npm-cache", "npm-cache", 400 * Mb, 400 * Mb, 110, now)
        };

        var (growing, shrinking) = FolderGrowthAnalyzer.Analyze(previous, latest, minDeltaBytes: 25 * Mb, referenceUtc: now);

        Assert.Single(growing);
        Assert.Empty(shrinking);
        Assert.Equal(@"C:\Users\dev\AppData\Local\npm-cache", growing[0].FullPath);
        Assert.Equal(300 * Mb, growing[0].DeltaBytes);
        Assert.Equal(300.0, growing[0].DeltaPercent!.Value, precision: 3);
        Assert.NotNull(growing[0].Artifact);
        Assert.Equal(ArtifactOrigin.RedownloadableCache, growing[0].Artifact!.Origin);
        Assert.False(string.IsNullOrWhiteSpace(growing[0].Artifact!.SuggestedCommand));
    }

    [Fact]
    public void Analyze_KeepsAncestorWhenDirectFilesExplainGrowth_AndAvoidsDoubleCountingNestedChildren()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var previous = new List<FolderSnapshotEntry>
        {
            new(@"C:\Downloads", "Downloads", 100 * Mb, 100 * Mb, 5, now),
            new(@"C:\Downloads\sub", "sub", 50 * Mb, 50 * Mb, 2, now),
            new(@"C:\Downloads\sub\inner", "inner", 20 * Mb, 20 * Mb, 1, now)
        };

        // Direct files in Downloads grew by +100 MB, sub grew by +100 MB (mostly from inner +50 MB + sub direct +50 MB).
        var latest = new List<FolderSnapshotEntry>
        {
            new(@"C:\Downloads", "Downloads", 300 * Mb, 300 * Mb, 15, now),
            new(@"C:\Downloads\sub", "sub", 150 * Mb, 150 * Mb, 7, now),
            new(@"C:\Downloads\sub\inner", "inner", 70 * Mb, 70 * Mb, 4, now)
        };

        var (growing, _) = FolderGrowthAnalyzer.Analyze(previous, latest, minDeltaBytes: 25 * Mb, referenceUtc: now);

        // Downloads (+200 MB, only +100 MB explained by sub = 50% < 80%) -> KEPT
        // sub (+100 MB, only +50 MB explained by inner = 50% < 80%) -> KEPT
        // inner (+50 MB leaf) -> KEPT
        Assert.Equal(3, growing.Count);
        Assert.Contains(growing, g => g.FullPath == @"C:\Downloads");
        Assert.Contains(growing, g => g.FullPath == @"C:\Downloads\sub");
        Assert.Contains(growing, g => g.FullPath == @"C:\Downloads\sub\inner");
    }

    [Fact]
    public void Analyze_EnrichesNewNodeModulesWithNpmCiCommand()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var latest = new List<FolderSnapshotEntry>
        {
            new(@"C:\Work\web\node_modules", "node_modules", 450 * Mb, 440 * Mb, 25000, now)
        };

        var (growing, _) = FolderGrowthAnalyzer.Analyze([], latest, minDeltaBytes: 25 * Mb, referenceUtc: now);

        Assert.Single(growing);
        var item = growing[0];
        Assert.True(item.IsNew);
        Assert.NotNull(item.Artifact);
        Assert.Equal(ArtifactOrigin.ReinstallableDependencies, item.Artifact!.Origin);
        Assert.Contains("npm", item.Artifact.SuggestedCommand ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}
