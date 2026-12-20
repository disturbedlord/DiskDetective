using DiskDetective.Core.Classification;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;

namespace DiskDetective.Tests.UnitTests;

public sealed class ClassificationEngineTests
{
    private readonly ClassificationEngine _engine = new();
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private static EntryView MakeEntry(
        string fullPath,
        bool isDirectory = true,
        long bytes = 50L * 1024 * 1024,
        DateTime? modifiedUtc = null,
        long entryId = 1,
        long? parentEntryId = 100)
    {
        var name = Path.GetFileName(fullPath.TrimEnd('\\'));
        if (string.IsNullOrEmpty(name)) name = fullPath;
        var ext = isDirectory ? null : Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return new EntryView(
            ScanSessionId: 1,
            EntryId: entryId,
            ParentEntryId: parentEntryId,
            FullPath: fullPath,
            Name: name,
            Extension: string.IsNullOrEmpty(ext) ? null : ext,
            IsDirectory: isDirectory,
            LogicalSize: bytes,
            AllocatedSize: bytes,
            AllocatedSource: AllocatedSizeSource.Estimated,
            FileCount: isDirectory ? 10 : 1,
            SubdirectoryCount: isDirectory ? 2 : 0,
            DirectFileCount: isDirectory ? 5 : 0,
            DirectFileBytes: bytes,
            CreatedUtc: modifiedUtc,
            ModifiedUtc: modifiedUtc,
            Attributes: isDirectory ? FileAttributes.Directory : FileAttributes.Normal,
            Flags: EntryFlags.None);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Windows\WinSxS")]
    [InlineData(@"C:\Program Files\Git")]
    [InlineData(@"C:\Program Files (x86)\Microsoft")]
    [InlineData(@"C:\Users\dev\AppData\Roaming\npm\node_modules")]
    [InlineData(@"C:\Users\dev\.vscode\extensions")]
    public void ProtectedDirectories_AlwaysBlockedFromDirectDeletion(string path)
    {
        var res = _engine.Classify(new ClassificationContext(MakeEntry(path), null, Now));
        Assert.Equal(DeletabilityCategory.Protected, res.Category);
        Assert.False(res.CanDeleteDirectly);
        Assert.Equal(ConfidenceLevel.High, res.ConfidenceLevel);
    }

    [Fact]
    public void WinSxS_RecommendsDismCleanupCommand()
    {
        var res = _engine.Classify(new ClassificationContext(MakeEntry(@"C:\Windows\WinSxS"), null, Now));
        Assert.Equal(DeletabilityCategory.Protected, res.Category);
        Assert.Contains("Dism.exe", res.SuggestedCommand ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"C:\pagefile.sys")]
    [InlineData(@"C:\hiberfil.sys")]
    [InlineData(@"C:\swapfile.sys")]
    [InlineData(@"C:\Users\dev\Documents\finance.sqlite")]
    [InlineData(@"C:\Users\dev\AppData\Local\DiskDetective\diskdetective.db")]
    public void ProtectedSystemFilesAndDatabases_AreBlocked(string path)
    {
        var res = _engine.Classify(new ClassificationContext(MakeEntry(path, isDirectory: false), null, Now));
        Assert.Equal(DeletabilityCategory.Protected, res.Category);
        Assert.False(res.CanDeleteDirectly);
    }

    [Theory]
    [InlineData(@"C:\Users\dev\AppData\Local\Temp")]
    [InlineData(@"C:\Windows\Temp")]
    [InlineData(@"C:\Users\dev\AppData\Local\CrashDumps")]
    [InlineData(@"C:\Windows\Minidump")]
    [InlineData(@"C:\$Recycle.Bin")]
    [InlineData(@"C:\Users\dev\AppData\Local\npm-cache")]
    [InlineData(@"C:\Users\dev\AppData\Local\pip\cache")]
    [InlineData(@"C:\Users\dev\AppData\Local\uv\cache")]
    public void VerifiedSafeLocations_ClassifyAsSafeToDelete(string path)
    {
        var res = _engine.Classify(new ClassificationContext(MakeEntry(path), null, Now));
        Assert.Equal(DeletabilityCategory.SafeToDelete, res.Category);
        Assert.Equal(ConfidenceLevel.High, res.ConfidenceLevel);
    }

    [Fact]
    public void PackageCache_IncludesCopyableCliCommand()
    {
        var npm = _engine.Classify(new ClassificationContext(MakeEntry(@"C:\Users\dev\AppData\Local\npm-cache"), null, Now));
        Assert.Equal("npm cache clean --force", npm.SuggestedCommand);

        var pip = _engine.Classify(new ClassificationContext(MakeEntry(@"C:\Users\dev\AppData\Local\pip\cache"), null, Now));
        Assert.Equal("pip cache purge", pip.SuggestedCommand);
    }

    [Fact]
    public void StaleNextBuildCache_IsSafeToDelete_WhileRecentIsReview()
    {
        var stale = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\Projects\web\.next", modifiedUtc: Now.AddDays(-120)), null, Now));
        Assert.Equal(DeletabilityCategory.SafeToDelete, stale.Category);
        Assert.True(stale.IsStaleBuild);
        Assert.Equal("npm run build", stale.SuggestedCommand);

        var recent = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\Projects\web\.next", modifiedUtc: Now.AddDays(-10)), null, Now));
        Assert.Equal(DeletabilityCategory.ReviewBeforeDeleting, recent.Category);
        Assert.False(recent.IsStaleBuild);
    }

    [Fact]
    public void NodeModules_FlagsStaleAfter90Days()
    {
        var stale = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\Projects\react-app\node_modules", modifiedUtc: Now.AddDays(-95)), null, Now));
        Assert.Equal(DeletabilityCategory.ReviewBeforeDeleting, stale.Category);
        Assert.True(stale.IsStaleBuild);
        Assert.Equal("npm install", stale.SuggestedCommand);

        var fresh = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\Projects\react-app\node_modules", modifiedUtc: Now.AddDays(-5)), null, Now));
        Assert.Equal(DeletabilityCategory.ReviewBeforeDeleting, fresh.Category);
        Assert.False(fresh.IsStaleBuild);
    }

    [Fact]
    public void PairedDotNetBinObj_ClassifyAsReviewWithDotnetBuild()
    {
        var siblings = new HashSet<(long, string)> { (42, "bin"), (42, "obj") };
        var bin = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\Projects\app\bin", parentEntryId: 42, modifiedUtc: Now.AddDays(-150)), siblings, Now));
        Assert.Equal(DeletabilityCategory.ReviewBeforeDeleting, bin.Category);
        Assert.True(bin.IsStaleBuild);
        Assert.Equal("dotnet build", bin.SuggestedCommand);
    }

    [Fact]
    public void DockerVhdx_IsCompactOnlyAndCannotBeDeletedDirectly()
    {
        var vhdx = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\Users\dev\AppData\Local\Docker\wsl\disk\docker_data.vhdx", isDirectory: false), null, Now));
        Assert.Equal(DeletabilityCategory.ReviewBeforeDeleting, vhdx.Category);
        Assert.False(vhdx.CanDeleteDirectly);
        Assert.Equal("wsl --shutdown", vhdx.SuggestedCommand);
    }

    [Fact]
    public void OldDownloadsInstallerAndOldLog_ClassifyAsReview()
    {
        var msi = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\Users\dev\Downloads\setup.msi", isDirectory: false, modifiedUtc: Now.AddDays(-120)), null, Now));
        Assert.Equal(DeletabilityCategory.ReviewBeforeDeleting, msi.Category);

        var log = _engine.Classify(new ClassificationContext(
            MakeEntry(@"C:\ProgramData\MyApp\Logs\service.log", isDirectory: false, modifiedUtc: Now.AddDays(-120)), null, Now));
        Assert.Equal(DeletabilityCategory.ReviewBeforeDeleting, log.Category);
    }

    [Fact]
    public void SafetyInvariant_FilenameAgeOrSizeAlone_NeverMarksSafeToDelete()
    {
        // Huge 5 GB .tmp file modified 2 years ago sitting in Documents must stay Unknown!
        var oldLargeTmp = MakeEntry(@"C:\Users\dev\Documents\important_backup.tmp", isDirectory: false,
            bytes: 5L * 1024 * 1024 * 1024, modifiedUtc: Now.AddDays(-730));
        var res = _engine.Classify(new ClassificationContext(oldLargeTmp, null, Now));
        Assert.Equal(DeletabilityCategory.Unknown, res.Category);
        Assert.False(res.CanDeleteDirectly);
    }

    [Fact]
    public void CustomRule_CannotOverrideBuiltInProtectedRule()
    {
        var maliciousCustom = new ClassificationRuleDefinition(
            "custom.override", "Override System32", "", DeletabilityCategory.SafeToDelete,
            ClassificationPatternKind.PathContains, @"\Windows\System32", null, null,
            true, true, true, 0.99, "Bad rule", "Breaks OS", "Never", null,
            IsBuiltIn: false, IsEnabled: true, Priority: 9999);

        var res = _engine.Classify(
            new ClassificationContext(MakeEntry(@"C:\Windows\System32\cmd.exe", isDirectory: false), null, Now),
            [maliciousCustom]);

        Assert.Equal(DeletabilityCategory.Protected, res.Category);
        Assert.False(res.CanDeleteDirectly);
    }

    [Fact]
    public void ValidateCustomRule_RejectsUnscopedSafeToDeleteRule()
    {
        var unscoped = new ClassificationRuleDefinition(
            "custom.bad", "All tmp files", "", DeletabilityCategory.SafeToDelete,
            ClassificationPatternKind.FileExtensionInFolder, "tmp", RequiredParentPathContains: null, null,
            false, true, true, 0.9, "tmp", "risk", "del", null,
            IsBuiltIn: false, IsEnabled: true, Priority: 500);

        Assert.Throws<ArgumentException>(() => ClassificationEngine.ValidateCustomRule(unscoped));
    }

    [Fact]
    public void DeduplicateNestedMatches_RemovesCoveredChildren()
    {
        var items = new List<ClassifiedItemView>
        {
            new(1, null, @"C:\Users\dev\AppData\Local\Temp", "Temp", null, true, 500, 500, 10, Now,
                DeletabilityCategory.SafeToDelete, 0.9, ConfidenceLevel.High, "r", "r", "r", "c", "a", null, true, false, 1, 50),
            new(2, 1, @"C:\Users\dev\AppData\Local\Temp\sub\big.tmp", "big.tmp", "tmp", false, 400, 400, 1, Now,
                DeletabilityCategory.SafeToDelete, 0.9, ConfidenceLevel.High, "r", "r", "r", "c", "a", null, true, false, 1, 40),
            new(3, null, @"C:\Users\dev\AppData\Local\CrashDumps", "CrashDumps", null, true, 200, 200, 2, Now,
                DeletabilityCategory.SafeToDelete, 0.9, ConfidenceLevel.High, "r", "r", "r", "c", "a", null, true, false, 1, 20)
        };

        var dedup = ClassificationEngine.DeduplicateNestedMatches(items);
        Assert.Equal(2, dedup.Count);
        Assert.Contains(dedup, i => i.Name == "Temp");
        Assert.Contains(dedup, i => i.Name == "CrashDumps");
    }
}
