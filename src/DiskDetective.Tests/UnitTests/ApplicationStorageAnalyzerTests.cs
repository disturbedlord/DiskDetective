using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Tests.UnitTests;

public sealed class ApplicationStorageAnalyzerTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
    private const long MB = 1024L * 1024L;

    private static EntryView Dir(long id, string path, long mb, long? parentId = 1) => new(
        1, id, parentId, path, Path.GetFileName(path.TrimEnd('\\')), null, true,
        mb * MB, mb * MB, AllocatedSizeSource.Estimated, 100, 5, 20, mb * MB,
        Now, Now, FileAttributes.Directory, EntryFlags.None);

    private static EntryView FileEntry(long id, string path, long mb, long? parentId = 1) => new(
        1, id, parentId, path, Path.GetFileName(path), Path.GetExtension(path).TrimStart('.').ToLowerInvariant(), false,
        mb * MB, mb * MB, AllocatedSizeSource.Estimated, 1, 0, 0, 0,
        Now, Now, FileAttributes.Normal, EntryFlags.None);

    [Fact]
    public void Analyze_DetectsAllKeyDevEnvironmentsWithGuidance()
    {
        var entries = new List<EntryView>
        {
            Dir(10, @"C:\Users\dev\AppData\Local\Docker", 5000),
            FileEntry(11, @"C:\Users\dev\AppData\Local\Docker\wsl\disk\docker_data.vhdx", 4800, 10),
            Dir(12, @"C:\Users\dev\AppData\Local\wsl", 4000),
            FileEntry(13, @"C:\Users\dev\AppData\Local\wsl\{guid}\ext4.vhdx", 3900, 12),
            Dir(14, @"C:\Users\dev\AppData\Local\npm-cache", 2000),
            Dir(15, @"C:\Projects\web\node_modules", 1500),
            Dir(16, @"C:\Users\dev\.nuget\packages", 1200),
            Dir(17, @"C:\Projects\api\bin", 300, parentId: 99),
            Dir(18, @"C:\Projects\api\obj", 200, parentId: 99),
            Dir(19, @"C:\Users\dev\AppData\Local\Android\Sdk", 8000),
            Dir(20, @"C:\Users\dev\.gradle\caches", 1000),
            Dir(21, @"C:\ProgramData\Microsoft\VisualStudio\Packages", 2600),
            Dir(22, @"C:\Users\dev\.ollama\models", 4500),
            Dir(23, @"C:\Users\dev\AppData\Local\pip\cache", 900)
        };

        var siblings = new HashSet<(long, string)> { (99, "bin"), (99, "obj") };
        var profiles = ApplicationStorageAnalyzer.Analyze(entries, siblings, []);

        var docker = Assert.Single(profiles, p => p.ApplicationName == "Docker");
        Assert.True(docker.HasVirtualDisk);
        Assert.Contains("Optimize-VHD", docker.VirtualDiskGuidance ?? string.Empty);
        // Deduplication prefers the explicit VHDX file over the parent Docker folder
        Assert.Equal(4800 * MB, docker.TotalAllocatedBytes);
        Assert.Single(docker.Locations);
        Assert.True(docker.Locations[0].IsVirtualDisk);

        var wsl = Assert.Single(profiles, p => p.ApplicationName == "WSL (Linux Distributions)");
        Assert.True(wsl.HasVirtualDisk);
        Assert.Equal("wsl --shutdown", wsl.SuggestedCommand);
        Assert.Equal(3900 * MB, wsl.TotalAllocatedBytes);

        var node = Assert.Single(profiles, p => p.ApplicationName == "Node.js & Web Projects");
        Assert.Equal(3500 * MB, node.TotalAllocatedBytes);
        Assert.Equal("npm cache clean --force", node.SuggestedCommand);

        var dotnet = Assert.Single(profiles, p => p.ApplicationName == ".NET & NuGet");
        Assert.Equal(1700 * MB, dotnet.TotalAllocatedBytes);
        Assert.Equal("dotnet nuget locals all --clear", dotnet.SuggestedCommand);

        var android = Assert.Single(profiles, p => p.ApplicationName == "Android Studio & SDK");
        Assert.Equal(9000 * MB, android.TotalAllocatedBytes);

        var vs = Assert.Single(profiles, p => p.ApplicationName == "Visual Studio");
        Assert.Equal(2600 * MB, vs.TotalAllocatedBytes);
        Assert.Contains("Visual Studio Installer", vs.RecommendedCleanupMethod);

        var ollama = Assert.Single(profiles, p => p.ApplicationName == "Ollama & Local AI Models");
        Assert.Equal(4500 * MB, ollama.TotalAllocatedBytes);
        Assert.Equal("ollama list", ollama.SuggestedCommand);

        var python = Assert.Single(profiles, p => p.ApplicationName == "Python");
        Assert.Equal(900 * MB, python.TotalAllocatedBytes);
    }

    [Fact]
    public void Analyze_CorrelatesRegistryAppsAndDeduplicatesNestedLocations()
    {
        var entries = new List<EntryView>
        {
            Dir(1, @"C:\Program Files\AcmeTool", 400),
            Dir(2, @"C:\Program Files\AcmeTool\sub", 350, parentId: 1),
            Dir(3, @"C:\Users\dev\AppData\Local\BigPortableApp", 200)
        };

        var installed = new List<InstalledAppRegistration>
        {
            new("Acme Studio", "Acme Corp", "2.4.0", @"C:\Program Files\AcmeTool", "uninstall.exe")
        };

        var profiles = ApplicationStorageAnalyzer.Analyze(entries, null, installed);

        var acme = Assert.Single(profiles, p => p.ApplicationName == "Acme Studio");
        Assert.Equal("Acme Corp", acme.Publisher);
        Assert.Equal("2.4.0", acme.Version);
        Assert.Equal(400 * MB, acme.TotalAllocatedBytes);
        Assert.Single(acme.Locations);

        var portable = Assert.Single(profiles, p => p.ApplicationName == "BigPortableApp");
        Assert.Equal(200 * MB, portable.TotalAllocatedBytes);
    }
}
