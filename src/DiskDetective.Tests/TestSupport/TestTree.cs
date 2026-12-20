using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DiskDetective.Tests.TestSupport;

public sealed class TestTree : IDisposable
{
    private readonly List<string> _linksToRemoveFirst = new();

    public string RootPath { get; }
    public bool SymlinksSupported { get; private set; }
    public string? SymlinkPath { get; private set; }
    public string? JunctionPath { get; private set; }
    public string? LoopJunctionPath { get; private set; }

    public TestTree()
    {
        RootPath = Path.Combine(Path.GetTempPath(), "DiskDetectiveTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RootPath);
    }

    public string CreateDirectory(string relativePath)
    {
        var full = Path.Combine(RootPath, relativePath);
        Directory.CreateDirectory(full);
        return full;
    }

    public string CreateFile(string relativePath, long sizeBytes, DateTime? lastWriteUtc = null)
    {
        var full = Path.Combine(RootPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        using (var fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (sizeBytes > 0)
            {
                fs.SetLength(sizeBytes);
            }
        }

        if (lastWriteUtc.HasValue)
        {
            File.SetLastWriteTimeUtc(full, lastWriteUtc.Value);
        }

        return full;
    }

    public string CreateJunction(string linkRelativePath, string targetFullPath)
    {
        var linkPath = Path.Combine(RootPath, linkRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);

        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(linkPath);
        psi.ArgumentList.Add(targetFullPath);

        using var proc = Process.Start(psi)!;
        proc.WaitForExit(5000);
        if (proc.ExitCode != 0 || !Directory.Exists(linkPath))
        {
            throw new InvalidOperationException($"Failed to create junction '{linkPath}' -> '{targetFullPath}'.");
        }

        _linksToRemoveFirst.Add(linkPath);
        return linkPath;
    }

    public string? TryCreateSymlink(string linkRelativePath, string targetFullPath)
    {
        var linkPath = Path.Combine(RootPath, linkRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetFullPath);
            _linksToRemoveFirst.Add(linkPath);
            SymlinksSupported = true;
            SymlinkPath = linkPath;
            return linkPath;
        }
        catch
        {
            SymlinksSupported = false;
            return null;
        }
    }

    public static bool TryCreateHardLink(string newLinkPath, string existingFilePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(newLinkPath)!);
        return CreateHardLinkW(newLinkPath, existingFilePath, IntPtr.Zero);
    }

    public void BuildStandardTree()
    {
        CreateFile("empty.txt", 0);
        CreateFile("tiny.log", 100);
        CreateFile(@"A\medium.bin", 5_000);
        CreateFile(@"A\B\large1.bin", 1_500_000);
        CreateFile(@"A\B\C\D\large2.vhdx", 3_000_000, DateTime.UtcNow.AddYears(-2));
        CreateFile(@"A\B\C\noext", 2_000);
        CreateFile(@"node_modules\pkg\index.js", 4_000);
        CreateDirectory("EmptyDir");

        var targetDir = CreateDirectory(@"A\B");
        JunctionPath = CreateJunction(@"Links\ToAB", targetDir);
        LoopJunctionPath = CreateJunction(@"A\B\LoopToRoot", RootPath);
        TryCreateSymlink(@"Links\SymToAB", targetDir);
    }

    public void Dispose()
    {
        // Delete links FIRST with non-recursive Directory.Delete so targets are never traversed/corrupted.
        foreach (var link in _linksToRemoveFirst)
        {
            try
            {
                if (Directory.Exists(link))
                {
                    Directory.Delete(link, recursive: false);
                }
            }
            catch
            {
                // Best effort cleanup.
            }
        }

        try
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
        catch
        {
            // Ignore transient locks in temp dir.
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
