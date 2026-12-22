using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using Microsoft.Win32;

namespace DiskDetective.App.ViewModels;

public sealed record ParallelismOption(string Label, int Value)
{
    public override string ToString() => Label;
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly IThemeService _themeService;
    private readonly IDatabaseMaintenance _dbMaintenance;
    private readonly IToastService _toasts;

    [ObservableProperty]
    private string _selectedTheme = "Dark";

    [ObservableProperty]
    private double _largeFileThresholdMb = 1.0;

    [ObservableProperty]
    private int _selectedParallelism = 0;

    [ObservableProperty]
    private HardLinkMode _selectedHardLinkMode = HardLinkMode.WindowsDirectoryOnly;

    [ObservableProperty]
    private int _detailedScansToKeep = 1;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private bool _launchOnWindowsStartup;

    [ObservableProperty]
    private bool _skipCompressionQueriesOnHdd = true;

    [ObservableProperty]
    private bool _hideSelfFromMonitoring = true;

    [ObservableProperty]
    private int _selectedTrayGrowthWindowHours = 24;

    public ParallelismOption[] TrayGrowthWindowOptions { get; } =
    [
        new("Last 1 hour (1h)", 1),
        new("Last 12 hours (12h)", 12),
        new("Last 24 hours (24h)", 24)
    ];

