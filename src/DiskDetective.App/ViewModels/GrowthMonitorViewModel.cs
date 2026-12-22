using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed record DeltaThresholdOption(string Label, long Bytes)
{
    public override string ToString() => Label;
}

public sealed record GrowthRowViewModel(
    FolderGrowthItem Item,
    string PreviousDisplay,
    string CurrentDisplay,
    string DeltaDisplay,
    string PercentDisplay,
    string StatusTag,
    string RecommendationText,
    string SuggestedCommand,
    bool HasSuggestedCommand,
    bool IsGrowing,
    bool IsNewOrRemoved,
    bool CanInspect)
{
    public string Name => Item.Name;
    public string FullPath => Item.FullPath;
}

public sealed record LiveChangeRowViewModel(
    FileChangeRecord Model,
    string TimeText,
    string ChangeTypeLabel,
    string FileName,
    string CurrentSizeText,
    string DeltaText,
    bool IsPositiveDelta,
    bool IsNegativeDelta)
{
    public string FullPath => Model.FullPath;
    public string Source => Model.Source;
    public DateTimeOffset Timestamp => Model.Timestamp;
    public long CurrentSizeValue => Model.CurrentSize ?? 0;
    public long SizeDelta => Model.SizeDelta;
}

public sealed record LiveFolderGrowthRowViewModel(
    FolderGrowthStat Model,
    string NetAddedText,
    string EventsText,
    string LastActivityText)
{
    public string Name => Model.Name;
    public string DirectoryPath => Model.DirectoryPath;
    public long NetBytesAdded => Model.NetBytesAdded;
}

public sealed record LiveExtensionRowViewModel(
    ExtensionGrowthStat Model,
    string ExtensionLabel,
    string NetAddedText,
    string EventsText);

public sealed record SnapshotListRowViewModel(
    StorageSnapshotRecord Model,
    string TimeText,
    string UsedText,
    string FreeText);

public sealed record DiskAlertRowViewModel(
    DiskAlertRecord Model,
    string TimeText,
    string SeverityLabel,
    string StatusLabel,
    Brush BadgeBg,
    Brush BadgeFg)
{
    public string DriveLabel => Model.DriveRoot.TrimEnd('\\');
    public string Title => Model.Title;
    public string Message => Model.Message;
    public DateTimeOffset CreatedAt => Model.CreatedAt;
}

public sealed partial class GrowthTreemapTileViewModel : ObservableObject
{
    public GrowthRowViewModel Row { get; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public string Name => Row.Name;
    public string FullPath => Row.FullPath;
    public string DeltaDisplay => Row.DeltaDisplay;
    public double SharePercent { get; init; }
    public string SharePercentText => $"{Math.Round(SharePercent):0}% of {(Row.IsGrowing ? "growth" : "shrink")}";
    public string TooltipText => $"{Row.FullPath}\n{Row.DeltaDisplay} ({SharePercent:0.0}%)";
    public bool ShowLabels => Width >= 64 && Height >= 44;
    public bool ShowShare => Width >= 90 && Height >= 54;
    public string FillKey => Row.IsGrowing ? "TileSystemFill" : "TileCacheFill";
    public string BorderKey => Row.IsGrowing ? "TileSystemBorder" : "TileCacheBorder";
    public string TextKey => Row.IsGrowing ? "TileSystemText" : "TileCacheText";
    public Brush FillBrush => DriveCardItemViewModel.LookupBrush(FillKey);
    public Brush BorderBrush => IsSelected
        ? DriveCardItemViewModel.LookupBrush("TileSelectedBorder")
        : DriveCardItemViewModel.LookupBrush(BorderKey);
    public Brush TextBrush => DriveCardItemViewModel.LookupBrush(TextKey);
    public Thickness BorderThickness => IsSelected ? new Thickness(2) : new Thickness(1);

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(BorderBrush));
        OnPropertyChanged(nameof(BorderThickness));
    }

    public GrowthTreemapTileViewModel(GrowthRowViewModel row) => Row = row;
}

public sealed partial class LiveGrowthTreemapTileViewModel : ObservableObject
{
    public FolderGrowthStat Model { get; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public string Name => Model.Name;
    public string DirectoryPath => Model.DirectoryPath;
    public string DeltaDisplay { get; init; } = string.Empty;
    public string EventsText => $"{Model.EventCount:N0} events · {Model.LastActivityUtc.ToLocalTime():HH:mm:ss}";
    public string ShareText { get; init; } = string.Empty;
    public string? ProcessName { get; init; }
    public string ProcessDisplay => string.IsNullOrWhiteSpace(ProcessName) ? string.Empty : $"by {ProcessName}";
    public bool ShowProcess => !string.IsNullOrWhiteSpace(ProcessName) && Width >= 96 && Height >= 68;
    public string TooltipText => string.IsNullOrWhiteSpace(ProcessName)
        ? $"{Model.DirectoryPath}\n{DeltaDisplay} ({Model.EventCount:N0} events)"
        : $"{Model.DirectoryPath}\n{DeltaDisplay} ({Model.EventCount:N0} events) · Process: {ProcessName}";
    public bool ShowLabels => Width >= 64 && Height >= 44;
    public bool ShowShare => Width >= 90 && Height >= 54;
    public Brush FillBrush => DriveCardItemViewModel.LookupBrush(Model.NetBytesAdded > 0 ? "TileSystemFill" : "TileDevFill");
    public Brush BorderBrush => IsSelected
        ? DriveCardItemViewModel.LookupBrush("TileSelectedBorder")
        : DriveCardItemViewModel.LookupBrush(Model.NetBytesAdded > 0 ? "TileSystemBorder" : "TileDevBorder");
    public Brush TextBrush => DriveCardItemViewModel.LookupBrush(Model.NetBytesAdded > 0 ? "TileSystemText" : "TileDevText");
    public Thickness BorderThickness => IsSelected ? new Thickness(2) : new Thickness(1);

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(BorderBrush));
        OnPropertyChanged(nameof(BorderThickness));
    }

    public LiveGrowthTreemapTileViewModel(FolderGrowthStat model) => Model = model;
}

public sealed partial class GrowthMonitorViewModel : ObservableObject
{
    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IStorageStatisticsService _stats;
    private readonly IScanCoordinator _coordinator;
    private readonly IDiskMonitoringService _monitoring;
    private readonly ISettingsService _settingsService;
    private readonly INavigationService _navigation;
    private readonly DiskAnalyzerViewModel _analyzerVm;
    private readonly LargeFilesViewModel _largeFilesVm;
    private readonly IToastService _toasts;
    private readonly IUiDispatcher _dispatcher;

