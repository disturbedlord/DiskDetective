using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed class ApplicationLocationRowViewModel
{
    public ApplicationStorageLocation Model { get; }
    public long? EntryId => Model.EntryId;
    public string FullPath => Model.FullPath;
    public string Role => Model.Role;
    public bool IsDirectory => Model.IsDirectory;
    public bool IsVirtualDisk => Model.IsVirtualDisk;
    public bool CanInspect => Model.EntryId.HasValue && Model.EntryId.Value > 0;
    public string AllocatedText => PathUtil.FormatBytes(Model.AllocatedBytes);
    public string ModifiedText => Model.ModifiedUtc.HasValue
        ? Model.ModifiedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd")
        : "—";

    public ApplicationLocationRowViewModel(ApplicationStorageLocation model) => Model = model;
}

public sealed class ApplicationProfileRowViewModel
{
    public ApplicationStorageProfile Model { get; }
    public string ApplicationName => Model.ApplicationName;
    public ApplicationKind Kind => Model.Kind;
    public string PublisherLine
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(Model.Publisher)) parts.Add(Model.Publisher);
            if (!string.IsNullOrWhiteSpace(Model.Version)) parts.Add($"v{Model.Version}");
            return parts.Count > 0 ? string.Join(" · ", parts) : (Model.HasVirtualDisk ? "Virtual Disk Environment" : "Local Application");
        }
    }

    public string TotalAllocatedText => PathUtil.FormatBytes(Model.TotalAllocatedBytes);
    public string TotalLogicalText => PathUtil.FormatBytes(Model.TotalLogicalBytes);
    public string TotalFileCountText => Model.TotalFileCount.ToString("N0");
    public string LocationsCountText => Model.Locations.Count == 1 ? "1 location" : $"{Model.Locations.Count} locations";
    public string LastModifiedText => Model.LastModifiedUtc.HasValue
        ? Model.LastModifiedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd")
        : "—";

    public bool HasVirtualDisk => Model.HasVirtualDisk;
    public string? VirtualDiskGuidance => Model.VirtualDiskGuidance;
    public string CleanupPossibility => Model.CleanupPossibility;
    public string RecommendedCleanupMethod => Model.RecommendedCleanupMethod;
    public string? SuggestedCommand => Model.SuggestedCommand;
    public bool HasSuggestedCommand => !string.IsNullOrWhiteSpace(Model.SuggestedCommand);

    public string KindLabel => Model.HasVirtualDisk
        ? "VHDX"
        : Model.Kind switch
        {
            ApplicationKind.DevEnvironment => "DEV ENV",
            ApplicationKind.AiAndRuntime => "AI / LLM",
            ApplicationKind.Browser => "BROWSER",
            _ => "APP"
        };

    public Brush BadgeBg => DriveCardItemViewModel.LookupBrush(
        Model.HasVirtualDisk || Model.Kind is ApplicationKind.DevEnvironment or ApplicationKind.AiAndRuntime
            ? "BadgeAmberBg"
            : Model.Kind == ApplicationKind.Browser
                ? "TileProgramFill"
                : "BgCardAlt");

    public Brush BadgeFg => DriveCardItemViewModel.LookupBrush(
        Model.HasVirtualDisk || Model.Kind is ApplicationKind.DevEnvironment or ApplicationKind.AiAndRuntime
            ? "BadgeAmberText"
            : Model.Kind == ApplicationKind.Browser
                ? "TileProgramText"
                : "TextSecondary");

    public IReadOnlyList<ApplicationLocationRowViewModel> Locations { get; }

    public ApplicationProfileRowViewModel(ApplicationStorageProfile model)
    {
        Model = model;
        Locations = model.Locations.Select(l => new ApplicationLocationRowViewModel(l)).ToList();
    }
}

public sealed partial class ApplicationsViewModel : ObservableObject
{
    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IStorageStatisticsService _stats;
    private readonly IApplicationDiscoveryService _appDiscovery;
    private readonly IScanRepository _scanRepository;
    private readonly INavigationService _navigation;
    private readonly DiskAnalyzerViewModel _analyzerVm;
    private readonly IScanCoordinator _coordinator;
    private readonly IUiDispatcher _dispatcher;
    private readonly IToastService _toasts;

    private List<ApplicationProfileRowViewModel> _allProfiles = new();
    private CancellationTokenSource? _loadCts;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasScanData;

    [ObservableProperty]
    private string? _selectedDriveRoot;

    [ObservableProperty]
    private ScanSessionInfo? _selectedScan;

    [ObservableProperty]
    private string _selectedFilter = "DevEnvironments";

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _totalAppStorageText = "—";

