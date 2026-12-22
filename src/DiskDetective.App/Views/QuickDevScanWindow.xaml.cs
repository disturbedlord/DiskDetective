using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DiskDetective.App.Services;
using DiskDetective.Core.Services;

namespace DiskDetective.App.Views;

public sealed record QuickDevScanItem(string Ecosystem, string Label, long Bytes, string SizeText, string FullPath);

public partial class QuickDevScanWindow : Window
{
    private static readonly Dictionary<string, (string Ecosystem, string Label)> DevFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["node_modules"] = ("Node.js", "node_modules"),
        [".next"] = ("Node.js", ".next build"),
        [".nuxt"] = ("Node.js", ".nuxt build"),
        [".vite"] = ("Node.js", ".vite cache"),
        [".svelte-kit"] = ("Node.js", ".svelte-kit"),
        [".turbo"] = ("Node.js", ".turbo cache"),
        [".parcel-cache"] = ("Node.js", ".parcel-cache"),
        [".angular"] = ("Node.js", ".angular cache"),
        ["npm-cache"] = ("Node.js", "npm-cache"),
        [".pnpm-store"] = ("Node.js", ".pnpm-store"),
        [".venv"] = ("Python", ".venv"),
        ["venv"] = ("Python", "venv"),
        ["__pycache__"] = ("Python", "__pycache__"),
        ["target"] = ("Rust / JVM", "target build"),
        [".dart_tool"] = ("Flutter / Dart", ".dart_tool"),
        ["cmake-build-debug"] = ("C / C++", "cmake-build-debug"),
        ["cmake-build-release"] = ("C / C++", "cmake-build-release"),
        [".gradle"] = ("Java / Android", ".gradle"),
        [".nuget"] = (".NET", ".nuget"),
        [".cargo"] = ("Rust", ".cargo"),
        [".ollama"] = ("AI / ML", ".ollama"),
        ["Docker"] = ("Docker", "Docker"),
        ["wsl"] = ("WSL2", "WSL")
    };

    private static readonly HashSet<string> SkipRootDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "System Volume Information", "Windows", "Program Files", "Program Files (x86)",
        "ProgramData", "AppData", "Recovery", "PerfLogs", "$WinREAgent"
    };

    private readonly string _driveRoot;
    private readonly CancellationTokenSource _cts = new();

    public QuickDevScanWindow(string? driveRoot = null)
    {
        InitializeComponent();
        _driveRoot = string.IsNullOrWhiteSpace(driveRoot) ? @"C:\" : PathUtil.GetDriveRoot(driveRoot);
        if (string.IsNullOrWhiteSpace(_driveRoot)) _driveRoot = @"C:\";
        Title = $"Quick Dev Scan — {_driveRoot}";
        SummaryText.Text = $"Scanning {_driveRoot} for dev caches, Temp, and project build folders...";
        Loaded += async (_, _) => await RunScanAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    private async Task RunScanAsync()
    {
        ScanOverlay.IsLoading = true;
        var sw = Stopwatch.StartNew();
        try
        {
            var ct = _cts.Token;
            var items = await Task.Run(() => ScanDrive(_driveRoot, ct), ct);
            sw.Stop();

            var totalBytes = items.Sum(i => i.Bytes);
            ResultsGrid.ItemsSource = items;
            SummaryText.Text = items.Count > 0
                ? $"Found {items.Count} dev cache & build location(s) on {_driveRoot} totaling {PathUtil.FormatBytes(totalBytes)} in {sw.Elapsed.TotalSeconds:0.0}s."
                : $"No large dev caches or project build folders found on {_driveRoot} (scanned in {sw.Elapsed.TotalSeconds:0.0}s).";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ScanOverlay.IsLoading = false;
        }
    }

    private static List<QuickDevScanItem> ScanDrive(string driveRoot, CancellationToken ct)
    {
        var results = new List<QuickDevScanItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var osDrive = PathUtil.GetDriveRoot(user);

        // 1. If scanning the OS drive, check known Windows/AppData/UserProfile dev cache locations first.
        if (driveRoot.Equals(osDrive, StringComparison.OrdinalIgnoreCase))
        {
            var targets = new (string Ecosystem, string Label, string Path)[]
            {
                ("Windows Temp", "User Temp", Path.Combine(local, "Temp")),
                ("Windows Temp", "Windows Temp", Path.Combine(windows, "Temp")),
                ("Docker", "Docker Data", Path.Combine(local, "Docker")),
                ("WSL2", "WSL Virtual Disks", Path.Combine(local, "wsl")),
                (".NET", "NuGet Packages", Path.Combine(user, ".nuget", "packages")),
                ("Node.js", "npm-cache", Path.Combine(local, "npm-cache")),
                ("Node.js", "pnpm store", Path.Combine(local, "pnpm", "store")),
                ("Node.js", "Yarn Cache", Path.Combine(local, "Yarn", "Cache")),
                ("Node.js", "Playwright Browsers", Path.Combine(local, "ms-playwright")),
                ("Node.js", "Cypress Cache", Path.Combine(local, "Cypress", "Cache")),
                ("Python", "pip cache", Path.Combine(local, "pip", "cache")),
                ("Python", "uv cache", Path.Combine(local, "uv", "cache")),
                ("Python / Conda", "Conda pkgs", Path.Combine(user, ".conda", "pkgs")),
                ("Rust", "Cargo registry", Path.Combine(user, ".cargo", "registry")),
                ("Go", "go-build cache", Path.Combine(local, "go-build")),
                ("Go", "Go modules", Path.Combine(user, "go", "pkg", "mod")),
                ("Java / Android", "Gradle caches", Path.Combine(user, ".gradle", "caches")),
                ("Java / JVM", "Maven repository", Path.Combine(user, ".m2", "repository")),
                ("Flutter / Dart", "Pub Cache", Path.Combine(local, "Pub", "Cache")),
                ("AI / ML", "Ollama models", Path.Combine(user, ".ollama", "models")),
                ("AI / ML", "HuggingFace cache", Path.Combine(user, ".cache", "huggingface")),
                ("AI / ML", "PyTorch cache", Path.Combine(user, ".cache", "torch")),
                ("C / C++", "vcpkg archives", Path.Combine(local, "vcpkg", "archives")),
                ("PHP", "Composer cache", Path.Combine(local, "Composer")),
                ("VS Code", "CachedData", Path.Combine(roaming, "Code", "CachedData")),
                ("JetBrains", "JetBrains caches", Path.Combine(local, "JetBrains"))
            };

            foreach (var (eco, label, dirPath) in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) continue;
                var norm = PathUtil.Normalize(dirPath);
                if (!seen.Add(norm)) continue;

                var bytes = MeasureDirFast(dirPath, 1200, ct);
                if (bytes >= 1024L * 1024L)
                {
                    results.Add(new QuickDevScanItem(eco, label, bytes, PathUtil.FormatBytes(bytes), norm));
                }
            }
        }

        // 2. Fast shallow walk (up to depth 4) on the target drive to find project dev folders (e.g. D:\Projects\*\node_modules).
        var walkBudget = Stopwatch.StartNew();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((driveRoot, 0));

        var dirOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            RecurseSubdirectories = false
        };

        while (queue.Count > 0 && walkBudget.ElapsedMilliseconds < 4000)
        {
            ct.ThrowIfCancellationRequested();
            var (current, depth) = queue.Dequeue();
            if (depth >= 4) continue;

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current, "*", dirOpts); }
            catch { continue; }

            foreach (var sub in subDirs)
            {
                if (walkBudget.ElapsedMilliseconds >= 4000) break;
                ct.ThrowIfCancellationRequested();

                var name = Path.GetFileName(sub);
                if (string.IsNullOrWhiteSpace(name) || SkipRootDirs.Contains(name)) continue;

                if (DevFolderNames.TryGetValue(name, out var match))
                {
                    var norm = PathUtil.Normalize(sub);
                    if (seen.Add(norm))
                    {
                        var bytes = MeasureDirFast(sub, 400, ct);
                        if (bytes >= 5L * 1024L * 1024L) // >= 5 MB for project build folders
                        {
                            results.Add(new QuickDevScanItem(match.Ecosystem, match.Label, bytes, PathUtil.FormatBytes(bytes), norm));
                        }
                    }
                    // Don't recurse inside matched node_modules / target / .venv
                    continue;
                }

                if (depth + 1 < 4)
                {
                    queue.Enqueue((sub, depth + 1));
                }
            }
        }

        // Keep only top-level folders: if both a parent folder (e.g. .gradle) and an inside
        // subfolder (e.g. .gradle\caches) were matched, drop the nested subfolder to avoid duplicates
        // and double-counting in the total.
        var topLevel = new List<QuickDevScanItem>();
        foreach (var item in results.OrderBy(r => r.FullPath.Length))
        {
            var isNested = topLevel.Any(parent =>
            {
                var prefix = parent.FullPath.EndsWith('\\') ? parent.FullPath : parent.FullPath + "\\";
                return item.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            });
            if (!isNested)
            {
                topLevel.Add(item);
            }
        }

        return topLevel.OrderByDescending(r => r.Bytes).ToList();
    }

    private static long MeasureDirFast(string dirPath, int budgetMs, CancellationToken ct)
    {
        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = true
        };

        long total = 0;
        var sw = Stopwatch.StartNew();
        var count = 0;
        try
        {
            var di = new DirectoryInfo(dirPath);
            foreach (var fi in di.EnumerateFiles("*", enumOpts))
            {
                if ((++count & 255) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (sw.ElapsedMilliseconds >= budgetMs) break;
                }

                try { total += fi.Length; } catch { }
            }
        }
        catch
        {
        }

        return total;
    }

    private void OpenSelectedInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is QuickDevScanItem item)
        {
            ExplorerLauncher.RevealInExplorer(item.FullPath);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