    private DriveGrowthReport? _currentReport;
    private bool _suppressReload;
    private CancellationTokenSource? _loadCts;
    private bool _isRefreshingLive;
    private long _lastRenderedChangeId = -1;
    private long _lastTimelineSnapshotId = -1;
    private long _lastTimelineUsedBytes = -1;
    private readonly DispatcherTimer _liveUiTimer;

    // Sub-tabs: Live | Diff | Alerts
    [ObservableProperty]
    private bool _isLiveTab = true;

    [ObservableProperty]
    private bool _isDiffTab;

    [ObservableProperty]
    private Brush _growthLastHourBrush = DriveCardItemViewModel.LookupBrush("TextPrimary");

    [ObservableProperty]
    private Brush _growthLast24HoursBrush = DriveCardItemViewModel.LookupBrush("TextPrimary");

    [ObservableProperty]
    private bool _isAlertsTab;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasDrives;

    [ObservableProperty]
    private bool _hasComparison;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _selectedDrive;

    [ObservableProperty]
    private DeltaThresholdOption _selectedThreshold;

    [ObservableProperty]
    private DeltaThresholdOption _selectedLiveMinSize;

    [ObservableProperty]
    private bool _showGrowingTab = true;

    [ObservableProperty]
    private bool _showShrinkingTab;

    [ObservableProperty]
    private bool _isDiffTreemapView = true;

    [ObservableProperty]
    private bool _isDiffTableView;

    [ObservableProperty]
    private bool _isLiveTreemapView = true;

    [ObservableProperty]
    private bool _isLiveTableView;

    [ObservableProperty]
    private GrowthTreemapTileViewModel? _selectedGrowthTile;

    [ObservableProperty]
    private LiveGrowthTreemapTileViewModel? _selectedLiveTreemapTile;

    private double _growthTreemapWidth = 900;
    private double _growthTreemapHeight = 320;
    private double _liveTreemapWidth = 900;
    private double _liveTreemapHeight = 220;

    // Live Monitoring state
    [ObservableProperty]
    private string _monitoringStateText = "STOPPED";

    [ObservableProperty]
    private string _monitoringEngineText = "FileSystemWatcher + Snapshots";

    [ObservableProperty]
    private string _monitoringLimitationNote = "Click Start Monitoring to track real-time file writes and periodic storage snapshots. See Process Activity for per-process write attribution.";

    [ObservableProperty]
    private bool _isMonitoringRunning;

    [ObservableProperty]
    private bool _isMonitoringPaused;

    [ObservableProperty]
    private bool _isMonitoringStopped = true;

    [ObservableProperty]
    private string _growthLastHourText = "—";

    [ObservableProperty]
    private string _growthLast24HoursText = "—";

    [ObservableProperty]
    private string _eventsCapturedText = "0";

    [ObservableProperty]
    private string _lastSnapshotText = "No snapshots yet";

    [ObservableProperty]
    private string _timelineHeadingText = "Storage Growth Timeline (24h)";

    [ObservableProperty]
    private string _topFoldersHeadingText = "Top Growing Folders (24h)";

    [ObservableProperty]
    private string _topTypesHeadingText = "Top Growing Types (24h)";

    [ObservableProperty]
    private string _liveGrowthSectionHeadingText = "Recent File Changes & Live Growth (24h)";

    [ObservableProperty]
    private int _unacknowledgedAlertsCount;

    [ObservableProperty]
    private bool _hasAlerts;

    public string AlertsTabLabel => UnacknowledgedAlertsCount > 0
        ? $"Alerts & Thresholds ({UnacknowledgedAlertsCount})"
        : "Alerts & Thresholds";

    // Editable Alert Thresholds
    [ObservableProperty]
    private double _lowSpaceThresholdGb = 10.0;

    [ObservableProperty]
    private double _highUsageThresholdPercent = 90.0;

    [ObservableProperty]
    private double _hourlyGrowthAlertGb = 5.0;

    [ObservableProperty]
    private double _rapidDirectoryGrowthAlertMb = 500.0;

    [ObservableProperty]
    private int _snapshotIntervalMinutes = 15;

    [ObservableProperty]
    private int _monitoringRetentionDays = 14;

    [ObservableProperty]
    private bool _autoStartMonitoring;

    // Scan-to-Scan Diff state
    [ObservableProperty]
    private string _latestScanText = "—";

    [ObservableProperty]
    private string _previousScanText = "—";

    [ObservableProperty]
    private string _comparisonWindowText = string.Empty;

    [ObservableProperty]
    private string _netDeltaText = "—";

    [ObservableProperty]
    private string _netDeltaPercentText = string.Empty;

    [ObservableProperty]
    private bool _netDeltaPositive;

    [ObservableProperty]
    private bool _netDeltaNegative;

    [ObservableProperty]
    private string _growingSummaryText = "0 folders";

    [ObservableProperty]
    private string _growingBytesText = "0 B";

    [ObservableProperty]
    private string _shrinkingSummaryText = "0 folders";

    [ObservableProperty]
    private string _shrinkingBytesText = "0 B";

    [ObservableProperty]
    private string _snapshotCoverageNote = string.Empty;

    [ObservableProperty]
    private string _emptyStateTitle = "One More Scan Needed";

    [ObservableProperty]
    private string _emptyStateMessage = "Scan-to-Scan Diff compares the latest completed scan against the previous scan for the selected drive.";

    [ObservableProperty]
    private string _tableEmptyMessage = string.Empty;