    [ObservableProperty]
    private string _devToolsStorageText = "—";

    [ObservableProperty]
    private string _virtualDisksStorageText = "—";

    [ObservableProperty]
    private string _browsersStorageText = "—";

    [ObservableProperty]
    private string _devToolsCountText = "0 environments";

    [ObservableProperty]
    private string _virtualDisksCountText = "0 virtual disks";

    [ObservableProperty]
    private string _browsersCountText = "0 browsers";

    [ObservableProperty]
    private string _detectedAppsCountText = "0 apps";

    [ObservableProperty]
    private ApplicationProfileRowViewModel? _selectedApplication;

    public ObservableCollection<string> Drives { get; } = new();
    public ObservableCollection<ApplicationProfileRowViewModel> Applications { get; } = new();

    public ApplicationsViewModel(
        IDriveDiscoveryService driveDiscovery,
        IStorageStatisticsService stats,
        IApplicationDiscoveryService appDiscovery,
        IScanRepository scanRepository,
        INavigationService navigation,
        DiskAnalyzerViewModel analyzerVm,
        IScanCoordinator coordinator,
        IUiDispatcher dispatcher,
        IToastService toasts)
    {
        _driveDiscovery = driveDiscovery;
        _stats = stats;
        _appDiscovery = appDiscovery;
        _scanRepository = scanRepository;
        _navigation = navigation;
        _analyzerVm = analyzerVm;
        _coordinator = coordinator;
        _dispatcher = dispatcher;
        _toasts = toasts;

        _coordinator.ScanFinished += OnScanFinished;
    }