    [ObservableProperty]
    private string _databaseSizeText = "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCompact))]
    [NotifyPropertyChangedFor(nameof(CompactButtonText))]
    private bool _isCompacting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyPropertyChangedFor(nameof(CheckUpdatesButtonText))]
    private bool _isCheckingUpdates;

    public bool CanCompact => !IsCompacting;
    public string CompactButtonText => IsCompacting ? "Compacting..." : "Compact Database";
    public bool CanCheckUpdates => !IsCheckingUpdates;
    public string CheckUpdatesButtonText => IsCheckingUpdates ? "Checking..." : "Check for Updates";

    public string DatabasePath => _dbMaintenance.DatabasePath;
    public string LogFolderPath { get; }
    public ScanHistoryViewModel ScanHistoryVm { get; }

    public ObservableCollection<string> ExcludedPaths { get; } = new();
    public IReadOnlyList<string> ThemeOptions { get; } = ["Dark", "Light"];
    public IReadOnlyList<HardLinkMode> HardLinkModes { get; } = Enum.GetValues<HardLinkMode>();
    public IReadOnlyList<ParallelismOption> ParallelismOptions { get; } =
    [
        new("Auto (1 for HDD, up to 4 for SSD)", 0),
        new("1 thread", 1),
        new("2 threads", 2),
        new("4 threads", 4),
        new("8 threads", 8)
    ];

    public SettingsViewModel(
        ISettingsService settingsService,
        IThemeService themeService,
        IDatabaseMaintenance dbMaintenance,
        IToastService toasts,
        ScanHistoryViewModel scanHistoryVm,
        string logFolderPath)
    {
        _settingsService = settingsService;
        _themeService = themeService;
        _dbMaintenance = dbMaintenance;
        _toasts = toasts;
        ScanHistoryVm = scanHistoryVm;
        LogFolderPath = logFolderPath;

        Reload();
    }

    public void Reload()
    {
        var s = _settingsService.Current;
        SelectedTheme = s.Theme;
        LargeFileThresholdMb = s.LargeFileThresholdBytes <= 0 ? 0 : Math.Round(s.LargeFileThresholdBytes / (1024.0 * 1024.0), 2);
        SelectedParallelism = s.ScanParallelism;
        SelectedHardLinkMode = s.HardLinkMode;
        DetailedScansToKeep = s.DetailedScansToKeepPerDrive;
        MinimizeToTray = s.MinimizeToTray;
        LaunchOnWindowsStartup = s.LaunchOnWindowsStartup || WindowsStartupManager.IsEnabled();
        SkipCompressionQueriesOnHdd = s.SkipCompressionQueriesOnHdd;
        HideSelfFromMonitoring = s.HideSelfFromMonitoring;
        SelectedTrayGrowthWindowHours = s.TrayGrowthWindowHours is 1 or 12 or 24 ? s.TrayGrowthWindowHours : 24;

        ExcludedPaths.Clear();
        foreach (var p in s.ExcludedPaths)
        {
            ExcludedPaths.Add(p);
        }

        DatabaseSizeText = PathUtil.FormatBytes(_dbMaintenance.GetDatabaseSizeBytes());
    }

    [RelayCommand]
    private void AddExcludedFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Select folder to exclude from scanning" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            var normalized = PathUtil.Normalize(dlg.FolderName);
            if (!ExcludedPaths.Contains(normalized))
            {
                ExcludedPaths.Add(normalized);
            }
        }
    }

    [RelayCommand]
    private void RemoveExcludedFolder(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            ExcludedPaths.Remove(path);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            var s = _settingsService.Current.Clone();
            s.Theme = SelectedTheme;
            s.LargeFileThresholdBytes = LargeFileThresholdMb <= 0 ? 0 : (long)Math.Round(LargeFileThresholdMb * 1024.0 * 1024.0);
            s.ScanParallelism = SelectedParallelism;
            s.HardLinkMode = SelectedHardLinkMode;
            s.DetailedScansToKeepPerDrive = DetailedScansToKeep;
            s.MinimizeToTray = MinimizeToTray;
            s.LaunchOnWindowsStartup = LaunchOnWindowsStartup;
            s.SkipCompressionQueriesOnHdd = SkipCompressionQueriesOnHdd;
            s.HideSelfFromMonitoring = HideSelfFromMonitoring;
            s.TrayGrowthWindowHours = SelectedTrayGrowthWindowHours;
            s.ExcludedPaths = new List<string>(ExcludedPaths);

            await _settingsService.SaveAsync(s);
            WindowsStartupManager.SetEnabled(s.LaunchOnWindowsStartup);
            _themeService.ApplyTheme(s.Theme);
            Reload();
            _toasts.Show("Settings saved.", ToastLevel.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not save settings: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private async Task CompactDatabaseAsync()
    {
        IsCompacting = true;
        try
        {
            await _dbMaintenance.CompactAsync();
            DatabaseSizeText = PathUtil.FormatBytes(_dbMaintenance.GetDatabaseSizeBytes());
            _toasts.Show($"Database compacted ({DatabaseSizeText}).", ToastLevel.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Compact failed: {ex.Message}", ToastLevel.Error);
        }
        finally
        {
            IsCompacting = false;
        }
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        Directory.CreateDirectory(LogFolderPath);
        ExplorerLauncher.RevealInExplorer(LogFolderPath);
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        IsCheckingUpdates = true;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PruneBox/1.2.0");
            using var resp = await http.GetAsync("https://api.github.com/repos/disturbedlord/PruneBox/releases/latest");
            if (!resp.IsSuccessStatusCode)
            {
                _toasts.Show($"Could not check updates (HTTP {(int)resp.StatusCode}).", ToastLevel.Warning);
                return;
            }

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var htmlUrl = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : "";

            var currentVer = typeof(SettingsViewModel).Assembly.GetName().Version ?? new Version(1, 2, 0);
            var parsedTag = tag.TrimStart('v', 'V');
            if (Version.TryParse(parsedTag, out var latestVer) && latestVer > new Version(currentVer.Major, currentVer.Minor, Math.Max(0, currentVer.Build)))
            {
                _toasts.Show($"Update available: {tag} — opening GitHub Releases.", ToastLevel.Success);
                if (!string.IsNullOrWhiteSpace(htmlUrl))
                {
                    Process.Start(new ProcessStartInfo(htmlUrl) { UseShellExecute = true });
                }
            }
            else
            {
                _toasts.Show($"You're up to date (v{currentVer.Major}.{currentVer.Minor}.{Math.Max(0, currentVer.Build)}).", ToastLevel.Info);
            }
        }
        catch (Exception ex)
        {
            _toasts.Show($"Update check failed: {ex.Message}", ToastLevel.Warning);
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }
}
