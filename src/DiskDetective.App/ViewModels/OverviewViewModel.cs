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
using DiskDetective.Core.Classification;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed partial class DriveCardItemViewModel : ObservableObject
{
    public DriveSnapshot Snapshot { get; }
    public string RootPath => Snapshot.RootPath;
    public string DriveLetterChar => Snapshot.RootPath.Length > 0 ? Snapshot.RootPath[..1] : "D";
    public string AutomationId => $"DriveTab_{DriveLetterChar}";
    public string Title => string.IsNullOrWhiteSpace(Snapshot.VolumeLabel)
        ? $"{DriveLetterChar}: Local Disk"
        : $"{DriveLetterChar}: {Snapshot.VolumeLabel}";
    public string SpaceLine => Snapshot.IsReady
        ? $"{FormatGb(Snapshot.UsedBytes)} / {FormatGb(Snapshot.TotalBytes)} · {FormatMedia(Snapshot.MediaType)}"
        : "Drive not ready";
    public string FreeLine => Snapshot.IsReady ? $"{FormatGb(Snapshot.FreeBytes)} free" : "—";
    public double UsedPercent => Snapshot.UsedPercent;
    public DriveHealth Health => Snapshot.Health;
    public bool IsReady => Snapshot.IsReady;

    public string PillText { get; }
    public string PillTooltip { get; }
    public string LastScanLine { get; }
    public Brush PillBg => LookupBrush(Health switch
    {
        DriveHealth.Critical => "BadgeRedBg",
        DriveHealth.Low => "BadgeAmberBg",
        _ => "BadgeGreenBg"
    });
    public Brush PillFg => LookupBrush(Health switch
    {
        DriveHealth.Critical => "BadgeRedText",
        DriveHealth.Low => "BadgeAmberText",
        _ => "BadgeGreenText"
    });

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private long? _activeScanId;

    public DriveCardItemViewModel(DriveSnapshot snapshot, ScanSessionInfo? latestCompletedScan)
    {
        Snapshot = snapshot;

        var pctText = snapshot.IsReady ? $"{snapshot.UsedPercent:0}%" : "—";

        if (snapshot.IsReady && latestCompletedScan is { DriveTotalBytes: > 0, DriveFreeBytes: not null })
        {
            var prevUsed = Math.Max(0, latestCompletedScan.DriveTotalBytes.Value - latestCompletedScan.DriveFreeBytes.Value);
            var deltaBytes = snapshot.UsedBytes - prevUsed;
            var deltaGb = deltaBytes / (1024.0 * 1024.0 * 1024.0);
            var completed = (latestCompletedScan.CompletedAt ?? latestCompletedScan.StartedAt).ToLocalTime();

            if (deltaGb >= 0.05)
            {
                PillText = $"{pctText} · +{deltaGb:0.0} GB used";
            }
            else if (deltaGb <= -0.05)
            {
                PillText = $"{pctText} · {Math.Abs(deltaGb):0.0} GB freed";
            }
            else
            {
                PillText = pctText;
            }

            LastScanLine = $"Last scanned {completed:MMM dd, HH:mm}";
            PillTooltip = $"Change in used space since last completed scan ({completed:yyyy-MM-dd HH:mm})";
        }
        else
        {
            PillText = pctText;
            PillTooltip = "No completed scan yet to compare space change.";
            LastScanLine = "Not scanned yet";
        }
    }

    public void RefreshThemeBrushes()
    {
        OnPropertyChanged(nameof(PillBg));
        OnPropertyChanged(nameof(PillFg));
    }

    private static string FormatGb(long bytes)
    {
        var gb = bytes / (1024.0 * 1024.0 * 1024.0);
        return gb >= 1000 ? $"{gb:0} GB" : $"{gb:0.0} GB";
    }

    private static string FormatMedia(DriveMediaType media) => media switch
    {
        DriveMediaType.Ssd => "SSD",
        DriveMediaType.Hdd => "HDD",
        DriveMediaType.Removable => "USB",
        DriveMediaType.Network => "NET",
        DriveMediaType.Optical => "OPT",
        _ => "DISK"
    };

    internal static Brush LookupBrush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;
}

public enum TreemapItemKind
{
    GroupHeader,
    Tile
}

internal sealed record OverviewTreemapTileModel(
    string Name,
    string FullPath,
    long EntryId,
    long? ParentEntryId,
    bool IsDirectory,
    long LogicalBytes,
    long AllocatedBytes,
    long FileCount,
    StorageCategory Category,
    ArtifactOrigin ArtifactOrigin,
    string BadgeLabel,
    string RegenerationHint,
    string SuggestedCommand,
    bool IsStaleBuild,
    int? DaysSinceModified,
    IReadOnlyList<OverviewTreemapTileModel>? RolledUpItems = null);

public sealed class OverviewOtherRowViewModel
{
    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public long EntryId { get; init; }
    public long? ParentEntryId { get; init; }
    public bool IsDirectory { get; init; }
    public bool CanInspect => EntryId > 0;
    public long AllocatedBytes { get; init; }
    public long LogicalBytes { get; init; }
    public long FileCount { get; init; }
    public string SizeText => PathUtil.FormatBytes(AllocatedBytes);
    public string ShareText { get; init; } = string.Empty;
    public string TypeLabel => IsDirectory ? "Folder" : "File";
    public string CategoryLabel { get; init; } = string.Empty;
}

public sealed partial class TreemapItemViewModel : ObservableObject
{
    public TreemapItemKind Kind { get; init; }
    public bool IsGroupHeader => Kind == TreemapItemKind.GroupHeader;
    public bool IsTile => Kind == TreemapItemKind.Tile;

    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }

    public string Name { get; init; } = string.Empty;
    public string HeaderRightText { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string CaptionText { get; init; } = string.Empty;
    public string BadgeLabel { get; init; } = string.Empty;
    public string RegenerationHint { get; init; } = string.Empty;
    public bool HasRegenerationHint => !string.IsNullOrWhiteSpace(RegenerationHint);
    public string SuggestedCommand { get; init; } = string.Empty;
    public bool HasSuggestedCommand => !string.IsNullOrWhiteSpace(SuggestedCommand);
    public bool IsStaleBuild { get; init; }
    public int? DaysSinceModified { get; init; }
    public string FullPath { get; init; } = string.Empty;
    public string TooltipText { get; init; } = string.Empty;
    public long LogicalBytes { get; init; }
    public long AllocatedBytes { get; init; }
    public long FileCount { get; init; }
    public double PercentOfUsed { get; init; }

    public long EntryId { get; init; }
    public long? ParentEntryId { get; init; }
    public bool IsDirectory { get; init; }
    internal IReadOnlyList<OverviewTreemapTileModel>? RolledUpItems { get; init; }
    public bool IsOtherRollup => RolledUpItems is { Count: > 0 };
    public int RolledUpCount => RolledUpItems?.Count ?? 0;
    public string InspectButtonText => IsOtherRollup ? $"Zoom into Other ({RolledUpCount})" : "Inspect Folder";
    public bool CanInspect => EntryId > 0 || IsOtherRollup;
    public StorageCategory Category { get; init; }
    public ArtifactOrigin ArtifactOrigin { get; init; }

    public string FillKey { get; init; } = "TileOtherFill";
    public string BorderKey { get; init; } = "TileOtherBorder";
    public string TextKey { get; init; } = "TileOtherText";

    public Brush FillBrush => DriveCardItemViewModel.LookupBrush(FillKey);
    public Brush BorderBrush => IsSelected
        ? DriveCardItemViewModel.LookupBrush("TileSelectedBorder")
        : DriveCardItemViewModel.LookupBrush(BorderKey);
    public Brush TextBrush => DriveCardItemViewModel.LookupBrush(TextKey);
    public Thickness BorderThickness => IsSelected ? new Thickness(2) : new Thickness(1);

    public Thickness TilePadding => Width >= 80 && Height >= 50
        ? new Thickness(7, 5, 7, 5)
        : new Thickness(3, 2, 3, 2);

    public bool ShowLabels => Width >= 64 && Height >= 44;
    public bool ShowHeaderRight => Width >= 125;
    public bool ShowCaption => Width >= 140 && Height >= 96;
    public double SizeFontSize
    {
        get
        {
            var len = Math.Max(4, SizeText.Length);
            var maxByWidth = Math.Max(8.5, (Width - 16) / (len * 0.68));
            var maxByHeight = Math.Max(8.5, (Height - 24) / 2.2);
            return Math.Clamp(Math.Min(maxByWidth, maxByHeight), 9.0, 30.0);
        }
    }
    public double NameFontSize => Width >= 160 && Height >= 100 ? 12.5 : 10.5;

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(BorderBrush));
        OnPropertyChanged(nameof(BorderThickness));
    }
}

