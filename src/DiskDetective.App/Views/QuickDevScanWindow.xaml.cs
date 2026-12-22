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
    private readonly CancellationTokenSource _cts = new();

    public QuickDevScanWindow()
    {
        InitializeComponent();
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
            var items = await Task.Run(() => ScanKnownDevLocations(ct), ct);
            sw.Stop();

            var totalBytes = items.Sum(i => i.Bytes);
            ResultsGrid.ItemsSource = items;
            SummaryText.Text = items.Count > 0
                ? $"Found {items.Count} dev cache & temp location(s) totaling {PathUtil.FormatBytes(totalBytes)} in {sw.Elapsed.TotalSeconds:0.0}s."
                : $"No large dev caches found (scanned in {sw.Elapsed.TotalSeconds:0.0}s).";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ScanOverlay.IsLoading = false;
        }
    }

    private static List<QuickDevScanItem> ScanKnownDevLocations(CancellationToken ct)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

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

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = true
        };

        var results = new List<QuickDevScanItem>();
        foreach (var (eco, label, dirPath) in targets)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            {
                continue;
            }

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
                        if (sw.ElapsedMilliseconds >= 1500) break;
                    }

                    try { total += fi.Length; } catch { }
                }
            }
            catch
            {
            }

            if (total >= 1024L * 1024L) // >= 1 MB
            {
                results.Add(new QuickDevScanItem(eco, label, total, PathUtil.FormatBytes(total), dirPath));
            }
        }

        return results.OrderByDescending(r => r.Bytes).ToList();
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