    [ObservableProperty]
    private bool _isTableEmpty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartScan))]
    private bool _isScanning;

    public bool CanStartScan => !IsScanning;

    public ObservableCollection<string> Drives { get; } = new();
    public ObservableCollection<GrowthRowViewModel> Rows { get; } = new();
    public ObservableCollection<GrowthTreemapTileViewModel> GrowthTreemapItems { get; } = new();
    public ObservableCollection<LiveGrowthTreemapTileViewModel> LiveGrowthTreemapItems { get; } = new();

    // Live Monitoring collections
    [ObservableProperty]
    private IReadOnlyList<StorageSnapshotRecord> _timelinePoints = Array.Empty<StorageSnapshotRecord>();

    public ObservableCollection<SnapshotListRowViewModel> RecentSnapshots { get; } = new();
    public ObservableCollection<LiveFolderGrowthRowViewModel> TopGrowingFolders { get; } = new();
    public ObservableCollection<LiveExtensionRowViewModel> TopGrowingExtensions { get; } = new();
    public ObservableCollection<LiveChangeRowViewModel> RecentChanges { get; } = new();
    public ObservableCollection<DiskAlertRowViewModel> Alerts { get; } = new();

    public IReadOnlyList<DeltaThresholdOption> ThresholdOptions { get; } =
    [
        new("≥ 10 MB", 10L * 1024 * 1024),
        new("≥ 25 MB", 25L * 1024 * 1024),
        new("≥ 100 MB", 100L * 1024 * 1024),
        new("≥ 500 MB", 500L * 1024 * 1024)
    ];

    public IReadOnlyList<DeltaThresholdOption> LiveMinSizeOptions { get; } =
    [
        new("All sizes", 0),
        new("≥ 1 MB", 1L * 1024 * 1024),
        new("≥ 5 MB", 5L * 1024 * 1024),
        new("≥ 50 MB", 50L * 1024 * 1024)
    ];

    public string GrowingTabLabel => _currentReport is null
        ? "Growing / New"
        : $"Growing / New ({_currentReport.GrowingFolders.Count})";

    public string ShrinkingTabLabel => _currentReport is null
        ? "Shrank / Removed"
        : $"Shrank / Removed ({_currentReport.ShrinkingFolders.Count})";

    public GrowthMonitorViewModel(
        IDriveDiscoveryService driveDiscovery,
        IStorageStatisticsService stats,
        IScanCoordinator coordinator,
        IDiskMonitoringService monitoring,
        ISettingsService settingsService,
        INavigationService navigation,
        DiskAnalyzerViewModel analyzerVm,
        LargeFilesViewModel largeFilesVm,
        IToastService toasts,
        IUiDispatcher dispatcher)
    {
        _driveDiscovery = driveDiscovery;
        _stats = stats;
        _coordinator = coordinator;
        _monitoring = monitoring;
        _settingsService = settingsService;
        _navigation = navigation;
        _analyzerVm = analyzerVm;
        _largeFilesVm = largeFilesVm;
        _toasts = toasts;
        _dispatcher = dispatcher;

        _selectedThreshold = ThresholdOptions[1]; // ≥ 25 MB default
        _selectedLiveMinSize = LiveMinSizeOptions[0]; // All sizes

        LoadThresholdSettings();
        ApplyMonitoringStatus(_monitoring.Status);

        _coordinator.ScanFinished += OnScanFinished;
        _coordinator.ProgressChanged += OnScanProgressChanged;
        _monitoring.StatusChanged += OnMonitoringStatusChanged;
        _monitoring.ChangesPersisted += OnMonitoringChangesPersisted;
        _monitoring.AlertRaised += OnMonitoringAlertRaised;

        _liveUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _liveUiTimer.Tick += (_, _) =>
        {
            if (IsMonitoringRunning && IsLiveTab)
            {
                _ = RefreshLiveAsync();
            }
        };
        if (IsMonitoringRunning)
        {
            _liveUiTimer.Start();
        }
    }

    partial void OnSelectedDriveChanged(string? value)
    {
        if (!_suppressReload && !string.IsNullOrWhiteSpace(value))
        {
            _ = RefreshAsync();
        }
    }

    partial void OnSelectedThresholdChanged(DeltaThresholdOption value)
    {
        if (!_suppressReload && !string.IsNullOrWhiteSpace(SelectedDrive))
        {
            _ = RefreshDiffAsync();
        }
    }

    partial void OnSelectedLiveMinSizeChanged(DeltaThresholdOption value)
    {
        if (!_suppressReload && !string.IsNullOrWhiteSpace(SelectedDrive))
        {
            _ = RefreshLiveAsync();
        }
    }

    partial void OnUnacknowledgedAlertsCountChanged(int value) => OnPropertyChanged(nameof(AlertsTabLabel));

    [RelayCommand]
    private void ShowLiveTab()
    {
        IsLiveTab = true;
        IsDiffTab = false;
        IsAlertsTab = false;
        _ = RefreshLiveAsync();
    }

    [RelayCommand]
    private void ShowDiffTab()
    {
        IsLiveTab = false;
        IsDiffTab = true;
        IsAlertsTab = false;
        _ = RefreshDiffAsync();
    }

    public void PrepareAlertsView() => LoadThresholdSettings();
    public Task RefreshAlertsPublicAsync() => RefreshAlertsAsync();

    [RelayCommand]
    private void ShowAlertsTab()
    {
        IsLiveTab = false;
        IsDiffTab = false;
        IsAlertsTab = true;
        LoadThresholdSettings();
        _ = RefreshAlertsAsync();
    }

    [RelayCommand]
    public async Task LoadDrivesAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var drives = await Task.Run(() => _driveDiscovery.GetDrivesAsync());
            var ready = drives.Where(d => d.IsReady).Select(d => d.RootPath).ToList();

            var prev = SelectedDrive;
            _suppressReload = true;
            try
            {
                Drives.Clear();
                foreach (var d in ready)
                {
                    Drives.Add(d);
                }

                HasDrives = Drives.Count > 0;
                if (!HasDrives)
                {
                    SelectedDrive = null;
                    HasComparison = false;
                    Rows.Clear();
                    return;
                }

                var target = Drives.Contains(prev ?? string.Empty) ? prev! : Drives[0];
                SelectedDrive = target;
            }
            finally
            {
                _suppressReload = false;
            }

            IsScanning = _coordinator.ActiveScans.Count > 0;
            ApplyMonitoringStatus(_monitoring.Status);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDrive))
        {
            return;
        }

        IsLoading = true;
        try
        {
            await Task.Delay(16);
            await RefreshActiveTabAsync();
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task RefreshActiveTabAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDrive))
        {
            return;
        }

        if (IsLiveTab)
        {
            await RefreshLiveAsync();
        }
        else if (IsDiffTab)
        {
            await RefreshDiffAsync();
        }
        else if (IsAlertsTab)
        {
            await RefreshAlertsAsync();
        }
    }

    [RelayCommand]
    private async Task StartMonitoringAsync()
    {
        try
        {
            await _monitoring.StartAsync();
            _toasts.Show("Continuous disk growth monitoring started.", ToastLevel.Success);
            await RefreshLiveAsync();
            await RefreshAlertsAsync();
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not start monitoring: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private void PauseMonitoring()
    {
        _monitoring.Pause();
        _toasts.Show("Disk monitoring paused.", ToastLevel.Info);
    }

    [RelayCommand]
    private void ResumeMonitoring()
    {
        _monitoring.Resume();
        _toasts.Show("Disk monitoring resumed.", ToastLevel.Success);
    }

    [RelayCommand]
    private async Task StopMonitoringAsync()
    {
        await _monitoring.StopAsync();
        _toasts.Show("Disk monitoring stopped.", ToastLevel.Info);
    }

    [RelayCommand]
    private async Task CaptureSnapshotNowAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDrive))
        {
            return;
        }

        var snap = await _monitoring.CaptureSnapshotNowAsync(SelectedDrive);
        if (snap is not null)
        {
            _toasts.Show($"Snapshot recorded for {SelectedDrive.TrimEnd('\\')} ({PathUtil.FormatBytes(snap.UsedBytes)} used).", ToastLevel.Success);
            await RefreshLiveAsync();
            await RefreshAlertsAsync();
        }
    }

    [RelayCommand]
    private async Task SaveAlertSettingsAsync()
    {
        var s = _settingsService.Current;
        s.LowSpaceThresholdGb = Math.Max(0, LowSpaceThresholdGb);
        s.HighUsageThresholdPercent = Math.Clamp(HighUsageThresholdPercent, 1, 99.9);
        s.HourlyGrowthAlertGb = Math.Max(0, HourlyGrowthAlertGb);
        s.RapidDirectoryGrowthAlertMb = Math.Max(0, RapidDirectoryGrowthAlertMb);
        s.SnapshotIntervalMinutes = Math.Clamp(SnapshotIntervalMinutes, 1, 1440);
        s.MonitoringRetentionDays = Math.Clamp(MonitoringRetentionDays, 1, 365);
        s.AutoStartMonitoring = AutoStartMonitoring;

        await _settingsService.SaveAsync(s);
        _toasts.Show("Monitoring & alert thresholds saved.", ToastLevel.Success);
    }

    [RelayCommand]
    private async Task AcknowledgeAllAlertsAsync()
    {
        await _monitoring.AcknowledgeAllAlertsAsync();
        await RefreshAlertsAsync();
        _toasts.Show("All alerts acknowledged.", ToastLevel.Success);
    }

    [RelayCommand]
    private async Task CheckAlertsNowAsync()
    {
        var drivesToCheck = Drives.Count > 0
            ? Drives.ToList()
            : (!string.IsNullOrWhiteSpace(SelectedDrive) ? new List<string> { SelectedDrive } : new List<string>());

        foreach (var d in drivesToCheck)
        {
            await _monitoring.CaptureSnapshotNowAsync(d);
        }

        await RefreshAlertsAsync();
        _toasts.Show(
            UnacknowledgedAlertsCount > 0
                ? $"Checked {drivesToCheck.Count} drive(s) — {UnacknowledgedAlertsCount} active alert(s)."
                : $"Checked {drivesToCheck.Count} drive(s) — all drives are within configured thresholds.",
            UnacknowledgedAlertsCount > 0 ? ToastLevel.Warning : ToastLevel.Success);
    }

    [RelayCommand]
    private void OpenPathInExplorer(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            ExplorerLauncher.RevealInExplorer(path);
        }
    }

    private async Task RefreshLiveAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDrive) || _isRefreshingLive)
        {
            return;
        }

        _isRefreshingLive = true;
        try
        {
            var drive = SelectedDrive;
            var minBytes = SelectedLiveMinSize.Bytes;
            var needTable = IsLiveTableView;
            var windowHours = Math.Clamp(_settingsService.Current.TrayGrowthWindowHours, 1, 168);
            var windowSpan = TimeSpan.FromHours(windowHours);
            TimelineHeadingText = $"Storage Growth Timeline ({windowHours}h)";
            TopFoldersHeadingText = $"Top Growing Folders ({windowHours}h)";
            TopTypesHeadingText = $"Top Growing Types ({windowHours}h)";
            LiveGrowthSectionHeadingText = $"Recent File Changes & Live Growth ({windowHours}h)";

            // Offload SQLite queries to thread pool because Microsoft.Data.Sqlite executes
            // *Async methods synchronously on the calling thread.
            var (timeline, rate, folders, exts, changes) = await Task.Run(async () =>
            {
                var tl = await _monitoring.GetTimelineAsync(drive, windowSpan).ConfigureAwait(false);
                var rt = await _monitoring.GetGrowthRateAsync(drive).ConfigureAwait(false);
                var fl = await _monitoring.GetTopGrowingFoldersAsync(drive, windowSpan, 15).ConfigureAwait(false);
                var ex = await _monitoring.GetTopGrowingExtensionsAsync(drive, windowSpan, 12).ConfigureAwait(false);
                var ch = needTable
                    ? await _monitoring.GetRecentChangesAsync(drive, 100, minBytes).ConfigureAwait(false)
                    : Array.Empty<FileChangeRecord>();
                return (tl, rt, fl, ex, ch);
            });

            var latestSnapId = timeline.Count > 0 ? timeline[^1].Id : -1;
            var latestSnapUsed = timeline.Count > 0 ? timeline[^1].UsedBytes : -1;
            if (latestSnapId != _lastTimelineSnapshotId || latestSnapUsed != _lastTimelineUsedBytes || TimelinePoints.Count != timeline.Count)
            {
                _lastTimelineSnapshotId = latestSnapId;
                _lastTimelineUsedBytes = latestSnapUsed;
                // Single property assignment -> GrowthTimelineChart redraws ONCE instead of N times.
                TimelinePoints = timeline;

                RecentSnapshots.Clear();
                foreach (var p in timeline.Reverse().Take(12))
                {
                    RecentSnapshots.Add(new SnapshotListRowViewModel(
                        p,
                        p.Timestamp.ToLocalTime().ToString("HH:mm"),
                        $"{PathUtil.FormatBytes(p.UsedBytes)} used",
                        $"{PathUtil.FormatBytes(p.FreeBytes)} free"));
                }
            }

            GrowthLastHourText = rate.GrowthLastHourBytes.HasValue ? FormatSignedBytes(rate.GrowthLastHourBytes.Value) : "—";
            GrowthLastHourBrush = DriveCardItemViewModel.LookupBrush(
                rate.GrowthLastHourBytes is > 0 ? "HealthRed"
                : rate.GrowthLastHourBytes is < 0 ? "HealthGreen"
                : "TextPrimary");
            GrowthLast24HoursText = rate.GrowthLast24HoursBytes.HasValue ? FormatSignedBytes(rate.GrowthLast24HoursBytes.Value) : "—";
            GrowthLast24HoursBrush = DriveCardItemViewModel.LookupBrush(
                rate.GrowthLast24HoursBytes is > 0 ? "HealthRed"
                : rate.GrowthLast24HoursBytes is < 0 ? "HealthGreen"
                : "TextPrimary");
            LastSnapshotText = rate.LatestSnapshot is not null
                ? $"Last snapshot: {rate.LatestSnapshot.Timestamp.ToLocalTime():HH:mm:ss} ({timeline.Count} in {windowHours}h)"
                : "No snapshots yet";

            TopGrowingFolders.Clear();
            foreach (var f in folders)
            {
                TopGrowingFolders.Add(new LiveFolderGrowthRowViewModel(
                    f,
                    FormatSignedBytes(f.NetBytesAdded),
                    $"{f.EventCount:N0} events",
                    f.LastActivityUtc.ToLocalTime().ToString("HH:mm:ss")));
            }

            if (IsLiveTreemapView)
            {
                RebuildLiveGrowthTreemap();
            }

            TopGrowingExtensions.Clear();
            foreach (var ext in exts)
            {
                var label = ext.Extension == "(none)" ? "(none)" : "." + ext.Extension;
                TopGrowingExtensions.Add(new LiveExtensionRowViewModel(
                    ext,
                    label,
                    FormatSignedBytes(ext.NetBytesAdded),
                    $"{ext.EventCount:N0} events"));
            }

            if (needTable)
            {
                var newestChangeId = changes.Count > 0 ? changes[0].Id : -1;
                if (newestChangeId != _lastRenderedChangeId || RecentChanges.Count != changes.Count)
                {
                    _lastRenderedChangeId = newestChangeId;
                    RecentChanges.Clear();
                    foreach (var c in changes)
                    {
                        var fileName = Path.GetFileName(c.FullPath);
                        if (string.IsNullOrWhiteSpace(fileName))
                        {
                            fileName = c.FullPath;
                        }

                        RecentChanges.Add(new LiveChangeRowViewModel(
                            c,
                            c.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                            c.ChangeType.ToString().ToUpperInvariant(),
                            fileName,
                            c.CurrentSize.HasValue ? PathUtil.FormatBytes(c.CurrentSize.Value) : "—",
                            c.SizeDelta == 0 ? "0 B" : FormatSignedBytes(c.SizeDelta),
                            c.SizeDelta > 0,
                            c.SizeDelta < 0));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            _isRefreshingLive = false;
        }
    }

    private async Task RefreshAlertsAsync()
    {
        try
        {
            var items = await Task.Run(() => _monitoring.GetAlertsAsync(unacknowledgedOnly: true, limit: 100));
            Alerts.Clear();
            var unack = 0;
            foreach (var a in items)
            {
                if (!a.IsAcknowledged)
                {
                    unack++;
                }

                var bgKey = a.Severity switch
                {
                    AlertSeverity.Critical => "BadgeRedBg",
                    AlertSeverity.Warning => "BadgeAmberBg",
                    _ => "BadgeGreenBg"
                };
                var fgKey = a.Severity switch
                {
                    AlertSeverity.Critical => "BadgeRedText",
                    AlertSeverity.Warning => "BadgeAmberText",
                    _ => "BadgeGreenText"
                };

                Alerts.Add(new DiskAlertRowViewModel(
                    a,
                    a.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    a.Severity.ToString().ToUpperInvariant(),
                    a.IsAcknowledged ? "Acknowledged" : "Active",
                    DriveCardItemViewModel.LookupBrush(bgKey),
                    DriveCardItemViewModel.LookupBrush(fgKey)));
            }

            UnacknowledgedAlertsCount = unack;
            HasAlerts = Alerts.Count > 0;
        }
        catch
        {
        }
    }

    private async Task RefreshDiffAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDrive))
        {
            return;
        }

        var previous = _loadCts;
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try { previous?.Cancel(); } catch { }
        previous?.Dispose();
        var ct = cts.Token;

        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var report = await _stats.GetFolderGrowthAsync(
                SelectedDrive,
                minDeltaBytes: SelectedThreshold.Bytes,
                maxResults: 200,
                ct);
            ct.ThrowIfCancellationRequested();

            _currentReport = report;
            HasComparison = report.HasComparison;

            if (!report.HasComparison)
            {
                Rows.Clear();
                IsTableEmpty = true;
                LatestScanText = report.LatestScan is null
                    ? "No completed scans"
                    : FormatTimestamp(report.LatestScan.CompletedAt ?? report.LatestScan.StartedAt);
                PreviousScanText = "None yet";
                ComparisonWindowText = string.Empty;
                NetDeltaText = "—";
                NetDeltaPercentText = string.Empty;
                NetDeltaPositive = false;
                NetDeltaNegative = false;
                GrowingSummaryText = "—";
                GrowingBytesText = "—";
                ShrinkingSummaryText = "—";
                ShrinkingBytesText = "—";
                SnapshotCoverageNote = string.Empty;

                if (report.LatestScan is null)
                {
                    EmptyStateTitle = $"No Completed Scans for {report.DriveRoot.TrimEnd('\\')}";
                    EmptyStateMessage = "Run two scans of this drive to see which leaf folders grew or shrank between scans. Compact folder snapshots (≥ 10 MB) are kept across scans even after full file lists are pruned.";
                }
                else
                {
                    EmptyStateTitle = "Baseline Snapshot Saved — One More Scan Needed";
                    EmptyStateMessage = $"Your scan of {report.DriveRoot.TrimEnd('\\')} from {FormatTimestamp(report.LatestScan.CompletedAt ?? report.LatestScan.StartedAt)} is stored as the baseline. Run another scan later to compare Latest vs. Previous and pinpoint root-cause folder growth.";
                }

                NotifyTabLabels();
                return;
            }

            var latestTime = report.LatestScan!.CompletedAt ?? report.LatestScan.StartedAt;
            var prevTime = report.PreviousScan!.CompletedAt ?? report.PreviousScan.StartedAt;
            LatestScanText = FormatTimestamp(latestTime);
            PreviousScanText = FormatTimestamp(prevTime);
            ComparisonWindowText = FormatElapsedWindow(latestTime - prevTime);

            NetDeltaText = FormatSignedBytes(report.NetDeltaBytes);
            NetDeltaPercentText = report.NetDeltaPercent.HasValue
                ? $"{(report.NetDeltaPercent.Value >= 0 ? "+" : "")}{report.NetDeltaPercent.Value:0.0}%"
                : string.Empty;
            NetDeltaPositive = report.NetDeltaBytes > 0;
            NetDeltaNegative = report.NetDeltaBytes < 0;

            GrowingSummaryText = $"{report.GrowingFolders.Count:N0} root-cause {(report.GrowingFolders.Count == 1 ? "folder" : "folders")}";
            GrowingBytesText = report.TotalTrackedGrowthBytes > 0
                ? $"+{PathUtil.FormatBytes(report.TotalTrackedGrowthBytes)}"
                : "0 B";

            ShrinkingSummaryText = $"{report.ShrinkingFolders.Count:N0} root-cause {(report.ShrinkingFolders.Count == 1 ? "folder" : "folders")}";
            ShrinkingBytesText = report.TotalTrackedShrinkBytes < 0
                ? PathUtil.FormatBytes(report.TotalTrackedShrinkBytes)
                : "0 B";

            SnapshotCoverageNote =
                $"Comparing {report.SnapshotFolderCountLatest:N0} vs. {report.SnapshotFolderCountPrevious:N0} tracked folders (≥ 10 MB) · " +
                "Deduplicated root-cause leaf view (ancestors collapsed when descendants explain ≥ 80% of the change).";

            NotifyTabLabels();
            RebuildVisibleRows();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                ErrorMessage = ex.Message;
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

    [RelayCommand]
    private void SwitchTab(string? tab)
    {
        var showGrowing = !string.Equals(tab, "Shrinking", StringComparison.OrdinalIgnoreCase);
        ShowGrowingTab = showGrowing;
        ShowShrinkingTab = !showGrowing;
        RebuildVisibleRows();
    }

    [RelayCommand]
    private async Task ShowLiveTableAsync()
    {
        IsLiveTableView = true;
        IsLiveTreemapView = false;
        _lastRenderedChangeId = -1;
        IsLoading = true;
        try
        {
            await Task.Delay(16);
            await RefreshLiveAsync();
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task OpenExtensionInExplorerAsync(LiveExtensionRowViewModel? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(SelectedDrive))
        {
            return;
        }

        var ext = string.IsNullOrWhiteSpace(row.Model.Extension) ? "(none)" : row.Model.Extension;
        _navigation.NavigateTo(_largeFilesVm);
        await _largeFilesVm.OpenWithExtensionAsync(SelectedDrive, ext);
    }

    [RelayCommand]
    private void ShowLiveTreemap()
    {
        IsLiveTableView = false;
        IsLiveTreemapView = true;
        RebuildLiveGrowthTreemap();
    }

    [RelayCommand]
    private void SelectLiveTreemapTile(LiveGrowthTreemapTileViewModel? tile)
    {
        if (tile is null)
        {
            return;
        }

        foreach (var t in LiveGrowthTreemapItems)
        {
            t.IsSelected = ReferenceEquals(t, tile);
        }

        SelectedLiveTreemapTile = tile;
    }

    public void UpdateLiveTreemapSize(double width, double height)
    {
        if (width < 80 || height < 60)
        {
            return;
        }

        if (Math.Abs(width - _liveTreemapWidth) < 2 && Math.Abs(height - _liveTreemapHeight) < 2)
        {
            return;
        }

        _liveTreemapWidth = width;
        _liveTreemapHeight = height;
        if (IsLiveTreemapView)
        {
            RebuildLiveGrowthTreemap();
        }
    }

    private void RebuildLiveGrowthTreemap()
    {
        var prevDirPath = SelectedLiveTreemapTile?.DirectoryPath;

        LiveGrowthTreemapItems.Clear();
        SelectedLiveTreemapTile = null;
        if (TopGrowingFolders.Count == 0 || _liveTreemapWidth < 80 || _liveTreemapHeight < 60)
        {
            return;
        }

        var items = TopGrowingFolders.Select(f => f.Model).Take(24).ToList();
        var useBytes = items.Any(f => f.NetBytesAdded > 0);
        var weights = items.Select(f => (double)Math.Max(1L, useBytes ? Math.Max(0, f.NetBytesAdded) : f.EventCount)).ToList();
        var totalWeight = weights.Sum();
        var rects = SquarifiedTreemap.Layout(weights, new TreemapRect(0, 0, _liveTreemapWidth, _liveTreemapHeight));

        for (var i = 0; i < items.Count; i++)
        {
            var r = rects[i];
            if (r.Width < 4 || r.Height < 4)
            {
                continue;
            }

            var share = totalWeight > 0 ? weights[i] / totalWeight * 100.0 : 0;
            LiveGrowthTreemapItems.Add(new LiveGrowthTreemapTileViewModel(items[i])
            {
                X = Math.Floor(r.X + 1.5),
                Y = Math.Floor(r.Y + 1.5),
                Width = Math.Max(2, Math.Floor(r.Width - 3)),
                Height = Math.Max(2, Math.Floor(r.Height - 3)),
                DeltaDisplay = FormatSignedBytes(items[i].NetBytesAdded),
                ShareText = $"{Math.Round(share):0}% of live {(useBytes ? "growth" : "activity")}",
                ProcessName = InferWritingProcess(items[i].DirectoryPath)
            });
        }

        if (LiveGrowthTreemapItems.Count > 0)
        {
            var restored = !string.IsNullOrWhiteSpace(prevDirPath)
                ? LiveGrowthTreemapItems.FirstOrDefault(t =>
                    string.Equals(t.DirectoryPath, prevDirPath, StringComparison.OrdinalIgnoreCase))
                : null;
            SelectLiveTreemapTile(restored ?? LiveGrowthTreemapItems[0]);
        }
    }

    private static string? InferWritingProcess(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return null;
        }

        var p = directoryPath;
        if (p.Contains(@"\Microsoft VS Code", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\Code\", StringComparison.OrdinalIgnoreCase)) return "Code.exe";
        if (p.Contains(@"\Google\Chrome", StringComparison.OrdinalIgnoreCase)) return "chrome.exe";
        if (p.Contains(@"\Microsoft\Edge", StringComparison.OrdinalIgnoreCase)) return "msedge.exe";
        if (p.Contains(@"\Mozilla\Firefox", StringComparison.OrdinalIgnoreCase)) return "firefox.exe";
        if (p.Contains(@"\BraveSoftware\", StringComparison.OrdinalIgnoreCase)) return "brave.exe";
        if (p.Contains(@"\Docker\", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\.docker", StringComparison.OrdinalIgnoreCase)) return "Docker Desktop";
        if (p.Contains(@"\AppData\Local\wsl", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\Packages\CanonicalGroup", StringComparison.OrdinalIgnoreCase)) return "vmmemWSL";
        if (p.Contains(@"\npm-cache", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\pnpm", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\node_modules", StringComparison.OrdinalIgnoreCase)) return "node.exe";
        if (p.Contains(@"\.nuget\", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\NuGet\", StringComparison.OrdinalIgnoreCase)) return "dotnet.exe";
        if (p.Contains(@"\.cargo\", StringComparison.OrdinalIgnoreCase)) return "cargo.exe";
        if (p.Contains(@"\go-build", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\go\pkg\mod", StringComparison.OrdinalIgnoreCase)) return "go.exe";
        if (p.Contains(@"\.gradle\", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\Android\", StringComparison.OrdinalIgnoreCase)) return "gradle / studio64.exe";
        if (p.Contains(@"\JetBrains\", StringComparison.OrdinalIgnoreCase)) return "JetBrains IDE";
        if (p.Contains(@"\.ollama\", StringComparison.OrdinalIgnoreCase)) return "ollama.exe";
        if (p.Contains(@"\pip\", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\uv\", StringComparison.OrdinalIgnoreCase)) return "python.exe";
        if (p.Contains(@"\Microsoft Visual Studio", StringComparison.OrdinalIgnoreCase)) return "devenv.exe";
        if (p.Contains(@"\Windows\SoftwareDistribution", StringComparison.OrdinalIgnoreCase)) return "Windows Update";

        // Fall back to Windows Restart Manager on the most recently modified file in the folder
        // (catches live writers like python.exe, ffmpeg.exe, custom scripts writing to arbitrary folders).
        return TryGetLockingProcessName(p);
    }

    private static string? TryGetLockingProcessName(string directoryPath)
    {
        try
        {
            if (!System.IO.Directory.Exists(directoryPath))
            {
                return null;
            }

            string? newestFile = null;
            var newestWrite = DateTime.MinValue;
            var checkedCount = 0;
            foreach (var f in System.IO.Directory.EnumerateFiles(directoryPath))
            {
                if (++checkedCount > 24) break;
                try
                {
                    var wt = System.IO.File.GetLastWriteTimeUtc(f);
                    if (wt > newestWrite)
                    {
                        newestWrite = wt;
                        newestFile = f;
                    }
                }
                catch
                {
                }
            }

            if (newestFile is null)
            {
                return null;
            }

            var key = Guid.NewGuid().ToString("N");
            if (RmStartSession(out var handle, 0, key) != 0)
            {
                return null;
            }

            try
            {
                var resources = new[] { newestFile };
                if (RmRegisterResources(handle, (uint)resources.Length, resources, 0, null, 0, null) != 0)
                {
                    return null;
                }

                uint pnProcInfoNeeded = 0;
                uint pnProcInfo = 0;
                uint lpdwRebootReasons = 0;
                var res = RmGetList(handle, out pnProcInfoNeeded, ref pnProcInfo, null, ref lpdwRebootReasons);
                if (res == 234 && pnProcInfoNeeded > 0) // ERROR_MORE_DATA
                {
                    var procs = new RM_PROCESS_INFO[pnProcInfoNeeded];
                    pnProcInfo = pnProcInfoNeeded;
                    if (RmGetList(handle, out pnProcInfoNeeded, ref pnProcInfo, procs, ref lpdwRebootReasons) == 0 && pnProcInfo > 0)
                    {
                        try
                        {
                            var proc = System.Diagnostics.Process.GetProcessById(procs[0].Process.dwProcessId);
                            return proc.ProcessName + ".exe";
                        }
                        catch
                        {
                            return string.IsNullOrWhiteSpace(procs[0].strAppName) ? null : procs[0].strAppName;
                        }
                    }
                }
            }
            finally
            {
                RmEndSession(handle);
            }
        }
        catch
        {
        }

        return null;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strAppName;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 64)]
        public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames, uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [System.Runtime.InteropServices.In, System.Runtime.InteropServices.Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);

    [RelayCommand]
    private void ShowDiffTable()
    {
        IsDiffTableView = true;
        IsDiffTreemapView = false;
    }

    [RelayCommand]
    private void ShowDiffTreemap()
    {
        IsDiffTableView = false;
        IsDiffTreemapView = true;
        RebuildGrowthTreemap();
    }

    [RelayCommand]
    private void SelectGrowthTile(GrowthTreemapTileViewModel? tile)
    {
        if (tile is null)
        {
            return;
        }

        foreach (var t in GrowthTreemapItems)
        {
            t.IsSelected = ReferenceEquals(t, tile);
        }

        SelectedGrowthTile = tile;
    }

    public void UpdateGrowthTreemapSize(double width, double height)
    {
        if (width < 80 || height < 80)
        {
            return;
        }

        if (Math.Abs(width - _growthTreemapWidth) < 2 && Math.Abs(height - _growthTreemapHeight) < 2)
        {
            return;
        }

        _growthTreemapWidth = width;
        _growthTreemapHeight = height;
        if (IsDiffTreemapView)
        {
            RebuildGrowthTreemap();
        }
    }

    private void RebuildGrowthTreemap()
    {
        GrowthTreemapItems.Clear();
        SelectedGrowthTile = null;
        if (Rows.Count == 0 || _growthTreemapWidth < 80 || _growthTreemapHeight < 80)
        {
            return;
        }

        var top = Rows
            .OrderByDescending(r => Math.Abs(r.Item.DeltaBytes))
            .Take(36)
            .ToList();

        var weights = top.Select(r => (double)Math.Max(1L, Math.Abs(r.Item.DeltaBytes))).ToList();
        var totalWeight = weights.Sum();
        var rects = SquarifiedTreemap.Layout(weights, new TreemapRect(0, 0, _growthTreemapWidth, _growthTreemapHeight));

        for (var i = 0; i < top.Count; i++)
        {
            var r = rects[i];
            if (r.Width < 3 || r.Height < 3)
            {
                continue;
            }

            GrowthTreemapItems.Add(new GrowthTreemapTileViewModel(top[i])
            {
                X = r.X + 1.5,
                Y = r.Y + 1.5,
                Width = Math.Max(0, r.Width - 3),
                Height = Math.Max(0, r.Height - 3),
                SharePercent = totalWeight > 0 ? weights[i] / totalWeight * 100.0 : 0
            });
        }

        if (GrowthTreemapItems.Count > 0)
        {
            SelectGrowthTile(GrowthTreemapItems[0]);
        }
    }

    [RelayCommand]
    private async Task ScanSelectedDriveAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDrive))
        {
            return;
        }

        try
        {
            IsScanning = true;
            await _coordinator.StartScanAsync(SelectedDrive);
            _toasts.Show($"Scan started for {SelectedDrive.TrimEnd('\\')}. Growth Monitor will update automatically when it finishes.", ToastLevel.Info);
        }
        catch (Exception ex)
        {
            IsScanning = _coordinator.ActiveScans.Count > 0;
            _toasts.Show($"Unable to start scan: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private async Task InspectInAnalyzerAsync(GrowthRowViewModel? row)
    {
        if (row is null || !row.CanInspect || _currentReport?.LatestScan is null)
        {
            return;
        }

        var latest = _currentReport.LatestScan;
        if (!latest.HasDetails)
        {
            _toasts.Show("Detailed file entries are no longer stored for the latest scan.", ToastLevel.Warning);
            return;
        }

        var entryId = await _stats.FindEntryIdByPathAsync(latest.Id, row.FullPath);
        if (!entryId.HasValue)
        {
            _toasts.Show("Folder was not found in the latest scan's detailed tree.", ToastLevel.Warning);
            return;
        }

        await _analyzerVm.OpenAtEntryAsync(_currentReport.DriveRoot, entryId.Value);
        _navigation.NavigateTo(_analyzerVm);
    }

    [RelayCommand]
    private void OpenInExplorer(GrowthRowViewModel? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.FullPath))
        {
            return;
        }

        var target = Directory.Exists(row.FullPath)
            ? row.FullPath
            : Path.GetDirectoryName(row.FullPath);

        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
        {
            _toasts.Show("Folder no longer exists on disk.", ToastLevel.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not open Explorer: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private void CopyCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        try
        {
            Clipboard.SetText(command);
            _toasts.Show($"Copied: {command}", ToastLevel.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Copy failed: {ex.Message}", ToastLevel.Error);
        }
    }

    private void LoadThresholdSettings()
    {
        var s = _settingsService.Current;
        LowSpaceThresholdGb = s.LowSpaceThresholdGb;
        HighUsageThresholdPercent = s.HighUsageThresholdPercent;
        HourlyGrowthAlertGb = s.HourlyGrowthAlertGb;
        RapidDirectoryGrowthAlertMb = s.RapidDirectoryGrowthAlertMb;
        SnapshotIntervalMinutes = s.SnapshotIntervalMinutes;
        MonitoringRetentionDays = s.MonitoringRetentionDays;
        AutoStartMonitoring = s.AutoStartMonitoring;
    }

    private void ApplyMonitoringStatus(MonitoringStatusSnapshot status)
    {
        IsMonitoringRunning = status.State == MonitoringState.Running;
        IsMonitoringPaused = status.State == MonitoringState.Paused;
        IsMonitoringStopped = status.State == MonitoringState.Stopped;
        if (_liveUiTimer is not null)
        {
            if (IsMonitoringRunning) _liveUiTimer.Start();
            else _liveUiTimer.Stop();
        }
        MonitoringStateText = status.State.ToString().ToUpperInvariant();
        MonitoringEngineText = status.UsnJournalActive ? "USN Journal + Watcher" : "Watcher + Snapshots";
        EventsCapturedText = status.EventsCapturedSession.ToString("N0");
        UnacknowledgedAlertsCount = status.UnacknowledgedAlerts;

        if (!string.IsNullOrWhiteSpace(status.UsnLimitationNote))
        {
            MonitoringLimitationNote = status.UsnLimitationNote + " See Process Activity for per-process write attribution.";
        }
    }

    private void OnMonitoringStatusChanged(object? sender, MonitoringStatusSnapshot status)
    {
        _dispatcher.Post(() => ApplyMonitoringStatus(status));
    }

    private void OnMonitoringChangesPersisted(object? sender, int count)
    {
        // Live updates are driven smoothly by the 3-second _liveUiTimer without overlapping refreshes.
    }

    private void OnMonitoringAlertRaised(object? sender, DiskAlertRecord alert)
    {
        _dispatcher.Post(() => _ = RefreshAlertsAsync());
    }

    private void RebuildVisibleRows()
    {
        Rows.Clear();
        if (_currentReport is null || !_currentReport.HasComparison)
        {
            IsTableEmpty = true;
            return;
        }

        var source = ShowGrowingTab ? _currentReport.GrowingFolders : _currentReport.ShrinkingFolders;
        var canInspectLatest = _currentReport.LatestScan?.HasDetails == true;

        foreach (var item in source)
        {
            var prevDisplay = item.IsNew ? "—" : PathUtil.FormatBytes(item.PreviousBytes);
            var currDisplay = item.IsRemoved ? "—" : PathUtil.FormatBytes(item.CurrentBytes);
            var deltaDisplay = FormatSignedBytes(item.DeltaBytes);

            string percentDisplay;
            string statusTag;
            if (item.IsNew)
            {
                percentDisplay = "NEW";
                statusTag = "NEW";
            }
            else if (item.IsRemoved)
            {
                percentDisplay = "-100%";
                statusTag = "REMOVED";
            }
            else if (item.DeltaPercent.HasValue)
            {
                var sign = item.DeltaPercent.Value >= 0 ? "+" : "";
                percentDisplay = $"{sign}{item.DeltaPercent.Value:0.0}%";
                statusTag = string.Empty;
            }
            else
            {
                percentDisplay = "NEW";
                statusTag = "NEW";
            }

            var recText = item.Artifact is null
                ? string.Empty
                : item.Artifact.IsStaleBuild
                    ? $"STALE ({item.Artifact.DaysSinceModified}d) · {item.Artifact.BadgeLabel}"
                    : $"{item.Artifact.Ecosystem} · {item.Artifact.BadgeLabel}";

            var cmd = item.Artifact?.SuggestedCommand ?? string.Empty;

            Rows.Add(new GrowthRowViewModel(
                item,
                prevDisplay,
                currDisplay,
                deltaDisplay,
                percentDisplay,
                statusTag,
                recText,
                cmd,
                !string.IsNullOrWhiteSpace(cmd),
                item.DeltaBytes > 0,
                item.IsNew || item.IsRemoved,
                canInspectLatest && !item.IsRemoved));
        }

        IsTableEmpty = Rows.Count == 0;
        if (IsTableEmpty)
        {
            TableEmptyMessage = ShowGrowingTab
                ? $"No root-cause folders grew by {SelectedThreshold.Label} between these two scans."
                : $"No root-cause folders shrank by {SelectedThreshold.Label} between these two scans.";
        }
        else
        {
            TableEmptyMessage = string.Empty;
        }

        if (IsDiffTreemapView)
        {
            RebuildGrowthTreemap();
        }
    }

    private void NotifyTabLabels()
    {
        OnPropertyChanged(nameof(GrowingTabLabel));
        OnPropertyChanged(nameof(ShrinkingTabLabel));
    }

    private void OnScanProgressChanged(object? sender, ScanProgress progress)
    {
        _dispatcher.Post(() => IsScanning = _coordinator.ActiveScans.Count > 0);
    }

    private void OnScanFinished(object? sender, ScanSessionInfo info)
    {
        _dispatcher.Post(() =>
        {
            IsScanning = _coordinator.ActiveScans.Count > 0;
            if (!string.IsNullOrWhiteSpace(SelectedDrive) &&
                info.DriveLetter.Equals(SelectedDrive, StringComparison.OrdinalIgnoreCase))
            {
                _ = RefreshDiffAsync();
            }
        });
    }

    private static string FormatSignedBytes(long bytes)
    {
        if (bytes > 0)
        {
            return "+" + PathUtil.FormatBytes(bytes);
        }

        return PathUtil.FormatBytes(bytes);
    }

    private static string FormatTimestamp(DateTimeOffset dto) =>
        dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static string FormatElapsedWindow(TimeSpan span)
    {
        if (span.TotalSeconds < 60)
        {
            return $"{Math.Max(1, (int)span.TotalSeconds)}s apart";
        }

        if (span.TotalMinutes < 60)
        {
            return $"{(int)span.TotalMinutes}m apart";
        }

        if (span.TotalHours < 24)
        {
            var h = (int)span.TotalHours;
            var m = span.Minutes;
            return m > 0 ? $"{h}h {m}m apart" : $"{h}h apart";
        }

        var d = (int)span.TotalDays;
        var remH = span.Hours;
        return remH > 0 ? $"{d}d {remH}h apart" : $"{d}d apart";
    }
}