public sealed record AlertItemViewModel(
    string Key,
    string Icon,
    string ColorKey,
    string Message,
    string TimeText,
    long? PersistedAlertId = null,
    string? ActionLabel = null,
    string? ActionTarget = null,
    string? DriveRoot = null)
{
    public Brush IconBrush => DriveCardItemViewModel.LookupBrush(ColorKey);
    public bool HasAction => !string.IsNullOrWhiteSpace(ActionLabel);
}

public sealed partial class OverviewViewModel : ObservableObject
{
    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IScanCoordinator _coordinator;
    private readonly IStorageStatisticsService _stats;
    private readonly IFileClassificationService _classification;
    private readonly IScanRepository _scanRepository;
    private readonly IDiskMonitoringService _monitoring;
    private readonly StorageCategoryResolver _categoryResolver;
    private readonly IThemeService _themeService;
    private readonly ISettingsService _settingsService;
    private readonly INavigationService _navigation;
    private readonly DiskAnalyzerViewModel _analyzerVm;
    private readonly ClassificationViewModel _classificationVm;
    private readonly GrowthMonitorViewModel _growthMonitorVm;
    private readonly AlertsViewModel _alertsVm;
    private readonly ScanHistoryViewModel _scanHistoryVm;
    private readonly HashSet<string> _dismissedAlertKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;

    private readonly Dictionary<long, string> _scanRootById = new();
    private List<TreemapGroupModel> _allStorageGroups = new();
    private List<TreemapGroupModel> _devOnlyGroups = new();
    private readonly Stack<(string Title, List<OverviewTreemapTileModel> Models, TreemapGroupModel Group)> _otherZoomStack = new();
    private List<OverviewTreemapTileModel> _zoomedOtherModels = new();
    private TreemapGroupModel? _zoomedOtherGroup;
    private IReadOnlyList<RebuildableArtifactMatch> _cachedArtifacts = [];
    private ClassificationSummary? _cachedSummary;
    private CancellationTokenSource? _driveSwitchCts;
    private double _treemapWidth = 900;
    private double _treemapHeight = 330;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _loadingMessage = "Loading storage map...";

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private DriveCardItemViewModel? _selectedDrive;

    [ObservableProperty]
    private ScanSessionInfo? _selectedScan;

    [ObservableProperty]
    private bool _hasScanData;

    [ObservableProperty]
    private bool _isDevPriorityOnly = true;

    [ObservableProperty]
    private bool _isZoomedIntoOther;

    [ObservableProperty]
    private string _otherZoomBreadcrumbTitle = string.Empty;

    [ObservableProperty]
    private bool _isOtherTreemapView = true;

    [ObservableProperty]
    private bool _isOtherTableView;

    [ObservableProperty]
    private string _otherSearchText = string.Empty;

    public bool ShowTreemapCanvas => HasScanData && (!IsZoomedIntoOther || IsOtherTreemapView);
    public bool ShowOtherTable => HasScanData && IsZoomedIntoOther && IsOtherTableView;

    [ObservableProperty]
    private ScanProgress? _activeProgress;

    [ObservableProperty]
    private bool _hasActiveProgress;

    [ObservableProperty]
    private string _scanButtonText = "Scan Drive";

    [ObservableProperty]
    private string _mapTitle = "Storage Map";

    [ObservableProperty]
    private string _mapSubtitle = string.Empty;

    [ObservableProperty]
    private TreemapItemViewModel? _selectedTile;

    [ObservableProperty]
    private string _devSpaceTotalText = "—";

    [ObservableProperty]
    private string _devSpaceUnitText = "not yet scanned";

    [ObservableProperty]
    private string _devSpaceSubtitle = "Scan a drive to detect caches, node_modules, build outputs, and virtual disks.";

    [ObservableProperty]
    private bool _hasDevArtifacts;

    [ObservableProperty]
    private int _alertCount;

    [ObservableProperty]
    private bool _hasAlerts;

    public ObservableCollection<DriveCardItemViewModel> Drives { get; } = new();
    public ObservableCollection<TreemapItemViewModel> TreemapItems { get; } = new();
    public ObservableCollection<OverviewOtherRowViewModel> ZoomedOtherRows { get; } = new();
    public ObservableCollection<AlertItemViewModel> Alerts { get; } = new();

    public OverviewViewModel(
        IDriveDiscoveryService driveDiscovery,
        IScanCoordinator coordinator,
        IStorageStatisticsService stats,
        IFileClassificationService classification,
        IScanRepository scanRepository,
        IDiskMonitoringService monitoring,
        StorageCategoryResolver categoryResolver,
        IThemeService themeService,
        ISettingsService settingsService,
        INavigationService navigation,
        DiskAnalyzerViewModel analyzerVm,
        ClassificationViewModel classificationVm,
        GrowthMonitorViewModel growthMonitorVm,
        AlertsViewModel alertsVm,
        ScanHistoryViewModel scanHistoryVm,
        IUiDispatcher dispatcher,
        IDialogService dialogs,
        IToastService toasts)
    {
        _driveDiscovery = driveDiscovery;
        _coordinator = coordinator;
        _stats = stats;
        _classification = classification;
        _scanRepository = scanRepository;
        _monitoring = monitoring;
        _categoryResolver = categoryResolver;
        _themeService = themeService;
        _settingsService = settingsService;
        _navigation = navigation;
        _analyzerVm = analyzerVm;
        _classificationVm = classificationVm;
        _growthMonitorVm = growthMonitorVm;
        _alertsVm = alertsVm;
        _scanHistoryVm = scanHistoryVm;
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _toasts = toasts;

        _coordinator.ProgressChanged += OnProgressChanged;
        _coordinator.ScanFinished += OnScanFinished;
        _themeService.ThemeChanged += OnThemeChanged;
    }

    partial void OnIsDevPriorityOnlyChanged(bool value)
    {
        ClearOtherZoomState();
        UpdateMapSubtitle();
        RebuildTreemapLayout();
    }

