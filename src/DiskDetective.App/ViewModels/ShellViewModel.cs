using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed partial class NavItemViewModel : ObservableObject
{
    public string Label { get; }
    public string Icon { get; }
    public string AutomationId { get; }
    public object Target { get; }

    [ObservableProperty]
    private bool _isSelected;

    public NavItemViewModel(string label, string icon, object target, string? automationId = null)
    {
        Label = label;
        Icon = icon;
        Target = target;
        AutomationId = automationId ?? ("Nav_" + label.Replace(" ", ""));
    }
}

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly INavigationService _navigation;
    private readonly IThemeService _themeService;
    private readonly ISettingsService _settingsService;
    private readonly IScanCoordinator _coordinator;
    private readonly IDiskMonitoringService _monitoring;
    private readonly IToastService _toasts;
    private readonly IUiDispatcher _dispatcher;

    [ObservableProperty]
    private object? _currentPage;

    [ObservableProperty]
    private string _footerTitle = "MONITORING OFF";

    [ObservableProperty]
    private string _footerSubtitle = "Start live growth monitoring in Growth Monitor.";

    [ObservableProperty]
    private string _privilegeLabel = "Standard";

    [ObservableProperty]
    private bool _hasActiveScans;

    [ObservableProperty]
    private bool _isMonitoringActive;

    [ObservableProperty]
    private bool _isMonitoringPaused;

    [ObservableProperty]
    private bool _isTabLoading;

    [ObservableProperty]
    private string _tabLoadingMessage = "Loading...";

    public ObservableCollection<NavItemViewModel> NavItems { get; } = new();
    public ObservableCollection<ToastItem> Toasts { get; }

    public OverviewViewModel OverviewVm { get; }
    public ExploreViewModel ExploreVm { get; }
    public DiskAnalyzerViewModel DiskAnalyzerVm { get; }
    public TreemapViewModel TreemapVm { get; }
    public ClassificationViewModel ClassificationVm { get; }
    public GrowthMonitorViewModel GrowthMonitorVm { get; }
    public AlertsViewModel AlertsVm { get; }
    public ProcessActivityViewModel ProcessActivityVm { get; }
    public ApplicationsViewModel ApplicationsVm { get; }
    public LargeFilesViewModel LargeFilesVm { get; }
    public ScanHistoryViewModel ScanHistoryVm { get; }
    public SettingsViewModel SettingsVm { get; }

    public ShellViewModel(
        INavigationService navigation,
        IThemeService themeService,
        ISettingsService settingsService,
        IScanCoordinator coordinator,
        IDiskMonitoringService monitoring,
        IToastService toastService,
        IUiDispatcher dispatcher,
        OverviewViewModel overviewVm,
        ExploreViewModel exploreVm,
        DiskAnalyzerViewModel diskAnalyzerVm,
        TreemapViewModel treemapVm,
        ClassificationViewModel classificationVm,
        GrowthMonitorViewModel growthMonitorVm,
        AlertsViewModel alertsVm,
        ProcessActivityViewModel processActivityVm,
        ApplicationsViewModel applicationsVm,
        LargeFilesViewModel largeFilesVm,
        ScanHistoryViewModel scanHistoryVm,
        SettingsViewModel settingsVm)
    {
        _navigation = navigation;
        _themeService = themeService;
        _settingsService = settingsService;
        _coordinator = coordinator;
        _monitoring = monitoring;
        _toasts = toastService;
        _dispatcher = dispatcher;
        Toasts = toastService.Items;

        OverviewVm = overviewVm;
        ExploreVm = exploreVm;
        DiskAnalyzerVm = diskAnalyzerVm;
        TreemapVm = treemapVm;
        ClassificationVm = classificationVm;
        GrowthMonitorVm = growthMonitorVm;
        AlertsVm = alertsVm;
        ProcessActivityVm = processActivityVm;
        ApplicationsVm = applicationsVm;
        LargeFilesVm = largeFilesVm;
        ScanHistoryVm = scanHistoryVm;
        SettingsVm = settingsVm;

        PrivilegeLabel = DetectIsElevated() ? "Elevated" : "Standard";

        _navigation.RegisterHost(page =>
        {
            // Deep-links into consolidated sub-views transparently open their parent tab.
            object hostPage = page;
            if (ReferenceEquals(page, treemapVm))
            {
                exploreVm.ActiveSubTab = "Treemap";
                hostPage = exploreVm;
            }
            else if (ReferenceEquals(page, diskAnalyzerVm))
            {
                exploreVm.ActiveSubTab = "FolderTree";
                hostPage = exploreVm;
            }
            else if (ReferenceEquals(page, largeFilesVm))
            {
                exploreVm.ActiveSubTab = "LargeFiles";
                hostPage = exploreVm;
            }
            else if (ReferenceEquals(page, alertsVm))
            {
                growthMonitorVm.ShowAlertsTabCommand.Execute(null);
                hostPage = growthMonitorVm;
            }
            else if (ReferenceEquals(page, scanHistoryVm))
            {
                hostPage = settingsVm;
            }

            CurrentPage = hostPage;
            foreach (var item in NavItems)
            {
                item.IsSelected = ReferenceEquals(item.Target, hostPage);
            }
        });

        NavItems.Add(new NavItemViewModel("Overview", "\uE80F", overviewVm));
        NavItems.Add(new NavItemViewModel("Explore", "\uE80A", exploreVm));
        NavItems.Add(new NavItemViewModel("Cleanup", "\uE74D", classificationVm));
        NavItems.Add(new NavItemViewModel("Dev Environments", "\uE943", applicationsVm));
        NavItems.Add(new NavItemViewModel("Growth Monitor", "\uE9D2", growthMonitorVm));
        NavItems.Add(new NavItemViewModel("Settings", "\uE713", settingsVm));

        _coordinator.ProgressChanged += OnScanProgressChanged;
        _coordinator.ScanFinished += OnScanFinished;
        _monitoring.StatusChanged += OnMonitoringStatusChanged;
        _monitoring.AlertRaised += OnMonitoringAlertRaised;
        UpdateIdleFooterFromMonitoring(_monitoring.Status);
    }

    public void Initialize()
    {
        _navigation.NavigateTo(OverviewVm);
        _ = OverviewVm.LoadAsync();
    }

    [RelayCommand]
    private void Navigate(NavItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var target = item.Target;
        if (ReferenceEquals(CurrentPage, target))
        {
            return;
        }

        IsTabLoading = true;
        TabLoadingMessage = $"Loading {item.Label}...";
        _navigation.NavigateTo(target);

        // Defer data loading to DispatcherPriority.Background so WPF paints the new section
        // immediately (< 16 ms) without blocking on SQLite or drive-discovery calls.
        // Pages that already have loaded data skip redundant full reloads on tab switch.
        _dispatcher.PostBackground(async () =>
        {
            try
            {
                if (target is OverviewViewModel o && o.Drives.Count == 0) await o.LoadAsync();
                else if (target is ExploreViewModel ex) await ex.EnsureActiveLoadedAsync();
                else if (target is ClassificationViewModel c && !c.HasScanData) await c.LoadDrivesAsync();
                else if (target is GrowthMonitorViewModel g)
                {
                    if (!g.HasDrives) await g.LoadDrivesAsync();
                    else await g.RefreshActiveTabAsync();
                }
                else if (target is ApplicationsViewModel ap && !ap.HasScanData) await ap.LoadDrivesAsync();
                else if (target is SettingsViewModel s)
                {
                    s.Reload();
                    if (ScanHistoryVm.Sessions.Count == 0) await ScanHistoryVm.LoadSessionsAsync();
                }
            }
            finally
            {
                IsTabLoading = false;
            }
        });
    }

    [RelayCommand]
    public async Task ToggleThemeAsync()
    {
        var next = _themeService.CurrentTheme.Equals("Dark", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        _themeService.ApplyTheme(next);

        var settings = _settingsService.Current;
        settings.Theme = next;
        await _settingsService.SaveAsync(settings);
    }

    private void OnScanProgressChanged(object? sender, ScanProgress progress)
    {
        _dispatcher.Post(() =>
        {
            var active = _coordinator.ActiveScans;
            HasActiveScans = active.Count > 0;
            if (!HasActiveScans)
            {
                UpdateIdleFooterFromMonitoring(_monitoring.Status);
                return;
            }

            var drive = string.IsNullOrWhiteSpace(progress.CurrentPath)
                ? ""
                : PathUtil.GetDriveRoot(progress.CurrentPath).TrimEnd('\\');
            var verb = progress.Status == ScanStatus.Paused ? "PAUSED" : "SCANNING";
            FooterTitle = string.IsNullOrEmpty(drive) ? verb : $"{verb} {drive}";
            FooterSubtitle = $"{progress.FilesScanned:N0} files · {progress.FilesPerSecond:0} files/s · {PathUtil.FormatBytes(progress.LogicalBytes)}";
        });
    }

    private void OnScanFinished(object? sender, ScanSessionInfo info)
    {
        _dispatcher.Post(() =>
        {
            var active = _coordinator.ActiveScans;
            HasActiveScans = active.Count > 0;
            if (!HasActiveScans)
            {
                UpdateIdleFooterFromMonitoring(_monitoring.Status);
            }
        });
    }

    private void OnMonitoringStatusChanged(object? sender, MonitoringStatusSnapshot status)
    {
        _dispatcher.Post(() =>
        {
            if (!HasActiveScans)
            {
                UpdateIdleFooterFromMonitoring(status);
            }
            else
            {
                IsMonitoringActive = status.State == MonitoringState.Running;
                IsMonitoringPaused = status.State == MonitoringState.Paused;
            }
        });
    }

    private void OnMonitoringAlertRaised(object? sender, DiskAlertRecord alert)
    {
        _dispatcher.Post(() =>
        {
            var level = alert.Severity == AlertSeverity.Critical ? ToastLevel.Error : ToastLevel.Warning;
            _toasts.Show($"{alert.Title}: {alert.Message}", level);
        });
    }

    private void UpdateIdleFooterFromMonitoring(MonitoringStatusSnapshot status)
    {
        IsMonitoringActive = status.State == MonitoringState.Running;
        IsMonitoringPaused = status.State == MonitoringState.Paused;

        if (status.State == MonitoringState.Running)
        {
            var engineLabel = status.UsnJournalActive ? "USN + Watcher" : "Watcher + Snapshots";
            var drives = status.MonitoredDrives.Count > 0
                ? string.Join(", ", status.MonitoredDrives.Select(d => d.TrimEnd('\\')))
                : "drives";
            FooterTitle = "MONITORING ACTIVE";
            FooterSubtitle = $"{engineLabel} · {drives} · {status.EventsCapturedSession:N0} events";
        }
        else if (status.State == MonitoringState.Paused)
        {
            FooterTitle = "MONITORING PAUSED";
            FooterSubtitle = "Live capture paused. Resume in Growth Monitor.";
        }
        else
        {
            FooterTitle = "MONITORING OFF";
            FooterSubtitle = "Start live growth monitoring in Growth Monitor.";
        }
    }

    private static bool DetectIsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
