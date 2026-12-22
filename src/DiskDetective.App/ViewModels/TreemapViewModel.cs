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
using DiskDetective.App.Controls;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public enum TreemapViewMode
{
    FolderHierarchy,
    FileTypes,
    RebuildableDev
}

public sealed record DistributionLegendItem(string Label, string BytesText, string PercentText, Brush ColorBrush);

public sealed partial class TreemapViewModel : ObservableObject
{
    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IStorageStatisticsService _stats;
    private readonly IScanRepository _scanRepository;
    private readonly StorageCategoryResolver _resolver;
    private readonly IThemeService _themeService;
    private readonly INavigationService _navigation;
    private readonly DiskAnalyzerViewModel _analyzerVm;
    private readonly LargeFilesViewModel _largeFilesVm;
    private readonly IToastService _toasts;

    private ScanSessionInfo? _currentScan;
    private long _currentParentEntryId;
    private List<TreemapRawTile> _cachedTiles = new();
    private readonly Stack<(string Title, List<OverviewTreemapTileModel> Models)> _otherZoomStack = new();
    private List<OverviewTreemapTileModel> _zoomedOtherModels = new();
    private CancellationTokenSource? _driveCts;
    private double _canvasWidth = 760;
    private double _canvasHeight = 460;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasScannedDrive;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _selectedDrive;

    [ObservableProperty]
    private TreemapViewMode _viewMode = TreemapViewMode.FolderHierarchy;

    [ObservableProperty]
    private string _selectedCategoryFilter = "All";

    [ObservableProperty]
    private string _extensionFilter = string.Empty;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private TreemapItemViewModel? _selectedTile;

    [ObservableProperty]
    private IReadOnlyList<DonutSlice> _donutSlices = [];

    [ObservableProperty]
    private string _donutTitle = string.Empty;

    [ObservableProperty]
    private string _donutSubtitle = string.Empty;

    [ObservableProperty]
    private string _distributionHeading = "Category Distribution";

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

    public bool ShowTreemapCanvas => !IsZoomedIntoOther || IsOtherTreemapView;
    public bool ShowOtherTable => IsZoomedIntoOther && IsOtherTableView;

    public ObservableCollection<string> ScannedDrives { get; } = new();
    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = new();
    public ObservableCollection<TreemapItemViewModel> TreemapItems { get; } = new();
    public ObservableCollection<OverviewOtherRowViewModel> ZoomedOtherRows { get; } = new();
    public ObservableCollection<DistributionLegendItem> LegendItems { get; } = new();

    public IReadOnlyList<string> CategoryFilterOptions { get; } =
    [
        "All", "Windows", "ProgramFiles", "ProgramData", "Users", "AppData", "DevelopmentTools", "DockerWsl", "Other"
    ];

    public bool IsFolderMode => ViewMode == TreemapViewMode.FolderHierarchy;
    public bool IsFileTypesMode => ViewMode == TreemapViewMode.FileTypes;
    public bool IsDevMode => ViewMode == TreemapViewMode.RebuildableDev;
    public bool CanGoUp => IsFolderMode && Breadcrumbs.Count > 1;
    public bool CanDrillSelected => SelectedTile is not null && (IsFolderMode ? SelectedTile.IsDirectory && SelectedTile.EntryId > 0 && SelectedTile.EntryId != _currentParentEntryId : (IsFileTypesMode && !string.IsNullOrWhiteSpace(SelectedTile.CaptionText) || SelectedTile.EntryId > 0));

