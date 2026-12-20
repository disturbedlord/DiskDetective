using DiskDetective.Core.Cleanup;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;

namespace DiskDetective.Tests.UnitTests;

public sealed class CleanupPathValidatorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"relative\path\file.tmp")]
    [InlineData(@"\\server\share\folder")]
    [InlineData(@"C:\Temp\..\Windows\System32")]
    [InlineData(@"C:\")]
    [InlineData(@"D:\")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\dev")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Windows\WinSxS")]
    [InlineData(@"C:\Program Files\Git")]
    [InlineData(@"C:\Program Files (x86)\Microsoft")]
    [InlineData(@"C:\pagefile.sys")]
    [InlineData(@"C:\hiberfil.sys")]
    [InlineData(@"C:\swapfile.sys")]
    [InlineData(@"C:\$Recycle.Bin")]
    [InlineData(@"C:\Users\dev\AppData\Local\Docker\wsl\disk\docker_data.vhdx")]
    [InlineData(@"C:\VMs\ubuntu.vhd")]
    public void ValidatePathScope_BlocksUnsafePaths(string? path)
    {
        var (isValid, error) = CleanupPathValidator.ValidatePathScope(path);
        Assert.False(isValid, $"Expected path '{path}' to be blocked.");
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(@"C:\Users\dev\AppData\Local\Temp\old_cache")]
    [InlineData(@"C:\Projects\web\node_modules")]
    [InlineData(@"C:\Windows\Temp\installer.tmp")]
    [InlineData(@"C:\Windows\Minidump\crash.dmp")]
    public void ValidatePathScope_AllowsScopedTargets(string path)
    {
        var (isValid, error) = CleanupPathValidator.ValidatePathScope(path);
        Assert.True(isValid, $"Expected '{path}' to be allowed, got error: {error}");
    }

    [Fact]
    public void IsWithinApprovedCleanupCategory_EnforcesCategoryAndDirectDeleteFlag()
    {
        var safe = new ClassificationResult(DeletabilityCategory.SafeToDelete, 0.95, ConfidenceLevel.High, "r", "r", "r", "c", "a", null, true, false, 1);
        var review = new ClassificationResult(DeletabilityCategory.ReviewBeforeDeleting, 0.88, ConfidenceLevel.High, "r", "r", "r", "c", "a", null, true, false, 1);
        var compactOnly = new ClassificationResult(DeletabilityCategory.ReviewBeforeDeleting, 0.95, ConfidenceLevel.High, "r", "r", "r", "c", "a", null, false, false, 1);
        var prot = new ClassificationResult(DeletabilityCategory.Protected, 0.99, ConfidenceLevel.High, "r", "r", "r", "c", "a", null, false, false, 1);
        var unknown = new ClassificationResult(DeletabilityCategory.Unknown, 0.2, ConfidenceLevel.Low, "r", "r", "r", "c", "a", null, false, false, 1);

        Assert.True(CleanupPathValidator.IsWithinApprovedCleanupCategory(safe));
        Assert.True(CleanupPathValidator.IsWithinApprovedCleanupCategory(review));
        Assert.False(CleanupPathValidator.IsWithinApprovedCleanupCategory(compactOnly));
        Assert.False(CleanupPathValidator.IsWithinApprovedCleanupCategory(prot));
        Assert.False(CleanupPathValidator.IsWithinApprovedCleanupCategory(unknown));
    }
}