    public async Task LoadDrivesAsync(string? preferredDrive = null)
    {
        IsLoading = true;
        try
        {
            var drives = await _driveDiscovery.GetDrivesAsync();
            var readyRoots = drives.Where(d => d.IsReady).Select(d => d.RootPath).ToList();
            var prev = preferredDrive ?? SelectedDriveRoot;

            Drives.Clear();
            foreach (var r in readyRoots) Drives.Add(r);

            SelectedDriveRoot = readyRoots.FirstOrDefault(r => r.Equals(prev, StringComparison.OrdinalIgnoreCase))
                                ?? readyRoots.FirstOrDefault();

            await LoadCurrentDriveAsync(forceRefresh: false);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error loading applications: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnSelectedDriveRootChanged(string? value)
    {
        if (!IsLoading && !string.IsNullOrWhiteSpace(value))
        {
            _ = LoadCurrentDriveAsync(forceRefresh: false);
        }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    [RelayCommand]
    private void SetFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return;
        SelectedFilter = filter;
        ApplyFilter();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (SelectedScan is null)
        {
            await LoadDrivesAsync();
            return;
        }

        IsLoading = true;
        try
        {
            var paths = _allProfiles.SelectMany(p => p.Locations).Select(l => l.FullPath).ToList();
            var pruned = await _scanRepository.ReconcileMissingEntriesAsync(SelectedScan.Id, paths);
            await LoadCurrentDriveAsync(forceRefresh: pruned > 0);
            _toasts.Show(
                pruned > 0 ? $"Refreshed — removed {pruned} deleted location(s)." : "Refreshed — all listed locations still exist.",
                pruned > 0 ? ToastLevel.Success : ToastLevel.Info);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Refresh failed: {ex.Message}", ToastLevel.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task RefreshAnalysisAsync()
    {
        if (SelectedScan is null) return;
        var paths = _allProfiles.SelectMany(p => p.Locations).Select(l => l.FullPath).ToList();
        await _scanRepository.ReconcileMissingEntriesAsync(SelectedScan.Id, paths);
        await LoadCurrentDriveAsync(forceRefresh: true);
        _toasts.Show("Re-analyzed installed applications & dev environments.", ToastLevel.Success);
    }

    [RelayCommand]
    private void CopyCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        try
        {
            Clipboard.SetText(command);
            _toasts.Show($"Copied: {command}", ToastLevel.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Clipboard error: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private async Task InspectLocationAsync(ApplicationLocationRowViewModel? loc)
    {
        if (loc is null || string.IsNullOrWhiteSpace(SelectedDriveRoot) || !loc.EntryId.HasValue)
        {
            return;
        }

        await _analyzerVm.OpenAtEntryAsync(SelectedDriveRoot, loc.EntryId.Value);
        _navigation.NavigateTo(_analyzerVm);
    }

    [RelayCommand]
    private void OpenInExplorer(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            ExplorerLauncher.RevealInExplorer(path);
        }
    }

    private async Task LoadCurrentDriveAsync(bool forceRefresh)
    {
        var previous = _loadCts;
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try { previous?.Cancel(); } catch { }
        previous?.Dispose();
        var ct = cts.Token;

        _allProfiles.Clear();
        Applications.Clear();
        SelectedApplication = null;
        SelectedScan = null;
        HasScanData = false;
        ResetKpis();

        if (string.IsNullOrWhiteSpace(SelectedDriveRoot)) return;

        IsLoading = true;
        try
        {
            await Task.Delay(16, ct);
            var latest = await Task.Run(() => _stats.GetLatestCompletedScanAsync(SelectedDriveRoot, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (latest is null)
            {
                StatusMessage = $"No completed scan for {SelectedDriveRoot}. Scan the drive from Overview first.";
                return;
            }

            SelectedScan = latest;
            HasScanData = true;
            StatusMessage = "Analyzing installed applications & developer environments...";

            var profiles = await _appDiscovery.DiscoverAsync(latest.Id, forceRefresh, ct);
            ct.ThrowIfCancellationRequested();
            _allProfiles = profiles.Select(p => new ApplicationProfileRowViewModel(p)).ToList();

            var devProfiles = profiles
                .Where(p => p.Kind is ApplicationKind.DevEnvironment or ApplicationKind.AiAndRuntime)
                .ToList();
            var vdiskLocations = profiles
                .SelectMany(p => p.Locations)
                .Where(l => l.IsVirtualDisk)
                .ToList();
            var browserProfiles = profiles
                .Where(p => p.Kind == ApplicationKind.Browser)
                .ToList();

            var devTotal = devProfiles.Sum(p => p.TotalAllocatedBytes);
            var vdiskTotal = vdiskLocations.Sum(l => l.AllocatedBytes);
            var browserTotal = browserProfiles.Sum(p => p.TotalAllocatedBytes);
            var visibleCount = devProfiles.Count + browserProfiles.Count;

            TotalAppStorageText = PathUtil.FormatBytes(devTotal + browserTotal);
            DevToolsStorageText = PathUtil.FormatBytes(devTotal);
            DevToolsCountText = $"{devProfiles.Count:N0} environment(s)";
            VirtualDisksStorageText = PathUtil.FormatBytes(vdiskTotal);
            VirtualDisksCountText = $"{vdiskLocations.Count:N0} virtual disk(s) · compact only";
            BrowsersStorageText = PathUtil.FormatBytes(browserTotal);
            BrowsersCountText = $"{browserProfiles.Count:N0} browser profile(s)";
            DetectedAppsCountText = $"{visibleCount:N0} profiles";

            ApplyFilter();
            var scanTime = (latest.CompletedAt ?? latest.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            StatusMessage = $"Data from scan: {scanTime} · Detected {devProfiles.Count:N0} dev environment(s), {vdiskLocations.Count:N0} virtual disk(s), and {browserProfiles.Count:N0} browser(s).";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                StatusMessage = $"Application discovery failed: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<ApplicationProfileRowViewModel> q = _allProfiles;

        q = SelectedFilter switch
        {
            "DevEnvironments" => q.Where(p => p.Kind is ApplicationKind.DevEnvironment or ApplicationKind.AiAndRuntime),
            "InstalledApps" => q.Where(p => p.Kind == ApplicationKind.InstalledApp),
            "Browsers" => q.Where(p => p.Kind == ApplicationKind.Browser),
            "VirtualDisks" => q.Where(p => p.HasVirtualDisk),
            _ => q
        };

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            q = q.Where(p =>
                p.ApplicationName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                p.PublisherLine.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                p.Locations.Any(l => l.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        var list = q.ToList();
        Applications.Clear();
        foreach (var item in list) Applications.Add(item);
        SelectedApplication = Applications.FirstOrDefault();
    }

    private void ResetKpis()
    {
        TotalAppStorageText = "—";
        DevToolsStorageText = "—";
        VirtualDisksStorageText = "—";
        BrowsersStorageText = "—";
        DevToolsCountText = "0 environments";
        VirtualDisksCountText = "0 virtual disks";
        BrowsersCountText = "0 browsers";
        DetectedAppsCountText = "0 apps";
    }

    private void OnScanFinished(object? sender, ScanSessionInfo info)
    {
        if (info.Status != ScanStatus.Completed) return;
        _dispatcher.Post(async () =>
        {
            if (SelectedDriveRoot is not null && SelectedDriveRoot.Equals(info.DriveLetter, StringComparison.OrdinalIgnoreCase))
            {
                await LoadCurrentDriveAsync(forceRefresh: true);
            }
        });
    }
}