    public TreemapViewModel(
        IDriveDiscoveryService driveDiscovery,
        IStorageStatisticsService stats,
        IScanRepository scanRepository,
        StorageCategoryResolver resolver,
        IThemeService themeService,
        INavigationService navigation,
        DiskAnalyzerViewModel analyzerVm,
        LargeFilesViewModel largeFilesVm,
        IToastService toasts)
    {
        _driveDiscovery = driveDiscovery;
        _stats = stats;
        _scanRepository = scanRepository;
        _resolver = resolver;
        _themeService = themeService;
        _navigation = navigation;
        _analyzerVm = analyzerVm;
        _largeFilesVm = largeFilesVm;
        _toasts = toasts;

        _themeService.ThemeChanged += (_, _) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                RebuildLayout();
                _ = LoadDistributionPanelAsync();
            });
        };
    }

    partial void OnSelectedDriveChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            _ = LoadDriveRootAsync(value);
        }
    }

    partial void OnViewModeChanged(TreemapViewMode value)
    {
        OnPropertyChanged(nameof(IsFolderMode));
        OnPropertyChanged(nameof(IsFileTypesMode));
        OnPropertyChanged(nameof(IsDevMode));
        OnPropertyChanged(nameof(CanGoUp));
        _ = ReloadCurrentViewAsync();
    }

    partial void OnSelectedCategoryFilterChanged(string value)
    {
        if (IsFolderMode)
        {
            _ = ReloadCurrentViewAsync();
        }
    }

    public void UpdateTreemapSize(double width, double height)
    {
        if (width < 80 || height < 80) return;
        if (Math.Abs(width - _canvasWidth) < 2 && Math.Abs(height - _canvasHeight) < 2) return;
        _canvasWidth = width;
        _canvasHeight = height;
        RebuildLayout();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_currentScan is null)
        {
            await LoadDrivesAsync();
            return;
        }

        IsLoading = true;
        try
        {
            var displayedPaths = TreemapItems.Where(t => t.IsTile && !string.IsNullOrWhiteSpace(t.FullPath)).Select(t => t.FullPath).ToList();
            var pruned = await _scanRepository.ReconcileMissingEntriesAsync(_currentScan.Id, displayedPaths);
            await ReloadCurrentViewAsync();
            _toasts.Show(
                pruned > 0 ? $"Refreshed — removed {pruned} deleted item(s)." : "Refreshed — treemap matches disk.",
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
    public async Task LoadDrivesAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var drives = await _driveDiscovery.GetDrivesAsync();
            var withScans = drives.Where(d => d.LatestCompletedScanId.HasValue).Select(d => d.RootPath).ToList();

            var prev = SelectedDrive;
            ScannedDrives.Clear();
            foreach (var d in withScans)
            {
                ScannedDrives.Add(d);
            }

            HasScannedDrive = ScannedDrives.Count > 0;
            if (!HasScannedDrive)
            {
                TreemapItems.Clear();
                Breadcrumbs.Clear();
                LegendItems.Clear();
                DonutSlices = [];
                return;
            }

            var target = ScannedDrives.Contains(prev ?? "") ? prev! : ScannedDrives[0];
            if (SelectedDrive != target)
            {
                SelectedDrive = target;
            }
            else if (_currentScan is null)
            {
                await LoadDriveRootAsync(target);
            }
            else
            {
                await ReloadCurrentViewAsync();
            }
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
    private void SetFolderMode() => ViewMode = TreemapViewMode.FolderHierarchy;

    [RelayCommand]
    private void SetFileTypesMode() => ViewMode = TreemapViewMode.FileTypes;

    [RelayCommand]
    private void SetDevMode() => ViewMode = TreemapViewMode.RebuildableDev;

    [RelayCommand]
    private async Task ApplyFiltersAsync() => await ReloadCurrentViewAsync();

    [RelayCommand]
    private async Task GoUpAsync()
    {
        if (!CanGoUp) return;
        var parent = Breadcrumbs[^2];
        _currentParentEntryId = parent.EntryId;
        await ReloadCurrentViewAsync();
    }

    [RelayCommand]
    private async Task NavigateBreadcrumbAsync(BreadcrumbItem? crumb)
    {
        if (crumb is null) return;
        _currentParentEntryId = crumb.EntryId;
        await ReloadCurrentViewAsync();
    }

    [RelayCommand]
    private void SelectTile(TreemapItemViewModel? tile)
    {
        if (tile is null || !tile.IsTile) return;
        foreach (var item in TreemapItems)
        {
            if (item.IsTile) item.IsSelected = ReferenceEquals(item, tile);
        }

        SelectedTile = tile;
        OnPropertyChanged(nameof(CanDrillSelected));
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

    [RelayCommand]
    private async Task DrillIntoAsync(TreemapItemViewModel? tile)
    {
        var target = tile ?? SelectedTile;
        if (target is null) return;

        if (target.IsOtherRollup)
        {
            ZoomIntoOther(target);
            return;
        }

        if (IsFileTypesMode && !string.IsNullOrWhiteSpace(target.Name) && SelectedDrive is not null)
        {
            await _largeFilesVm.OpenWithExtensionAsync(SelectedDrive, target.Name);
            _navigation.NavigateTo(_largeFilesVm);
            return;
        }

        if (target.IsDirectory && target.EntryId > 0 && target.EntryId != _currentParentEntryId)
        {
            ClearOtherZoomState();
            _currentParentEntryId = target.EntryId;
            if (!IsFolderMode)
            {
                ViewMode = TreemapViewMode.FolderHierarchy;
                return;
            }

            await ReloadCurrentViewAsync();
        }
    }

    [RelayCommand]
    private void ZoomIntoOther(TreemapItemViewModel? tile)
    {
        var target = tile ?? SelectedTile;
        if (target?.RolledUpItems is not { Count: > 0 } rolledUp)
        {
            return;
        }

        if (IsZoomedIntoOther && _zoomedOtherModels.Count > 0)
        {
            _otherZoomStack.Push((OtherZoomBreadcrumbTitle, _zoomedOtherModels));
        }

        _zoomedOtherModels = rolledUp.OrderByDescending(x => x.AllocatedBytes).ToList();
        var totalBytes = _zoomedOtherModels.Sum(x => x.AllocatedBytes);
        var depthPrefix = _otherZoomStack.Count > 0 ? $"Level {_otherZoomStack.Count + 1} · " : string.Empty;
        OtherZoomBreadcrumbTitle = $"{depthPrefix}{target.Name} · {_zoomedOtherModels.Count:N0} items · {PathUtil.FormatBytes(totalBytes)}";
        OtherSearchText = string.Empty;
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        IsZoomedIntoOther = true;
        RefreshZoomedOtherRows();
        RebuildLayout();
    }

    [RelayCommand]
    private void ExitOtherZoom()
    {
        if (_otherZoomStack.Count > 0)
        {
            var (prevTitle, prevModels) = _otherZoomStack.Pop();
            OtherZoomBreadcrumbTitle = prevTitle;
            _zoomedOtherModels = prevModels;
            OtherSearchText = string.Empty;
            RefreshZoomedOtherRows();
            RebuildLayout();
            return;
        }

        ClearOtherZoomState();
        RebuildLayout();
    }

    [RelayCommand]
    private void ShowOtherTreemapView()
    {
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        RebuildLayout();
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
        if (row is null || SelectedDrive is null || !row.CanInspect) return;
        var id = row.IsDirectory ? row.EntryId : (row.ParentEntryId ?? row.EntryId);
        await _analyzerVm.OpenAtEntryAsync(SelectedDrive, id);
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
        if (_zoomedOtherModels.Count == 0) return;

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
                CategoryLabel = !string.IsNullOrWhiteSpace(m.BadgeLabel) ? m.BadgeLabel : m.Category.ToString()
            });
        }
    }

    [RelayCommand]
    private async Task InspectInAnalyzerAsync(TreemapItemViewModel? tile)
    {
        var target = tile ?? SelectedTile;
        if (target is null || SelectedDrive is null) return;

        if (target.IsOtherRollup)
        {
            ZoomIntoOther(target);
            return;
        }

        if (target.EntryId <= 0) return;

        var id = target.IsDirectory ? target.EntryId : (target.ParentEntryId ?? target.EntryId);
        await _analyzerVm.OpenAtEntryAsync(SelectedDrive, id);
        _navigation.NavigateTo(_analyzerVm);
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

    private async Task LoadDriveRootAsync(string rootPath)
    {
        var previous = _driveCts;
        var cts = new CancellationTokenSource();
        _driveCts = cts;
        try { previous?.Cancel(); } catch { }
        previous?.Dispose();
        var ct = cts.Token;

        IsLoading = true;
        ErrorMessage = null;
        try
        {
            _currentScan = await _stats.GetLatestCompletedScanAsync(rootPath, ct);
            ct.ThrowIfCancellationRequested();
            if (_currentScan is null)
            {
                HasScannedDrive = false;
                TreemapItems.Clear();
                return;
            }

            HasScannedDrive = true;
            var root = await _stats.GetRootEntryAsync(_currentScan.Id, ct);
            ct.ThrowIfCancellationRequested();
            if (root is not null)
            {
                _currentParentEntryId = root.EntryId;
            }

            await ReloadCurrentViewAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_driveCts, cts))
            {
                ErrorMessage = ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_driveCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private async Task ReloadCurrentViewAsync()
    {
        if (_currentScan is null) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            _cachedTiles = [];
            if (IsFolderMode)
            {
                await LoadFolderTilesAsync(_currentScan);
            }
            else if (IsFileTypesMode)
            {
                await LoadFileTypeTilesAsync(_currentScan);
            }
            else
            {
                await LoadDevArtifactTilesAsync(_currentScan);
            }

            await LoadDistributionPanelAsync();
            RebuildLayout();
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

    private async Task LoadFolderTilesAsync(ScanSessionInfo scan)
    {
        var dir = await _stats.GetEntryAsync(scan.Id, _currentParentEntryId);
        if (dir is null) return;

        var crumbs = await _stats.GetBreadcrumbAsync(scan.Id, _currentParentEntryId);
        Breadcrumbs.Clear();
        foreach (var c in crumbs) Breadcrumbs.Add(c);
        OnPropertyChanged(nameof(CanGoUp));

        var page = await _stats.GetChildrenAsync(scan.Id, _currentParentEntryId, EntrySortField.AllocatedSize, descending: true, page: 1, pageSize: 60);
        var items = page.Items.Where(e => e.AllocatedSize > 0).ToList();

        var extNorm = string.IsNullOrWhiteSpace(ExtensionFilter) ? null : ExtensionFilter.Trim().TrimStart('.').ToLowerInvariant();
        if (extNorm is not null)
        {
            items = items.Where(e => !e.IsDirectory && string.Equals(e.Extension, extNorm, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        StorageCategory? catFilter = SelectedCategoryFilter != "All" && Enum.TryParse<StorageCategory>(SelectedCategoryFilter, out var parsed)
            ? parsed
            : null;

        var tiles = new List<TreemapRawTile>();
        long shownSum = 0;

        foreach (var e in items.Take(40))
        {
            var cat = e.IsDirectory
                ? _resolver.ResolveDirectory(e.FullPath, e.Name, StorageCategory.Other, isRootLevel: dir.ParentEntryId is null)
                : _resolver.ResolveFile(_resolver.ResolveDirectory(dir.FullPath, dir.Name, StorageCategory.Other), e.Extension ?? PathUtil.GetExtension(e.Name));

            if (catFilter.HasValue && cat != catFilter.Value)
            {
                continue;
            }

            shownSum += e.AllocatedSize;
            var artifact = RebuildableArtifactDetector.Evaluate(e);
            tiles.Add(new TreemapRawTile(
                e.Name, e.FullPath, e.EntryId, e.ParentEntryId, e.IsDirectory,
                e.LogicalSize, e.AllocatedSize, e.FileCount, e.ModifiedUtc,
                cat, artifact?.Origin ?? ArtifactOrigin.None,
                artifact?.BadgeLabel ?? string.Empty,
                artifact?.RegenerationHint ?? string.Empty,
                artifact?.SuggestedCommand ?? string.Empty,
                artifact?.IsStaleBuild ?? false,
                artifact?.DaysSinceModified));
        }

        var rolledUpTail = items.Skip(40)
            .Select(e =>
            {
                var cat = e.IsDirectory
                    ? _resolver.ResolveDirectory(e.FullPath, e.Name, StorageCategory.Other, isRootLevel: dir.ParentEntryId is null)
                    : _resolver.ResolveFile(_resolver.ResolveDirectory(dir.FullPath, dir.Name, StorageCategory.Other), e.Extension ?? PathUtil.GetExtension(e.Name));
                var artifact = RebuildableArtifactDetector.Evaluate(e);
                return new OverviewTreemapTileModel(
                    e.Name, e.FullPath, e.EntryId, e.ParentEntryId, e.IsDirectory,
                    e.LogicalSize, e.AllocatedSize, e.FileCount, cat,
                    artifact?.Origin ?? ArtifactOrigin.None,
                    artifact?.BadgeLabel ?? string.Empty,
                    artifact?.RegenerationHint ?? string.Empty,
                    artifact?.SuggestedCommand ?? string.Empty,
                    artifact?.IsStaleBuild ?? false,
                    artifact?.DaysSinceModified);
            })
            .ToList();

        if (extNorm is null && !catFilter.HasValue && dir.AllocatedSize > shownSum)
        {
            var rem = dir.AllocatedSize - shownSum;
            if (tiles.Count == 0 || rem >= dir.AllocatedSize * 0.005)
            {
                var remLabel = rolledUpTail.Count > 0 ? $"Other ({rolledUpTail.Count} smaller items)" : "Other smaller items";
                tiles.Add(new TreemapRawTile(
                    remLabel, dir.FullPath, 0, dir.EntryId, IsDirectory: false,
                    rem, rem, rolledUpTail.Sum(r => r.FileCount), null, StorageCategory.Other, ArtifactOrigin.None,
                    rolledUpTail.Count > 0 ? "OTHER" : string.Empty,
                    rolledUpTail.Count > 0 ? $"Double-click to zoom into all {rolledUpTail.Count} smaller items." : string.Empty,
                    string.Empty, false, null,
                    rolledUpTail.Count > 0 ? rolledUpTail : null));
            }
        }

        _cachedTiles = tiles;
        var scanTime = (scan.CompletedAt ?? scan.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        SummaryText = $"{dir.FullPath}  ·  {PathUtil.FormatBytes(dir.AllocatedSize)} allocated  ·  {dir.FileCount:N0} files  ·  Scan: {scanTime}";
    }

    private async Task LoadFileTypeTilesAsync(ScanSessionInfo scan)
    {
        Breadcrumbs.Clear();
        OnPropertyChanged(nameof(CanGoUp));

        var allExts = (await _stats.GetExtensionUsageAsync(scan.Id, 200))
            .Where(e => e.AllocatedBytes > 0)
            .ToList();
        var tiles = new List<TreemapRawTile>();
        long shownSum = 0;

        foreach (var ext in allExts.Take(30))
        {
            shownSum += ext.AllocatedBytes;
            var label = ext.Extension == "(none)" ? "(no ext)" : "." + ext.Extension;
            var (cat, origin) = ClassifyExtensionColor(ext.Extension);
            tiles.Add(new TreemapRawTile(
                ext.Extension, $"{scan.RootPath} (*{label})", 0, null, IsDirectory: false,
                ext.LogicalBytes, ext.AllocatedBytes, ext.FileCount, null,
                cat, origin, $"{ext.FileCount:N0} files", $"Double-click to search all *{label} files.", string.Empty, false, null));
        }

        var rolledUpExts = allExts.Skip(30)
            .Select(ext =>
            {
                var label = ext.Extension == "(none)" ? "(no ext)" : "." + ext.Extension;
                var (cat, origin) = ClassifyExtensionColor(ext.Extension);
                return new OverviewTreemapTileModel(
                    ext.Extension, $"{scan.RootPath} (*{label})", 0, null, IsDirectory: false,
                    ext.LogicalBytes, ext.AllocatedBytes, ext.FileCount, cat, origin,
                    $"{ext.FileCount:N0} files", $"Double-click to search all *{label} files.", string.Empty, false, null);
            })
            .ToList();

        var rem = scan.TotalAllocatedBytes - shownSum;
        if (rem > 0)
        {
            var remLabel = rolledUpExts.Count > 0 ? $"Other extensions ({rolledUpExts.Count})" : "other extensions";
            tiles.Add(new TreemapRawTile(
                remLabel, scan.RootPath, 0, null, IsDirectory: false,
                rem, rem, rolledUpExts.Sum(r => r.FileCount), null, StorageCategory.Other, ArtifactOrigin.None,
                rolledUpExts.Count > 0 ? "OTHER" : string.Empty,
                rolledUpExts.Count > 0 ? $"Double-click to zoom into all {rolledUpExts.Count} remaining file extensions." : string.Empty,
                string.Empty, false, null,
                rolledUpExts.Count > 0 ? rolledUpExts : null));
        }

        _cachedTiles = tiles;
        var scanTime = (scan.CompletedAt ?? scan.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        SummaryText = $"Top 30 file types on {scan.RootPath}  ·  {PathUtil.FormatBytes(scan.TotalAllocatedBytes)} total allocated  ·  Scan: {scanTime}";
    }

    private async Task LoadDevArtifactTilesAsync(ScanSessionInfo scan)
    {
        Breadcrumbs.Clear();
        OnPropertyChanged(nameof(CanGoUp));

        var matches = await _stats.GetRebuildableArtifactsAsync(scan.Id, minAllocatedBytes: 5L * 1024 * 1024, maxResults: 120);
        _cachedTiles = matches.Select(m => new TreemapRawTile(
            m.Entry.Name, m.Entry.FullPath, m.Entry.EntryId, m.Entry.ParentEntryId, m.Entry.IsDirectory,
            m.Entry.LogicalSize, m.Entry.AllocatedSize, m.Entry.FileCount, m.Entry.ModifiedUtc,
            StorageCategory.DevelopmentTools, m.Origin,
            m.IsStaleBuild ? $"{m.BadgeLabel} · STALE (>3 MO)" : m.BadgeLabel,
            m.RegenerationHint,
            m.SuggestedCommand ?? string.Empty,
            m.IsStaleBuild,
            m.DaysSinceModified)).ToList();

        var total = matches.Sum(m => m.Entry.AllocatedSize);
        var staleCount = matches.Count(m => m.IsStaleBuild);
        var scanTime = (scan.CompletedAt ?? scan.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        SummaryText = $"{PathUtil.FormatBytes(total)} across {matches.Count:N0} dev/re-downloadable items (≥ 5 MB)  ·  {staleCount:N0} stale (> 3 mo)  ·  Scan: {scanTime}";
    }

    private async Task LoadDistributionPanelAsync()
    {
        LegendItems.Clear();
        if (_currentScan is null)
        {
            DonutSlices = [];
            return;
        }

        if (IsFileTypesMode)
        {
            DistributionHeading = "Top File Types";
            var exts = await _stats.GetExtensionUsageAsync(_currentScan.Id, 8);
            var total = Math.Max(1L, exts.Sum(e => e.AllocatedBytes));
            var slices = new List<DonutSlice>();
            for (var i = 0; i < exts.Count; i++)
            {
                var ext = exts[i];
                var brush = GetSliceBrush(i);
                var pct = (double)ext.AllocatedBytes / total * 100.0;
                var label = ext.Extension == "(none)" ? "(none)" : "." + ext.Extension;
                slices.Add(new DonutSlice(label, ext.AllocatedBytes, brush, $"{label}: {PathUtil.FormatBytes(ext.AllocatedBytes)} ({pct:0.0}%)"));
                LegendItems.Add(new DistributionLegendItem(label, PathUtil.FormatBytes(ext.AllocatedBytes), $"{pct:0.0}%", brush));
            }

            DonutSlices = slices;
            DonutTitle = PathUtil.FormatBytes(_currentScan.TotalAllocatedBytes);
            DonutSubtitle = "allocated";
        }
        else
        {
            DistributionHeading = "Storage Categories";
            var cats = await _stats.GetCategoryUsageAsync(_currentScan.Id);
            var total = Math.Max(1L, cats.Sum(c => c.AllocatedBytes));
            var slices = new List<DonutSlice>();
            for (var i = 0; i < cats.Count; i++)
            {
                var c = cats[i];
                var brush = GetCategoryBrush(c.Category);
                var pct = (double)c.AllocatedBytes / total * 100.0;
                var name = c.Category.ToString();
                slices.Add(new DonutSlice(name, c.AllocatedBytes, brush, $"{name}: {PathUtil.FormatBytes(c.AllocatedBytes)} ({pct:0.0}%)"));
                LegendItems.Add(new DistributionLegendItem(name, PathUtil.FormatBytes(c.AllocatedBytes), $"{pct:0.0}%", brush));
            }

            DonutSlices = slices;
            DonutTitle = PathUtil.FormatBytes(_currentScan.TotalAllocatedBytes);
            DonutSubtitle = $"{_currentScan.TotalFiles:N0} files";
        }
    }

    private void RebuildLayout()
    {
        var prevName = SelectedTile?.Name;
        var prevId = SelectedTile?.EntryId;

        TreemapItems.Clear();
        var sourceTiles = IsZoomedIntoOther && _zoomedOtherModels.Count > 0
            ? _zoomedOtherModels.Select(m => new TreemapRawTile(
                m.Name, m.FullPath, m.EntryId, m.ParentEntryId, m.IsDirectory,
                m.LogicalBytes, m.AllocatedBytes, m.FileCount, null,
                m.Category, m.ArtifactOrigin, m.BadgeLabel, m.RegenerationHint,
                m.SuggestedCommand, m.IsStaleBuild, m.DaysSinceModified, m.RolledUpItems)).ToList()
            : _cachedTiles;

        if (sourceTiles.Count == 0 || _currentScan is null || _canvasWidth < 80 || _canvasHeight < 80)
        {
            SelectedTile = null;
            return;
        }

        const double gap = 3.0;
        var totalShown = Math.Max(1L, sourceTiles.Sum(t => t.AllocatedBytes));
        var usedAtScan = Math.Max(1L, (_currentScan.DriveTotalBytes ?? 0) - (_currentScan.DriveFreeBytes ?? 0));

        // Roll up tiny tail items (< 0.5% of view beyond top 18) so small slivers never pile up or overlap.
        var displayTiles = new List<TreemapRawTile>(sourceTiles.Count);
        var rolledUpModels = new List<OverviewTreemapTileModel>();
        long otherAlloc = 0;
        long otherLogical = 0;
        long otherFiles = 0;
        for (var i = 0; i < sourceTiles.Count; i++)
        {
            var t = sourceTiles[i];
            if (i >= 18 && (double)t.AllocatedBytes / totalShown < 0.005)
            {
                otherAlloc += t.AllocatedBytes;
                otherLogical += t.LogicalBytes;
                otherFiles += t.FileCount;
                rolledUpModels.Add(new OverviewTreemapTileModel(
                    t.Name, t.FullPath, t.EntryId, t.ParentEntryId, t.IsDirectory,
                    t.LogicalBytes, t.AllocatedBytes, t.FileCount, t.Category, t.Origin,
                    t.BadgeLabel, t.RegenerationHint, t.SuggestedCommand, t.IsStaleBuild, t.DaysSinceModified));
            }
            else
            {
                displayTiles.Add(t);
            }
        }

        if (rolledUpModels.Count > 0 && otherAlloc > 0)
        {
            var currentFolderPath = Breadcrumbs.Count > 0
                ? (SelectedDrive?.TrimEnd('\\') + "\\" + string.Join("\\", Breadcrumbs.Skip(1).Select(b => b.Name))).TrimEnd('\\')
                : (SelectedDrive ?? string.Empty);
            if (currentFolderPath.EndsWith(':'))
            {
                currentFolderPath += "\\";
            }

            displayTiles.Add(new TreemapRawTile(
                $"Other ({rolledUpModels.Count} small items)",
                currentFolderPath,
                _currentParentEntryId,
                null,
                false,
                otherLogical,
                otherAlloc,
                otherFiles,
                null,
                StorageCategory.Other,
                ArtifactOrigin.None,
                "OTHER",
                $"Double-click to zoom into all {rolledUpModels.Count} smaller items or switch to Table view.",
                string.Empty,
                false,
                null,
                rolledUpModels));
        }

        var rects = SquarifiedTreemap.Layout(displayTiles.Select(t => (double)t.AllocatedBytes).ToList(),
            new TreemapRect(0, 0, _canvasWidth, _canvasHeight));

        TreemapItemViewModel? restored = null;
        for (var i = 0; i < displayTiles.Count; i++)
        {
            var t = displayTiles[i];
            var r = rects[i];
            if (r.Width < 4 || r.Height < 4) continue;

            var (fillKey, borderKey, textKey) = GetPaletteKeys(t.Category, t.Origin);
            var pctUsed = Math.Clamp((double)t.AllocatedBytes / usedAtScan * 100.0, 0, 100);
            var pctView = Math.Clamp((double)t.AllocatedBytes / totalShown * 100.0, 0, 100);
            var caption = !string.IsNullOrWhiteSpace(t.BadgeLabel) ? t.BadgeLabel : t.Category.ToString().ToUpperInvariant();
            var tooltip = $"{t.Name}\n{t.FullPath}\nAllocated: {PathUtil.FormatBytes(t.AllocatedBytes)} ({pctView:0.0}% of view, {pctUsed:0.0}% of used)\nLogical: {PathUtil.FormatBytes(t.LogicalBytes)}";
            if (!string.IsNullOrWhiteSpace(t.SuggestedCommand)) tooltip += $"\nCmd: {t.SuggestedCommand}";

            var vm = new TreemapItemViewModel
            {
                Kind = TreemapItemKind.Tile,
                X = Math.Floor(r.X + gap * 0.5),
                Y = Math.Floor(r.Y + gap * 0.5),
                Width = Math.Max(2, Math.Floor(r.Width - gap)),
                Height = Math.Max(2, Math.Floor(r.Height - gap)),
                Name = t.Name,
                FullPath = t.FullPath,
                SizeText = PathUtil.FormatBytes(t.AllocatedBytes),
                CaptionText = caption,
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
                ArtifactOrigin = t.Origin,
                FillKey = fillKey,
                BorderKey = borderKey,
                TextKey = textKey
            };

            if (prevId.HasValue && vm.EntryId == prevId.Value && vm.Name == prevName)
            {
                vm.IsSelected = true;
                restored = vm;
            }

            TreemapItems.Add(vm);
        }

        SelectedTile = restored ?? TreemapItems.FirstOrDefault();
        if (SelectedTile is not null) SelectedTile.IsSelected = true;
        OnPropertyChanged(nameof(CanDrillSelected));
    }

    private static (StorageCategory Cat, ArtifactOrigin Origin) ClassifyExtensionColor(string ext) => ext.ToLowerInvariant() switch
    {
        "vhdx" or "vhd" or "iso" or "img" => (StorageCategory.DockerWsl, ArtifactOrigin.ContainerVirtualDisk),
        "dll" or "exe" or "sys" or "pdb" => (StorageCategory.Windows, ArtifactOrigin.None),
        "zip" or "7z" or "rar" or "tar" or "gz" or "nupkg" or "whl" => (StorageCategory.DevelopmentTools, ArtifactOrigin.RedownloadableCache),
        "js" or "ts" or "tsx" or "jsx" or "cs" or "py" or "json" or "xml" => (StorageCategory.ProgramFiles, ArtifactOrigin.None),
        _ => (StorageCategory.Users, ArtifactOrigin.None)
    };

    private static (string Fill, string Border, string Text) GetPaletteKeys(StorageCategory cat, ArtifactOrigin origin)
    {
        if (origin is ArtifactOrigin.RedownloadableCache or ArtifactOrigin.DisposableTemp)
            return ("TileCacheFill", "TileCacheBorder", "TileCacheText");
        if (origin is ArtifactOrigin.ReinstallableDependencies or ArtifactOrigin.RebuildableOutput or ArtifactOrigin.ContainerVirtualDisk)
            return ("TileDevFill", "TileDevBorder", "TileDevText");

        return cat switch
        {
            StorageCategory.Windows => ("TileSystemFill", "TileSystemBorder", "TileSystemText"),
            StorageCategory.DockerWsl or StorageCategory.DevelopmentTools => ("TileDevFill", "TileDevBorder", "TileDevText"),
            StorageCategory.Users or StorageCategory.AppData => ("TileUserFill", "TileUserBorder", "TileUserText"),
            StorageCategory.ProgramFiles or StorageCategory.ProgramData => ("TileProgramFill", "TileProgramBorder", "TileProgramText"),
            _ => ("TileOtherFill", "TileOtherBorder", "TileOtherText")
        };
    }

    private static Brush GetCategoryBrush(StorageCategory cat) => cat switch
    {
        StorageCategory.Windows => new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
        StorageCategory.DockerWsl => new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06)),
        StorageCategory.DevelopmentTools => new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)),
        StorageCategory.ProgramFiles => new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
        StorageCategory.ProgramData => new SolidColorBrush(Color.FromRgb(0x4F, 0x46, 0xE5)),
        StorageCategory.AppData => new SolidColorBrush(Color.FromRgb(0x0D, 0x94, 0x88)),
        StorageCategory.Users => new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
        _ => new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
    };

    private static Brush GetSliceBrush(int index)
    {
        Color[] palette =
        [
            Color.FromRgb(0x0B, 0x3D, 0x91),
            Color.FromRgb(0x15, 0x80, 0x3D),
            Color.FromRgb(0xD9, 0x77, 0x06),
            Color.FromRgb(0xB9, 0x1C, 0x1C),
            Color.FromRgb(0x0D, 0x94, 0x88),
            Color.FromRgb(0x4F, 0x46, 0xE5),
            Color.FromRgb(0x64, 0x74, 0x8B),
            Color.FromRgb(0x94, 0xA3, 0xB8)
        ];
        return new SolidColorBrush(palette[index % palette.Length]);
    }

    private sealed record TreemapRawTile(
        string Name,
        string FullPath,
        long EntryId,
        long? ParentEntryId,
        bool IsDirectory,
        long LogicalBytes,
        long AllocatedBytes,
        long FileCount,
        DateTime? ModifiedUtc,
        StorageCategory Category,
        ArtifactOrigin Origin,
        string BadgeLabel,
        string RegenerationHint,
        string SuggestedCommand,
        bool IsStaleBuild,
        int? DaysSinceModified,
        IReadOnlyList<OverviewTreemapTileModel>? RolledUpItems = null);
}