    partial void OnHasScanDataChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTreemapCanvas));
        OnPropertyChanged(nameof(ShowOtherTable));
    }

    partial void OnIsZoomedIntoOtherChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTreemapCanvas));
        OnPropertyChanged(nameof(ShowOtherTable));
    }

    partial void OnIsOtherTreemapViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTreemapCanvas));
        OnPropertyChanged(nameof(ShowOtherTable));
    }

    partial void OnIsOtherTableViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTreemapCanvas));
        OnPropertyChanged(nameof(ShowOtherTable));
    }

    partial void OnOtherSearchTextChanged(string value)
    {
        if (IsZoomedIntoOther)
        {
            RefreshZoomedOtherRows();
        }
    }

    public void UpdateTreemapSize(double width, double height)
    {
        if (width < 80 || height < 80)
        {
            return;
        }

        if (Math.Abs(width - _treemapWidth) < 2 && Math.Abs(height - _treemapHeight) < 2)
        {
            return;
        }

        _treemapWidth = width;
        _treemapHeight = height;
        RebuildTreemapLayout();
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        var cts = ReplaceDriveSwitchCts();
        var ct = cts.Token;
        IsLoading = true;
        LoadingMessage = "Loading drives...";
        ErrorMessage = null;
        try
        {
            var previousRoot = SelectedDrive?.RootPath;
            var drives = await _driveDiscovery.GetDrivesAsync(ct);
            ct.ThrowIfCancellationRequested();
            var activeScans = _coordinator.ActiveScans;

            var latestScans = new Dictionary<string, ScanSessionInfo?>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in drives)
            {
                var recent = d.IsReady ? await _stats.GetRecentCompletedScansAsync(d.RootPath, 1, ct) : [];
                latestScans[d.RootPath] = recent.Count > 0 ? recent[0] : null;
            }
            ct.ThrowIfCancellationRequested();

            Drives.Clear();
            foreach (var d in drives)
            {
                latestScans.TryGetValue(d.RootPath, out var latest);
                var card = new DriveCardItemViewModel(d, latest);
                var match = _scanRootById.FirstOrDefault(kvp => kvp.Value.Equals(d.RootPath, StringComparison.OrdinalIgnoreCase));
                if (match.Key != 0)
                {
                    var prog = activeScans.FirstOrDefault(p => p.ScanId == match.Key);
                    if (prog is not null)
                    {
                        card.ActiveScanId = prog.ScanId;
                        card.IsScanning = true;
                        card.IsPaused = prog.Status == ScanStatus.Paused;
                    }
                }

                Drives.Add(card);
            }

            SelectedDrive = Drives.FirstOrDefault(c => c.RootPath.Equals(previousRoot, StringComparison.OrdinalIgnoreCase))
                            ?? Drives.FirstOrDefault(c => c.IsReady)
                            ?? Drives.FirstOrDefault();

            foreach (var card in Drives)
            {
                card.IsSelected = ReferenceEquals(card, SelectedDrive);
            }

            UpdateHeaderTexts();
            UpdateActiveProgressForSelected();
            LoadingMessage = SelectedDrive is null ? "Loading..." : $"Loading {SelectedDrive.DriveLetterChar}: storage map...";
            await LoadSelectedDriveTreemapAsync(ct);
            ct.ThrowIfCancellationRequested();
            BuildAlerts(drives, latestScans);
            await PrependMonitoringAlertsAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_driveSwitchCts, cts))
            {
                ErrorMessage = $"Failed to load drives: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_driveSwitchCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private void RunQuickDevScan()
    {
        var dlg = new Views.QuickDevScanWindow(SelectedDrive?.RootPath)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        dlg.ShowDialog();
    }

    [RelayCommand]
    private void SetAllStorageMode() => IsDevPriorityOnly = false;

    [RelayCommand]
    private void SetDevPriorityMode() => IsDevPriorityOnly = true;

    [RelayCommand]
    private async Task OpenCleanupRecommendationsAsync()
    {
        if (SelectedDrive is not null)
        {
            await _classificationVm.OpenForDriveAsync(SelectedDrive.RootPath);
        }
        else
        {
            await _classificationVm.LoadDrivesAsync();
        }

        _navigation.NavigateTo(_classificationVm);
    }

    [RelayCommand]
    private async Task OpenGrowthAlertsAsync()
    {
        _navigation.NavigateTo(_alertsVm);
        await _alertsVm.LoadAsync();
    }

    [RelayCommand]
    private async Task DismissAlertAsync(AlertItemViewModel? alert)
    {
        if (alert is null)
        {
            return;
        }

        _dismissedAlertKeys.Add(alert.Key);
        if (alert.PersistedAlertId.HasValue)
        {
            try
            {
                await _monitoring.AcknowledgeAlertAsync(alert.PersistedAlertId.Value);
            }
            catch
            {
            }
        }

        Alerts.Remove(alert);
        AlertCount = Alerts.Count;
        HasAlerts = Alerts.Count > 0;
    }

    [RelayCommand]
    private async Task DismissAllAlertsAsync()
    {
        foreach (var a in Alerts)
        {
            _dismissedAlertKeys.Add(a.Key);
        }

        try
        {
            await _monitoring.AcknowledgeAllAlertsAsync();
        }
        catch
        {
        }

        Alerts.Clear();
        AlertCount = 0;
        HasAlerts = false;
    }

    [RelayCommand]
    private async Task ExecuteAlertActionAsync(AlertItemViewModel? alert)
    {
        if (alert is null || string.IsNullOrWhiteSpace(alert.ActionTarget))
        {
            return;
        }

        switch (alert.ActionTarget)
        {
            case "Cleanup":
                if (!string.IsNullOrWhiteSpace(alert.DriveRoot))
                {
                    await _classificationVm.OpenForDriveAsync(alert.DriveRoot);
                }
                else
                {
                    await _classificationVm.LoadDrivesAsync();
                }

                _navigation.NavigateTo(_classificationVm);
                break;

            case "ScanHistory":
                await _scanHistoryVm.LoadSessionsAsync();
                _navigation.NavigateTo(_scanHistoryVm);
                break;

            case "GrowthAlerts":
                await OpenGrowthAlertsAsync();
                break;

            case "GrowthMonitor":
                if (!_growthMonitorVm.HasDrives)
                {
                    await _growthMonitorVm.LoadDrivesAsync();
                }

                _navigation.NavigateTo(_growthMonitorVm);
                break;
        }
    }

    [RelayCommand]
    private async Task SelectDriveAsync(DriveCardItemViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        var cts = ReplaceDriveSwitchCts();
        var ct = cts.Token;
        IsLoading = true;
        LoadingMessage = $"Loading {card.DriveLetterChar}: storage map...";
        ErrorMessage = null;

        SelectedDrive = card;
        foreach (var d in Drives)
        {
            d.IsSelected = ReferenceEquals(d, card);
        }

        UpdateHeaderTexts();
        UpdateActiveProgressForSelected();
        try
        {
            await LoadSelectedDriveTreemapAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_driveSwitchCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private CancellationTokenSource ReplaceDriveSwitchCts()
    {
        var previous = _driveSwitchCts;
        var next = new CancellationTokenSource();
        _driveSwitchCts = next;
        try { previous?.Cancel(); } catch { }
        previous?.Dispose();
        return next;
    }

    [RelayCommand]
    private async Task RefreshOverviewAsync()
    {
        IsLoading = true;
        try
        {
            var pruned = 0;
            if (SelectedScan is not null)
            {
                var tilePaths = TreemapItems.Where(t => t.IsTile && !string.IsNullOrWhiteSpace(t.FullPath)).Select(t => t.FullPath).ToList();
                pruned = await _scanRepository.ReconcileMissingEntriesAsync(SelectedScan.Id, tilePaths);
            }

            await LoadAsync();
            _toasts.Show(
                pruned > 0 ? $"Refreshed — removed {pruned} deleted item(s)." : "Refreshed drive capacity and storage map.",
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
    private async Task ToggleThemeAsync()
    {
        var next = _themeService.CurrentTheme.Equals("Dark", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        _themeService.ApplyTheme(next);
        var s = _settingsService.Current;
        s.Theme = next;
        await _settingsService.SaveAsync(s);
    }

    [RelayCommand]
    private async Task StartScanSelectedAsync()
    {
        if (SelectedDrive is null || !SelectedDrive.IsReady)
        {
            return;
        }

        await StartScanAsync(SelectedDrive);
    }

    [RelayCommand]
    private async Task StartScanAsync(DriveCardItemViewModel? card)
    {
        if (card is null || !card.IsReady)
        {
            return;
        }

        try
        {
            await SelectDriveAsync(card);
            var session = await _coordinator.StartScanAsync(card.RootPath);
            _scanRootById[session.Id] = card.RootPath;
            card.ActiveScanId = session.Id;
            card.IsScanning = true;
            card.IsPaused = false;
            OnPropertyChanged(nameof(SelectedDrive));
            _toasts.Show($"Started scanning {card.RootPath}", ToastLevel.Info);
        }
        catch (Exception ex)
        {
            _toasts.Show(ex.Message, ToastLevel.Error);
        }
    }

    [RelayCommand]
    private void TogglePauseSelected()
    {
        if (SelectedDrive?.ActiveScanId is not { } scanId)
        {
            return;
        }

        if (SelectedDrive.IsPaused)
        {
            _coordinator.Resume(scanId);
            SelectedDrive.IsPaused = false;
        }
        else
        {
            _coordinator.Pause(scanId);
            SelectedDrive.IsPaused = true;
        }
    }

    [RelayCommand]
    private void CancelSelected()
    {
        if (SelectedDrive?.ActiveScanId is not { } scanId)
        {
            return;
        }

        if (!_dialogs.Confirm("Cancel Scan", $"Cancel the running scan on {SelectedDrive.RootPath}? Partial results will be discarded.", isWarning: true))
        {
            return;
        }

        _coordinator.Cancel(scanId);
    }

    [RelayCommand]
    private void SelectTile(TreemapItemViewModel? tile)
    {
        if (tile is null || !tile.IsTile)
        {
            return;
        }

        foreach (var item in TreemapItems)
        {
            if (item.IsTile)
            {
                item.IsSelected = ReferenceEquals(item, tile);
            }
        }

        SelectedTile = tile;
    }

    [RelayCommand]
    private async Task InspectTileAsync(TreemapItemViewModel? tile)
    {
        var target = tile ?? SelectedTile;
        if (target is null || SelectedDrive is null || !target.CanInspect)
        {
            return;
        }

        if (target.IsOtherRollup)
        {
            ZoomIntoOther(target);
            return;
        }

        var entryIdToOpen = target.IsDirectory ? target.EntryId : (target.ParentEntryId ?? target.EntryId);
        await _analyzerVm.OpenAtEntryAsync(SelectedDrive.RootPath, entryIdToOpen);
        _navigation.NavigateTo(_analyzerVm);
    }

    [RelayCommand]
    private void ZoomIntoOther(TreemapItemViewModel? tile)
    {
        var target = tile ?? SelectedTile;
        if (target?.RolledUpItems is not { Count: > 0 } rolledUp)
        {
            return;
        }

        if (IsZoomedIntoOther && _zoomedOtherGroup is not null && _zoomedOtherModels.Count > 0)
        {
            _otherZoomStack.Push((OtherZoomBreadcrumbTitle, _zoomedOtherModels, _zoomedOtherGroup));
        }

        _zoomedOtherModels = rolledUp.OrderByDescending(x => x.AllocatedBytes).ToList();
        var totalBytes = _zoomedOtherModels.Sum(x => x.AllocatedBytes);

        // Build zoomed treemap group (top 24 items + remaining roll-up if more exist)
        var shownTiles = _zoomedOtherModels.Take(24).ToList();
        if (_zoomedOtherModels.Count > 24)
        {
            var remaining = _zoomedOtherModels.Skip(24).ToList();
            var remBytes = remaining.Sum(x => x.AllocatedBytes);
            if (remBytes > 0)
            {
                shownTiles.Add(new OverviewTreemapTileModel(
                    $"Remaining ({remaining.Count} items)",
                    remaining[0].FullPath,
                    remaining[0].EntryId,
                    remaining[0].ParentEntryId,
                    IsDirectory: true,
                    remBytes,
                    remBytes,
                    remaining.Sum(x => x.FileCount),
                    target.Category,
                    ArtifactOrigin.None,
                    "OTHER",
                    $"Double-click to drill deeper into all {remaining.Count} smaller items, or switch to Table view.",
                    string.Empty,
                    false,
                    null,
                    remaining));
            }
        }

        _zoomedOtherGroup = new TreemapGroupModel(
            $"{target.Name} ({_zoomedOtherModels.Count:N0} items)",
            Math.Max(1L, totalBytes),
            target.FullPath,
            target.EntryId,
            target.Category,
            shownTiles);

        var depthPrefix = _otherZoomStack.Count > 0 ? $"Level {_otherZoomStack.Count + 1} · " : string.Empty;
        OtherZoomBreadcrumbTitle = $"{depthPrefix}{target.Name} · {_zoomedOtherModels.Count:N0} items · {PathUtil.FormatBytes(totalBytes)}";
        OtherSearchText = string.Empty;
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        IsZoomedIntoOther = true;
        RefreshZoomedOtherRows();
        RebuildTreemapLayout();
    }

    [RelayCommand]
    private void ExitOtherZoom()
    {
        if (_otherZoomStack.Count > 0)
        {
            var (prevTitle, prevModels, prevGroup) = _otherZoomStack.Pop();
            OtherZoomBreadcrumbTitle = prevTitle;
            _zoomedOtherModels = prevModels;
            _zoomedOtherGroup = prevGroup;
            OtherSearchText = string.Empty;
            RefreshZoomedOtherRows();
            RebuildTreemapLayout();
            return;
        }

        ClearOtherZoomState();
        RebuildTreemapLayout();
    }

    [RelayCommand]
    private void ShowOtherTreemapView()
    {
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        RebuildTreemapLayout();
    }

    [RelayCommand]
    private void ShowOtherTableView()
    {
        IsOtherTreemapView = false;
        IsOtherTableView = true;
        RefreshZoomedOtherRows();
    }

    [RelayCommand]
    private async Task InspectOtherRowAsync(OverviewOtherRowViewModel? row)
    {
        if (row is null || SelectedDrive is null || !row.CanInspect)
        {
            return;
        }

        var entryIdToOpen = row.IsDirectory ? row.EntryId : (row.ParentEntryId ?? row.EntryId);
        await _analyzerVm.OpenAtEntryAsync(SelectedDrive.RootPath, entryIdToOpen);
        _navigation.NavigateTo(_analyzerVm);
    }

    [RelayCommand]
    private void OpenOtherRowInExplorer(OverviewOtherRowViewModel? row)
    {
        if (row is not null && !string.IsNullOrWhiteSpace(row.FullPath))
        {
            ExplorerLauncher.RevealInExplorer(row.FullPath);
        }
    }

    private void ClearOtherZoomState()
    {
        _otherZoomStack.Clear();
        _zoomedOtherModels = new();
        _zoomedOtherGroup = null;
        ZoomedOtherRows.Clear();
        OtherSearchText = string.Empty;
        OtherZoomBreadcrumbTitle = string.Empty;
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        IsZoomedIntoOther = false;
    }

    private void RefreshZoomedOtherRows()
    {
        ZoomedOtherRows.Clear();
        if (_zoomedOtherModels.Count == 0)
        {
            return;
        }

        var total = Math.Max(1L, _zoomedOtherModels.Sum(x => x.AllocatedBytes));
        var term = OtherSearchText?.Trim();
        IEnumerable<OverviewTreemapTileModel> source = _zoomedOtherModels;
        if (!string.IsNullOrWhiteSpace(term))
        {
            source = source.Where(x =>
                x.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                x.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var m in source)
        {
            var pct = (double)m.AllocatedBytes / total * 100.0;
            ZoomedOtherRows.Add(new OverviewOtherRowViewModel
            {
                Name = m.Name,
                FullPath = m.FullPath,
                EntryId = m.EntryId,
                ParentEntryId = m.ParentEntryId,
                IsDirectory = m.IsDirectory,
                AllocatedBytes = m.AllocatedBytes,
                LogicalBytes = m.LogicalBytes,
                FileCount = m.FileCount,
                ShareText = $"{pct:0.0}%",
                CategoryLabel = !string.IsNullOrWhiteSpace(m.BadgeLabel) ? m.BadgeLabel : FormatCategoryCaption(m.Category)
            });
        }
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
    private void OpenInExplorer(string? path)
    {
        var target = path ?? SelectedTile?.FullPath;
        if (!string.IsNullOrWhiteSpace(target))
        {
            ExplorerLauncher.RevealInExplorer(target);
        }
    }

    private async Task LoadSelectedDriveTreemapAsync(CancellationToken ct = default)
    {
        ClearOtherZoomState();
        _allStorageGroups = new();
        _devOnlyGroups = new();
        _cachedArtifacts = [];
        _cachedSummary = null;
        TreemapItems.Clear();
        SelectedTile = null;
        SelectedScan = null;
        HasScanData = false;
        HasDevArtifacts = false;
        DevSpaceTotalText = "—";
        DevSpaceUnitText = "not yet scanned";
        DevSpaceSubtitle = "Scan a drive to detect caches, node_modules, build outputs, and virtual disks.";
        MapSubtitle = string.Empty;

        if (SelectedDrive is null)
        {
            return;
        }

        MapTitle = $"{SelectedDrive.DriveLetterChar}: Storage Map";

        try
        {
            var latest = await _stats.GetLatestCompletedScanAsync(SelectedDrive.RootPath, ct);
            ct.ThrowIfCancellationRequested();
            if (latest is null)
            {
                return;
            }

            SelectedScan = latest;
            HasScanData = true;

            var rootEntry = await _stats.GetRootEntryAsync(latest.Id, ct);
            ct.ThrowIfCancellationRequested();
            if (rootEntry is null || rootEntry.AllocatedSize <= 0)
            {
                HasScanData = false;
                return;
            }

            // Load detected re-downloadable & rebuildable artifacts (>= 10 MB)
            _cachedArtifacts = await _stats.GetRebuildableArtifactsAsync(latest.Id, minAllocatedBytes: 10L * 1024 * 1024, maxResults: 200, ct);
            ct.ThrowIfCancellationRequested();
            try
            {
                _cachedSummary = await _classification.ClassifyScanAsync(latest.Id, forceReclassify: false, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                _cachedSummary = null;
            }
            ct.ThrowIfCancellationRequested();
            UpdateDevSpaceSummaryCard();
            BuildDevOnlyGroups();

            var rootChildren = await _stats.GetChildrenAsync(latest.Id, rootEntry.EntryId, EntrySortField.AllocatedSize, descending: true, page: 1, pageSize: 50, ct);
            ct.ThrowIfCancellationRequested();
            var topGroups = rootChildren.Items.Where(c => c.AllocatedSize > 0).Take(6).ToList();

            var allGroups = new List<TreemapGroupModel>();
            long sumShown = 0;

            foreach (var g in topGroups)
            {
                sumShown += g.AllocatedSize;
                var groupCategory = g.IsDirectory
                    ? _categoryResolver.ResolveDirectory(g.FullPath, g.Name, StorageCategory.Other, isRootLevel: true)
                    : _categoryResolver.ResolveFile(StorageCategory.Other, g.Extension ?? PathUtil.GetExtension(g.Name));

                var tiles = new List<OverviewTreemapTileModel>();
                if (g.IsDirectory)
                {
                    var groupHeaderName = g.Name;
                    var effectiveGroupEntry = g;
                    var effectiveGroupCat = groupCategory;

                    var childrenPage = await _stats.GetChildrenAsync(latest.Id, g.EntryId, EntrySortField.AllocatedSize, descending: true, page: 1, pageSize: 50);
                    var directChildren = childrenPage.Items.Where(c => c.AllocatedSize > 0).ToList();

                    // Unwrap single-dominant wrapper directories (e.g. C:\Users -> C:\Users\hari1)
                    if (directChildren.Count > 0 && directChildren[0].IsDirectory &&
                        (double)directChildren[0].AllocatedSize / g.AllocatedSize >= 0.75)
                    {
                        var wrapper = directChildren[0];
                        groupHeaderName = $"{g.Name} ({wrapper.Name})";
                        effectiveGroupEntry = wrapper;
                        effectiveGroupCat = _categoryResolver.ResolveDirectory(wrapper.FullPath, wrapper.Name, groupCategory, isRootLevel: false);

                        var innerPage = await _stats.GetChildrenAsync(latest.Id, wrapper.EntryId, EntrySortField.AllocatedSize, descending: true, page: 1, pageSize: 50);
                        directChildren = innerPage.Items.Where(c => c.AllocatedSize > 0).ToList();
                    }

                    // Hoist up to 6 prioritized re-downloadable/rebuildable items under this group
                    var hoisted = _cachedArtifacts
                        .Where(a => PathUtil.IsSameOrUnder(a.Entry.FullPath, effectiveGroupEntry.FullPath) &&
                                    !PathUtil.Normalize(a.Entry.FullPath).Equals(PathUtil.Normalize(effectiveGroupEntry.FullPath), StringComparison.OrdinalIgnoreCase) &&
                                    (a.Entry.AllocatedSize >= effectiveGroupEntry.AllocatedSize * 0.01 || a.Entry.AllocatedSize >= 250L * 1024 * 1024))
                        .Take(6)
                        .ToList();

                    // Build tiles with zero double-counting: subtract hoisted bytes from containing direct children
                    var accountedChildBytes = new Dictionary<long, long>();
                    foreach (var child in directChildren)
                    {
                        accountedChildBytes[child.EntryId] = child.AllocatedSize;
                    }

                    var hoistedIds = new HashSet<long>();
                    foreach (var h in hoisted)
                    {
                        hoistedIds.Add(h.Entry.EntryId);
                        tiles.Add(new OverviewTreemapTileModel(
                            h.Entry.Name, h.Entry.FullPath, h.Entry.EntryId, h.Entry.ParentEntryId,
                            h.Entry.IsDirectory, h.Entry.LogicalSize, h.Entry.AllocatedSize, h.Entry.FileCount,
                            effectiveGroupCat, h.Origin, h.BadgeLabel, h.RegenerationHint,
                            h.SuggestedCommand ?? string.Empty, h.IsStaleBuild, h.DaysSinceModified));

                        // Subtract hoisted size from whichever direct child contains it (skip if the direct child IS the hoisted item)
                        foreach (var child in directChildren)
                        {
                            if (child.EntryId == h.Entry.EntryId)
                            {
                                accountedChildBytes[child.EntryId] = 0;
                                break;
                            }

                            if (child.IsDirectory && PathUtil.IsSameOrUnder(h.Entry.FullPath, child.FullPath))
                            {
                                accountedChildBytes[child.EntryId] = Math.Max(0, accountedChildBytes[child.EntryId] - h.Entry.AllocatedSize);
                                break;
                            }
                        }
                    }

                    long remainingBudget = g.AllocatedSize - hoisted.Sum(h => h.Entry.AllocatedSize);
                    long addedNonHoisted = 0;
                    var nonHoistedSlots = Math.Max(2, 8 - hoisted.Count);

                    var nonHoistedOrdered = directChildren
                        .Where(c => !hoistedIds.Contains(c.EntryId) && accountedChildBytes[c.EntryId] > 0)
                        .OrderByDescending(c => accountedChildBytes[c.EntryId])
                        .ToList();

                    foreach (var child in nonHoistedOrdered.Take(nonHoistedSlots))
                    {
                        var adjustedSize = Math.Min(accountedChildBytes[child.EntryId], Math.Max(0, remainingBudget - addedNonHoisted));
                        if (adjustedSize <= 0)
                        {
                            continue;
                        }

                        addedNonHoisted += adjustedSize;
                        var cat = child.IsDirectory
                            ? _categoryResolver.ResolveDirectory(child.FullPath, child.Name, effectiveGroupCat, isRootLevel: false)
                            : _categoryResolver.ResolveFile(effectiveGroupCat, child.Extension ?? PathUtil.GetExtension(child.Name));

                        var match = _cachedArtifacts.FirstOrDefault(a => a.Entry.EntryId == child.EntryId);
                        tiles.Add(new OverviewTreemapTileModel(
                            child.Name, child.FullPath, child.EntryId, child.ParentEntryId,
                            child.IsDirectory, child.LogicalSize, adjustedSize, child.FileCount, cat,
                            match?.Origin ?? ArtifactOrigin.None, match?.BadgeLabel ?? string.Empty, match?.RegenerationHint ?? string.Empty,
                            match?.SuggestedCommand ?? string.Empty, match?.IsStaleBuild ?? false, match?.DaysSinceModified));
                    }

                    var rolledUpChildren = nonHoistedOrdered
                        .Skip(nonHoistedSlots)
                        .Select(child =>
                        {
                            var cat = child.IsDirectory
                                ? _categoryResolver.ResolveDirectory(child.FullPath, child.Name, effectiveGroupCat, isRootLevel: false)
                                : _categoryResolver.ResolveFile(effectiveGroupCat, child.Extension ?? PathUtil.GetExtension(child.Name));
                            var match = _cachedArtifacts.FirstOrDefault(a => a.Entry.EntryId == child.EntryId);
                            return new OverviewTreemapTileModel(
                                child.Name, child.FullPath, child.EntryId, child.ParentEntryId,
                                child.IsDirectory, child.LogicalSize, accountedChildBytes[child.EntryId], child.FileCount, cat,
                                match?.Origin ?? ArtifactOrigin.None, match?.BadgeLabel ?? string.Empty, match?.RegenerationHint ?? string.Empty,
                                match?.SuggestedCommand ?? string.Empty, match?.IsStaleBuild ?? false, match?.DaysSinceModified);
                        })
                        .ToList();

                    var finalRemainder = Math.Max(0, remainingBudget - addedNonHoisted);
                    if (finalRemainder > 0 && (tiles.Count == 0 || finalRemainder >= g.AllocatedSize * 0.01))
                    {
                        var remName = rolledUpChildren.Count > 0 ? $"Other ({rolledUpChildren.Count} items)" : "Other smaller items";
                        var remHint = rolledUpChildren.Count > 0
                            ? $"Double-click or click Zoom into Other to browse all {rolledUpChildren.Count} smaller items inside {effectiveGroupEntry.Name}."
                            : string.Empty;
                        tiles.Add(new OverviewTreemapTileModel(
                            remName, effectiveGroupEntry.FullPath, effectiveGroupEntry.EntryId, effectiveGroupEntry.ParentEntryId,
                            IsDirectory: true, finalRemainder, finalRemainder, rolledUpChildren.Sum(c => c.FileCount), effectiveGroupCat,
                            ArtifactOrigin.None, rolledUpChildren.Count > 0 ? "OTHER" : string.Empty, remHint, string.Empty, false, null,
                            rolledUpChildren.Count > 0 ? rolledUpChildren : null));
                    }

                    tiles.Sort((a, b) => b.AllocatedBytes.CompareTo(a.AllocatedBytes));
                    allGroups.Add(new TreemapGroupModel(groupHeaderName, g.AllocatedSize, effectiveGroupEntry.FullPath, effectiveGroupEntry.EntryId, effectiveGroupCat, tiles));
                }
                else
                {
                    var match = _cachedArtifacts.FirstOrDefault(a => a.Entry.EntryId == g.EntryId);
                    tiles.Add(new OverviewTreemapTileModel(
                        g.Name, g.FullPath, g.EntryId, g.ParentEntryId,
                        IsDirectory: false, g.LogicalSize, g.AllocatedSize, 1, groupCategory,
                        match?.Origin ?? ArtifactOrigin.None, match?.BadgeLabel ?? string.Empty, match?.RegenerationHint ?? string.Empty,
                        match?.SuggestedCommand ?? string.Empty, match?.IsStaleBuild ?? false, match?.DaysSinceModified));
                    allGroups.Add(new TreemapGroupModel(g.Name, g.AllocatedSize, g.FullPath, g.EntryId, groupCategory, tiles));
                }
            }

            var otherGroupBytes = rootEntry.AllocatedSize - sumShown;
            if (otherGroupBytes > rootEntry.AllocatedSize * 0.01)
            {
                var remainingRootItems = rootChildren.Items
                    .Where(c => c.AllocatedSize > 0)
                    .Skip(6)
                    .Select(child =>
                    {
                        var cat = child.IsDirectory
                            ? _categoryResolver.ResolveDirectory(child.FullPath, child.Name, StorageCategory.Other, isRootLevel: true)
                            : _categoryResolver.ResolveFile(StorageCategory.Other, child.Extension ?? PathUtil.GetExtension(child.Name));
                        var match = _cachedArtifacts.FirstOrDefault(a => a.Entry.EntryId == child.EntryId);
                        return new OverviewTreemapTileModel(
                            child.Name, child.FullPath, child.EntryId, child.ParentEntryId,
                            child.IsDirectory, child.LogicalSize, child.AllocatedSize, child.FileCount, cat,
                            match?.Origin ?? ArtifactOrigin.None, match?.BadgeLabel ?? string.Empty, match?.RegenerationHint ?? string.Empty,
                            match?.SuggestedCommand ?? string.Empty, match?.IsStaleBuild ?? false, match?.DaysSinceModified);
                    })
                    .ToList();

                var otherLabel = remainingRootItems.Count > 0 ? $"Other ({remainingRootItems.Count} items)" : "Other folders & files";
                var otherHint = remainingRootItems.Count > 0
                    ? $"Double-click or click Zoom into Other to browse all {remainingRootItems.Count} remaining root folders & files."
                    : string.Empty;
                allGroups.Add(new TreemapGroupModel(
                    "Other", otherGroupBytes, rootEntry.FullPath, rootEntry.EntryId, StorageCategory.Other,
                    [new OverviewTreemapTileModel(otherLabel, rootEntry.FullPath, rootEntry.EntryId, null, true, otherGroupBytes, otherGroupBytes, remainingRootItems.Sum(r => r.FileCount), StorageCategory.Other, ArtifactOrigin.None, remainingRootItems.Count > 0 ? "OTHER" : string.Empty, otherHint, string.Empty, false, null, remainingRootItems.Count > 0 ? remainingRootItems : null)]));
            }

            _allStorageGroups = allGroups;
            UpdateMapSubtitle();
            RebuildTreemapLayout();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not load storage map: {ex.Message}";
        }
    }

    private void BuildDevOnlyGroups()
    {
        var grouped = _cachedArtifacts
            .GroupBy(a => a.Ecosystem)
            .Select(grp =>
            {
                var ordered = grp.OrderByDescending(a => a.Entry.AllocatedSize).ToList();
                var tiles = ordered
                    .Take(10)
                    .Select(a => new OverviewTreemapTileModel(
                        a.Entry.Name, a.Entry.FullPath, a.Entry.EntryId, a.Entry.ParentEntryId,
                        a.Entry.IsDirectory, a.Entry.LogicalSize, a.Entry.AllocatedSize, a.Entry.FileCount,
                        StorageCategory.DevelopmentTools, a.Origin, a.BadgeLabel, a.RegenerationHint,
                        a.SuggestedCommand ?? string.Empty, a.IsStaleBuild, a.DaysSinceModified))
                    .ToList();

                var total = ordered.Sum(a => a.Entry.AllocatedSize);
                var shown = tiles.Sum(t => t.AllocatedBytes);
                if (total - shown > 0 && ordered.Count > tiles.Count)
                {
                    var remaining = ordered
                        .Skip(tiles.Count)
                        .Select(a => new OverviewTreemapTileModel(
                            a.Entry.Name, a.Entry.FullPath, a.Entry.EntryId, a.Entry.ParentEntryId,
                            a.Entry.IsDirectory, a.Entry.LogicalSize, a.Entry.AllocatedSize, a.Entry.FileCount,
                            StorageCategory.DevelopmentTools, a.Origin, a.BadgeLabel, a.RegenerationHint,
                            a.SuggestedCommand ?? string.Empty, a.IsStaleBuild, a.DaysSinceModified))
                        .ToList();
                    var firstOther = remaining[0];
                    tiles.Add(new OverviewTreemapTileModel(
                        $"Other ({remaining.Count} items)", firstOther.FullPath, firstOther.EntryId, firstOther.ParentEntryId,
                        IsDirectory: true, total - shown, total - shown, remaining.Sum(r => r.FileCount),
                        StorageCategory.DevelopmentTools, ArtifactOrigin.RedownloadableCache, "OTHER",
                        $"Double-click or click Zoom into Other to browse all {remaining.Count} remaining {grp.Key} items.",
                        string.Empty, false, null, remaining));
                }

                return new TreemapGroupModel(grp.Key, total, string.Empty, 0, StorageCategory.DevelopmentTools, tiles);
            })
            .OrderByDescending(g => g.AllocatedBytes)
            .ToList();

        _devOnlyGroups = grouped;
    }

    private void UpdateDevSpaceSummaryCard()
    {
        if (_cachedSummary is { } summary && (summary.PotentialRecoverableBytes > 0 || summary.ProtectedBytes > 0))
        {
            HasDevArtifacts = true;
            DevSpaceTotalText = PathUtil.FormatBytes(summary.PotentialRecoverableBytes);
            DevSpaceUnitText = "recoverable";
            DevSpaceSubtitle = summary.StaleBuildCount > 0
                ? $"{PathUtil.FormatBytes(summary.SafeBytes)} safe · {PathUtil.FormatBytes(summary.ReviewBytes)} review before deleting ({summary.StaleBuildCount} stale > 3 mo)"
                : $"{PathUtil.FormatBytes(summary.SafeBytes)} safe · {PathUtil.FormatBytes(summary.ReviewBytes)} review before deleting";
            return;
        }

        if (_cachedArtifacts.Count == 0)
        {
            HasDevArtifacts = false;
            DevSpaceTotalText = "0 B";
            DevSpaceUnitText = "recoverable";
            DevSpaceSubtitle = "No safe or reviewable cleanup candidates detected.";
            return;
        }

        var virtualDiskBytes = _cachedArtifacts
            .Where(a => a.Origin == ArtifactOrigin.ContainerVirtualDisk)
            .Sum(a => a.Entry.AllocatedSize);
        var reclaimableBytes = _cachedArtifacts
            .Where(a => a.Origin != ArtifactOrigin.ContainerVirtualDisk)
            .Sum(a => a.Entry.AllocatedSize);
        var total = reclaimableBytes + virtualDiskBytes;

        HasDevArtifacts = true;
        DevSpaceTotalText = PathUtil.FormatBytes(total);
        DevSpaceUnitText = "identified";
        DevSpaceSubtitle = virtualDiskBytes > 0
            ? $"{PathUtil.FormatBytes(reclaimableBytes)} caches & build folders · {PathUtil.FormatBytes(virtualDiskBytes)} virtual disks (compact only)"
            : $"{PathUtil.FormatBytes(reclaimableBytes)} across {_cachedArtifacts.Count:N0} re-downloadable/rebuildable folders";
    }

    private void UpdateMapSubtitle()
    {
        if (SelectedScan is null)
        {
            MapSubtitle = string.Empty;
            return;
        }

        var scanTime = (SelectedScan.CompletedAt ?? SelectedScan.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        if (IsDevPriorityOnly)
        {
            var devBytes = _cachedArtifacts.Sum(a => a.Entry.AllocatedSize);
            MapSubtitle = $"{PathUtil.FormatBytes(devBytes)} across {_cachedArtifacts.Count:N0} re-downloadable & dev items (≥ 10 MB) · Scan: {scanTime}";
        }
        else
        {
            var totalItems = SelectedScan.TotalFiles + SelectedScan.TotalDirectories;
            MapSubtitle = $"{PathUtil.FormatBytes(SelectedScan.TotalAllocatedBytes)} allocated · {totalItems:N0} items · Scan: {scanTime}";
        }
    }

    private void RebuildTreemapLayout()
    {
        var previousSelectedId = SelectedTile?.EntryId;
        var previousSelectedName = SelectedTile?.Name;

        TreemapItems.Clear();
        var activeGroups = IsZoomedIntoOther && _zoomedOtherGroup is not null
            ? new List<TreemapGroupModel> { _zoomedOtherGroup }
            : (IsDevPriorityOnly ? _devOnlyGroups : _allStorageGroups);
        if (activeGroups.Count == 0 || SelectedScan is null || _treemapWidth < 80 || _treemapHeight < 80)
        {
            SelectedTile = null;
            return;
        }

        const double groupGap = 5.0;
        const double headerHeight = 22.0;
        const double tileGap = 3.0;

        var totalAllocated = Math.Max(1L, activeGroups.Sum(g => g.AllocatedBytes));
        var usedAtScan = Math.Max(1L, (SelectedScan.DriveTotalBytes ?? 0) - (SelectedScan.DriveFreeBytes ?? 0));
        var weights = activeGroups.Select(g => (double)g.AllocatedBytes).ToList();
        var groupRects = SquarifiedTreemap.Layout(weights, new TreemapRect(0, 0, _treemapWidth, _treemapHeight));

        TreemapItemViewModel? restoredSelection = null;

        for (var i = 0; i < activeGroups.Count; i++)
        {
            var g = activeGroups[i];
            var gr = groupRects[i];
            if (gr.Width < 12 || gr.Height < 12)
            {
                continue;
            }

            var innerX = gr.X + groupGap * 0.5;
            var innerY = gr.Y + groupGap * 0.5;
            var innerW = Math.Max(0, gr.Width - groupGap);
            var innerH = Math.Max(0, gr.Height - groupGap);
            var groupPct = (double)g.AllocatedBytes / totalAllocated * 100.0;

            if (innerW >= 70 && innerH >= headerHeight + 16)
            {
                TreemapItems.Add(new TreemapItemViewModel
                {
                    Kind = TreemapItemKind.GroupHeader,
                    X = innerX,
                    Y = innerY,
                    Width = innerW,
                    Height = headerHeight,
                    Name = g.Name.ToUpperInvariant(),
                    HeaderRightText = $"{PathUtil.FormatBytes(g.AllocatedBytes)} ({groupPct:0}%)"
                });
            }

            var tileTop = innerH >= headerHeight + 16 ? innerY + headerHeight : innerY;
            var tileHeight = Math.Max(0, innerY + innerH - tileTop);
            if (tileHeight <= 4 || innerW <= 4)
            {
                continue;
            }

            var tileWeights = g.Tiles.Select(t => (double)t.AllocatedBytes).ToList();
            var tileRects = SquarifiedTreemap.Layout(tileWeights, new TreemapRect(innerX, tileTop, innerW, tileHeight));

            for (var j = 0; j < g.Tiles.Count; j++)
            {
                var t = g.Tiles[j];
                var tr = tileRects[j];
                if (tr.Width < 3 || tr.Height < 3)
                {
                    continue;
                }

                var (fillKey, borderKey, textKey) = GetPaletteKeys(t.Category, t.ArtifactOrigin, t.FullPath, t.Name, t.IsDirectory, t.EntryId, t.ParentEntryId);
                var pctUsed = Math.Clamp((double)t.AllocatedBytes / usedAtScan * 100.0, 0, 100);
                var caption = !string.IsNullOrWhiteSpace(t.BadgeLabel) ? t.BadgeLabel : FormatCategoryCaption(t.Category);
                var tooltip = $"{t.Name}\n{t.FullPath}\nAllocated: {PathUtil.FormatBytes(t.AllocatedBytes)} ({pctUsed:0.0}% of used)\nLogical: {PathUtil.FormatBytes(t.LogicalBytes)}\n{caption}";
                if (!string.IsNullOrWhiteSpace(t.RegenerationHint))
                {
                    tooltip += $"\n{t.RegenerationHint}";
                }

                var vm = new TreemapItemViewModel
                {
                    Kind = TreemapItemKind.Tile,
                    X = tr.X + tileGap * 0.5,
                    Y = tr.Y + tileGap * 0.5,
                    Width = Math.Max(1, tr.Width - tileGap),
                    Height = Math.Max(1, tr.Height - tileGap),
                    Name = t.Name,
                    FullPath = t.FullPath,
                    SizeText = PathUtil.FormatBytes(t.AllocatedBytes),
                    CaptionText = caption.ToUpperInvariant(),
                    BadgeLabel = t.BadgeLabel,
                    RegenerationHint = t.RegenerationHint,
                    SuggestedCommand = t.SuggestedCommand,
                    IsStaleBuild = t.IsStaleBuild,
                    DaysSinceModified = t.DaysSinceModified,
                    TooltipText = tooltip,
                    LogicalBytes = t.LogicalBytes,
                    AllocatedBytes = t.AllocatedBytes,
                    FileCount = t.FileCount,
                    PercentOfUsed = pctUsed,
                    EntryId = t.EntryId,
                    ParentEntryId = t.ParentEntryId,
                    IsDirectory = t.IsDirectory,
                    RolledUpItems = t.RolledUpItems,
                    Category = t.Category,
                    ArtifactOrigin = t.ArtifactOrigin,
                    FillKey = fillKey,
                    BorderKey = borderKey,
                    TextKey = textKey
                };

                if (previousSelectedId.HasValue && vm.EntryId == previousSelectedId.Value && vm.Name == previousSelectedName)
                {
                    vm.IsSelected = true;
                    restoredSelection = vm;
                }

                TreemapItems.Add(vm);
            }
        }

        SelectedTile = restoredSelection ?? TreemapItems.FirstOrDefault(x => x.IsTile);
        if (SelectedTile is not null)
        {
            SelectedTile.IsSelected = true;
        }
    }

    private void BuildAlerts(IReadOnlyList<DriveSnapshot> drives, Dictionary<string, ScanSessionInfo?> latestScans)
    {
        Alerts.Clear();
        var settings = _settingsService.Current;
        var lowSpaceBytes = (long)(Math.Max(0, settings.LowSpaceThresholdGb) * 1024 * 1024 * 1024);
        var highUsagePct = settings.HighUsageThresholdPercent;

        foreach (var d in drives.Where(x => x.IsReady))
        {
            var letter = d.RootPath.Length > 0 ? d.RootPath[..1] : "?";
            var nowText = DateTime.Now.ToString("HH:mm");

            if (lowSpaceBytes > 0 && d.FreeBytes < lowSpaceBytes)
            {
                var msg = $"{letter}: less than {settings.LowSpaceThresholdGb:0.#} GB free ({PathUtil.FormatBytes(d.FreeBytes)} left)";
                AddAlertIfNotDismissed(new AlertItemViewModel($"drive:{d.RootPath}:lowspace", "\uEA39", "HealthRed", msg, nowText, ActionLabel: "Alerts", ActionTarget: "GrowthAlerts", DriveRoot: d.RootPath));
            }
            else if (highUsagePct > 0 && d.UsedPercent >= highUsagePct)
            {
                var msg = $"{letter}: drive usage exceeds {highUsagePct:0.#}% ({PathUtil.FormatBytes(d.FreeBytes)} left)";
                AddAlertIfNotDismissed(new AlertItemViewModel($"drive:{d.RootPath}:highusage", "\uEA39", "HealthRed", msg, nowText, ActionLabel: "Alerts", ActionTarget: "GrowthAlerts", DriveRoot: d.RootPath));
            }

            if (latestScans.TryGetValue(d.RootPath, out var scan) && scan is not null)
            {
                var timeText = (scan.CompletedAt ?? scan.StartedAt).ToLocalTime().ToString("HH:mm");
                if (scan.DriveTotalBytes is > 0 && scan.DriveFreeBytes is not null)
                {
                    var prevUsed = Math.Max(0, scan.DriveTotalBytes.Value - scan.DriveFreeBytes.Value);
                    var deltaBytes = d.UsedBytes - prevUsed;
                    if (deltaBytes >= 1024L * 1024L * 1024L)
                    {
                        AddAlertIfNotDismissed(new AlertItemViewModel($"scan:{scan.Id}:growth", "\uE7BA", "HealthAmber",
                            $"{letter}: used space grew +{PathUtil.FormatBytes(deltaBytes)} since last scan", timeText, ActionLabel: "Growth", ActionTarget: "GrowthMonitor", DriveRoot: d.RootPath));
                    }
                }

                if (SelectedDrive is not null && d.RootPath.Equals(SelectedDrive.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    var nonVdisk = _cachedArtifacts.Where(a => a.Origin != ArtifactOrigin.ContainerVirtualDisk).ToList();
                    var reclaimable = nonVdisk.Sum(a => a.Entry.AllocatedSize);
                    if (reclaimable >= 1024L * 1024L * 1024L)
                    {
                        AddAlertIfNotDismissed(new AlertItemViewModel($"scan:{scan.Id}:reclaimable", "\uE946", "HealthGreen",
                            $"{PathUtil.FormatBytes(reclaimable)} in {nonVdisk.Count:N0} re-downloadable caches & build folders on {letter}:", timeText, ActionLabel: "Review", ActionTarget: "Cleanup", DriveRoot: d.RootPath));
                    }

                    var stale = _cachedArtifacts.Where(a => a.IsStaleBuild).ToList();
                    var staleBytes = stale.Sum(a => a.Entry.AllocatedSize);
                    if (staleBytes >= 250L * 1024 * 1024)
                    {
                        AddAlertIfNotDismissed(new AlertItemViewModel($"scan:{scan.Id}:stale", "\uE7BA", "HealthAmber",
                            $"{PathUtil.FormatBytes(staleBytes)} in {stale.Count:N0} stale build folder(s) unused > 3 mo (cleanup recommended)", timeText, ActionLabel: "Review", ActionTarget: "Cleanup", DriveRoot: d.RootPath));
                    }
                }

                if (scan.ErrorCount > 0)
                {
                    AddAlertIfNotDismissed(new AlertItemViewModel($"scan:{scan.Id}:errors", "\uE946", "TextSecondary",
                        $"Last {letter}: scan couldn't read {scan.ErrorCount:N0} locations (see Scan History)", timeText, ActionLabel: "History", ActionTarget: "ScanHistory", DriveRoot: d.RootPath));
                }
            }
        }

        AlertCount = Alerts.Count;
        HasAlerts = Alerts.Count > 0;
    }

    private void AddAlertIfNotDismissed(AlertItemViewModel alert)
    {
        if (!_dismissedAlertKeys.Contains(alert.Key))
        {
            Alerts.Add(alert);
        }
    }

    private async Task PrependMonitoringAlertsAsync(CancellationToken ct)
    {
        try
        {
            var persisted = await _monitoring.GetAlertsAsync(unacknowledgedOnly: true, limit: 5, ct);
            if (persisted.Count == 0)
            {
                return;
            }

            foreach (var alert in persisted.Reverse())
            {
                var key = $"db:{alert.Id}";
                if (_dismissedAlertKeys.Contains(key))
                {
                    continue;
                }

                var colorKey = alert.Severity == AlertSeverity.Critical ? "HealthRed" : "HealthAmber";
                var icon = alert.Severity == AlertSeverity.Critical ? "\uEA39" : "\uE7BA";
                Alerts.Insert(0, new AlertItemViewModel(
                    key, icon, colorKey, alert.Message, alert.CreatedAt.ToLocalTime().ToString("HH:mm"),
                    PersistedAlertId: alert.Id, ActionLabel: "Alerts", ActionTarget: "GrowthAlerts", DriveRoot: alert.DriveRoot));
            }

            AlertCount = Alerts.Count;
            HasAlerts = Alerts.Count > 0;
        }
        catch
        {
        }
    }

    private void UpdateHeaderTexts()
    {
        if (SelectedDrive is null)
        {
            ScanButtonText = "Scan Drive";
            MapTitle = "Storage Map";
            return;
        }

        ScanButtonText = $"Scan {SelectedDrive.DriveLetterChar}: Drive";
        MapTitle = $"{SelectedDrive.DriveLetterChar}: Storage Map";
    }

    private void UpdateActiveProgressForSelected()
    {
        if (SelectedDrive?.ActiveScanId is { } scanId)
        {
            var match = _coordinator.ActiveScans.FirstOrDefault(p => p.ScanId == scanId);
            ActiveProgress = match;
            HasActiveProgress = match is not null;
            return;
        }

        ActiveProgress = null;
        HasActiveProgress = false;
    }

    private void OnProgressChanged(object? sender, ScanProgress progress)
    {
        _dispatcher.Post(() =>
        {
            if (_scanRootById.TryGetValue(progress.ScanId, out var root))
            {
                var card = Drives.FirstOrDefault(d => d.RootPath.Equals(root, StringComparison.OrdinalIgnoreCase));
                if (card is not null)
                {
                    card.IsScanning = true;
                    card.ActiveScanId = progress.ScanId;
                    card.IsPaused = progress.Status == ScanStatus.Paused;
                }
            }

            if (SelectedDrive?.ActiveScanId == progress.ScanId)
            {
                ActiveProgress = progress;
                HasActiveProgress = true;
            }
        });
    }

    private void OnScanFinished(object? sender, ScanSessionInfo info)
    {
        _dispatcher.Post(async () =>
        {
            _scanRootById.Remove(info.Id);
            var card = Drives.FirstOrDefault(d => d.RootPath.Equals(info.DriveLetter, StringComparison.OrdinalIgnoreCase));
            if (card is not null)
            {
                card.IsScanning = false;
                card.IsPaused = false;
                card.ActiveScanId = null;
            }

            if (info.Status == ScanStatus.Completed)
            {
                _toasts.Show($"Scan completed for {info.DriveLetter} ({info.TotalFiles:N0} files)", ToastLevel.Success);
            }
            else if (info.Status == ScanStatus.Cancelled)
            {
                _toasts.Show($"Scan cancelled for {info.DriveLetter}", ToastLevel.Warning);
            }
            else if (info.Status == ScanStatus.Failed)
            {
                _toasts.Show($"Scan failed for {info.DriveLetter}: {info.ErrorMessage}", ToastLevel.Error);
            }

            UpdateActiveProgressForSelected();
            await LoadAsync();
        });
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _dispatcher.Post(() =>
        {
            foreach (var d in Drives)
            {
                d.RefreshThemeBrushes();
            }

            RebuildTreemapLayout();
        });
    }

    private (string FillKey, string BorderKey, string TextKey) GetPaletteKeys(
        StorageCategory cat,
        ArtifactOrigin origin,
        string fullPath,
        string name,
        bool isDirectory,
        long entryId,
        long? parentEntryId)
    {
        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            var entry = new EntryView(
                SelectedScan?.Id ?? 0, entryId, parentEntryId, fullPath, name,
                isDirectory ? null : PathUtil.GetExtension(name), isDirectory, 0, 1,
                AllocatedSizeSource.Estimated, 0, 0, 0, 0, null, null,
                isDirectory ? System.IO.FileAttributes.Directory : System.IO.FileAttributes.Normal,
                EntryFlags.None);
            var cls = _classification.ClassifySingle(new ClassificationContext(entry, null, DateTime.UtcNow), []);
            switch (cls.Category)
            {
                case DeletabilityCategory.SafeToDelete:
                    return ("TileCacheFill", "TileCacheBorder", "TileCacheText");
                case DeletabilityCategory.ReviewBeforeDeleting:
                    return ("TileDevFill", "TileDevBorder", "TileDevText");
                case DeletabilityCategory.Protected:
                    return ("TileSystemFill", "TileSystemBorder", "TileSystemText");
            }
        }

        if (origin is ArtifactOrigin.RedownloadableCache or ArtifactOrigin.DisposableTemp)
        {
            return ("TileCacheFill", "TileCacheBorder", "TileCacheText");
        }

        if (origin is ArtifactOrigin.ReinstallableDependencies or ArtifactOrigin.RebuildableOutput or ArtifactOrigin.ContainerVirtualDisk)
        {
            return ("TileDevFill", "TileDevBorder", "TileDevText");
        }

        return cat switch
        {
            StorageCategory.Windows => ("TileSystemFill", "TileSystemBorder", "TileSystemText"),
            StorageCategory.DockerWsl or StorageCategory.DevelopmentTools => ("TileDevFill", "TileDevBorder", "TileDevText"),
            StorageCategory.Users or StorageCategory.AppData => ("TileUserFill", "TileUserBorder", "TileUserText"),
            StorageCategory.ProgramFiles or StorageCategory.ProgramData => ("TileUserFill", "TileUserBorder", "TileUserText"),
            _ => ("TileUserFill", "TileUserBorder", "TileUserText")
        };
    }

    private static string FormatCategoryCaption(StorageCategory cat) => cat switch
    {
        StorageCategory.Windows => "Windows / System",
        StorageCategory.DockerWsl => "Docker / WSL",
        StorageCategory.DevelopmentTools => "Dev Tools",
        StorageCategory.ProgramFiles => "Program Files",
        StorageCategory.ProgramData => "ProgramData",
        StorageCategory.AppData => "AppData",
        StorageCategory.Users => "Users",
        _ => "Other"
    };

    private sealed record TreemapGroupModel(
        string Name,
        long AllocatedBytes,
        string FullPath,
        long EntryId,
        StorageCategory Category,
        List<OverviewTreemapTileModel> Tiles);
}
