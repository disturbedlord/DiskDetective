using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed record AnalyzerEntryRow(
    EntryView Entry,
    string TypeGlyph,
    string AllocatedDisplay,
    string AllocatedTooltip,
    double DriveUsedPercent,
    string FlagsDisplay,
    bool CanNavigate);

public sealed partial class DiskAnalyzerViewModel : ObservableObject
{
    private const int PageSize = 50;

    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IStorageStatisticsService _stats;
    private readonly IScanRepository _scanRepository;
    private readonly IAiFolderAdvisorService _aiAdvisor;
    private readonly IToastService _toasts;
    private ScanSessionInfo? _currentScan;
    private long _currentParentEntryId;
    private long? _pendingEntryId;
    private bool _suppressFilterReload;
    private CancellationTokenSource? _driveCts;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasScannedDrive;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _selectedDrive;

    [ObservableProperty]
    private EntrySortField _selectedSort = EntrySortField.AllocatedSize;

    [ObservableProperty]
    private bool _sortDescending = true;

    [ObservableProperty]
    private bool _showRebuildableOnly;

    [ObservableProperty]
    private string _scanTimestampText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPreviousPage))]
    [NotifyPropertyChangedFor(nameof(CanNextPage))]
    private int _currentPage = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPreviousPage))]
    [NotifyPropertyChangedFor(nameof(CanNextPage))]
    private int _totalPages = 1;

    public bool CanPreviousPage => TotalPages > 1 && CurrentPage > 1;
    public bool CanNextPage => TotalPages > 1 && CurrentPage < TotalPages;

    [ObservableProperty]
    private long _totalItems;

    [ObservableProperty]
    private string _smallFilesSummary = string.Empty;

    [ObservableProperty]
    private string _currentPath = string.Empty;

    [ObservableProperty]
    private AnalyzerEntryRow? _selectedRow;

    public ObservableCollection<string> ScannedDrives { get; } = new();
    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = new();
    public ObservableCollection<AnalyzerEntryRow> Entries { get; } = new();

    public IReadOnlyList<EntrySortField> SortFields { get; } = Enum.GetValues<EntrySortField>();

    public string SortDirectionText => SortDescending ? "Desc" : "Asc";
    public string PageText => $"Page {CurrentPage} of {TotalPages} ({TotalItems:N0} items)";

    public DiskAnalyzerViewModel(
        IDriveDiscoveryService driveDiscovery,
        IStorageStatisticsService stats,
        IScanRepository scanRepository,
        IAiFolderAdvisorService aiAdvisor,
        IToastService toasts)
    {
        _driveDiscovery = driveDiscovery;
        _stats = stats;
        _scanRepository = scanRepository;
        _aiAdvisor = aiAdvisor;
        _toasts = toasts;
    }

    [RelayCommand]
    private void AskAi(AnalyzerEntryRow? row)
    {
        var target = row ?? SelectedRow;
        if (target is null)
        {
            return;
        }

        var samples = new List<string>();
        if (target.Entry.IsDirectory)
        {
            try
            {
                foreach (var child in System.IO.Directory.EnumerateFileSystemEntries(target.Entry.FullPath).Take(10))
                {
                    samples.Add(System.IO.Path.GetFileName(child));
                }
            }
            catch
            {
            }
        }

        var req = new AiFolderAdviceRequest(
            target.Entry.FullPath,
            target.Entry.Name,
            target.Entry.IsDirectory,
            target.Entry.AllocatedSize,
            target.Entry.FileCount,
            target.Entry.ModifiedUtc,
            samples);

        var dlg = new Views.AskAiDialogWindow(_aiAdvisor, req)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        dlg.ShowDialog();
    }

    partial void OnSelectedDriveChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            _ = LoadDriveRootAsync(value);
        }
    }

    partial void OnSelectedSortChanged(EntrySortField value)
    {
        CurrentPage = 1;
        _ = LoadPageAsync();
    }

    partial void OnSortDescendingChanged(bool value)
    {
        OnPropertyChanged(nameof(SortDirectionText));
        CurrentPage = 1;
        _ = LoadPageAsync();
    }

    partial void OnShowRebuildableOnlyChanged(bool value)
    {
        if (_suppressFilterReload)
        {
            return;
        }

        CurrentPage = 1;
        _ = LoadPageAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_currentScan is null)
        {
            await LoadDrivesAsync();
            return;
        }

        IsLoading = true;
        try
        {
            var displayedPaths = Entries.Select(e => e.Entry.FullPath).ToList();
            var pruned = await _scanRepository.ReconcileMissingEntriesAsync(_currentScan.Id, displayedPaths);
            await LoadPageAsync();
            _toasts.Show(
                pruned > 0 ? $"Refreshed — removed {pruned} deleted item(s)." : "Refreshed — current folder matches disk.",
                pruned > 0 ? ToastLevel.Success : ToastLevel.Info);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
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
                Entries.Clear();
                Breadcrumbs.Clear();
                SmallFilesSummary = string.Empty;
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

    public async Task OpenAtEntryAsync(string driveRoot, long entryId)
    {
        _pendingEntryId = entryId;
        await LoadDrivesAsync();

        var match = ScannedDrives.FirstOrDefault(d => d.Equals(driveRoot, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            if (SelectedDrive != match)
            {
                SelectedDrive = match;
            }
            else
            {
                await LoadDriveRootAsync(match);
            }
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
            var scan = await _stats.GetLatestCompletedScanAsync(rootPath, ct);
            ct.ThrowIfCancellationRequested();
            if (scan is null)
            {
                HasScannedDrive = false;
                Entries.Clear();
                Breadcrumbs.Clear();
                return;
            }

            _currentScan = scan;
            ScanTimestampText = $"Data from scan: {(scan.CompletedAt ?? scan.StartedAt).ToLocalTime():yyyy-MM-dd HH:mm}";
            HasScannedDrive = true;
            if (_pendingEntryId.HasValue)
            {
                _currentParentEntryId = _pendingEntryId.Value;
                _pendingEntryId = null;
                CurrentPage = 1;
                await LoadPageAsync();
                return;
            }

            var root = await _stats.GetRootEntryAsync(scan.Id, ct);
            ct.ThrowIfCancellationRequested();
            if (root is not null)
            {
                _currentParentEntryId = root.EntryId;
                CurrentPage = 1;
                await LoadPageAsync();
            }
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

    [RelayCommand]
    private void ToggleRebuildableFilter() => ShowRebuildableOnly = !ShowRebuildableOnly;

    [RelayCommand]
    private async Task OpenEntryAsync(AnalyzerEntryRow? row)
    {
        if (row is null || !row.CanNavigate)
        {
            return;
        }

        if (ShowRebuildableOnly)
        {
            var targetId = row.Entry.IsDirectory ? row.Entry.EntryId : (row.Entry.ParentEntryId ?? row.Entry.EntryId);
            _currentParentEntryId = targetId;
            _suppressFilterReload = true;
            try
            {
                ShowRebuildableOnly = false;
            }
            finally
            {
                _suppressFilterReload = false;
            }

            CurrentPage = 1;
            await LoadPageAsync();
            return;
        }

        _currentParentEntryId = row.Entry.EntryId;
        CurrentPage = 1;
        await LoadPageAsync();
    }

    [RelayCommand]
    private async Task NavigateBreadcrumbAsync(BreadcrumbItem? crumb)
    {
        if (crumb is null)
        {
            return;
        }

        _currentParentEntryId = crumb.EntryId;
        CurrentPage = 1;
        await LoadPageAsync();
    }

    [RelayCommand]
    private void ToggleSortDirection() => SortDescending = !SortDescending;

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (CurrentPage > 1)
        {
            CurrentPage--;
            await LoadPageAsync();
        }
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (CurrentPage < TotalPages)
        {
            CurrentPage++;
            await LoadPageAsync();
        }
    }

    [RelayCommand]
    private void OpenInExplorer(AnalyzerEntryRow? row)
    {
        var path = row?.Entry.FullPath ?? CurrentPath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            ExplorerLauncher.RevealInExplorer(path);
        }
    }

    private async Task LoadPageAsync()
    {
        if (_currentScan is null || _currentParentEntryId <= 0)
        {
            return;
        }

        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var usedAtScan = Math.Max(1L, (_currentScan.DriveTotalBytes ?? 0) - (_currentScan.DriveFreeBytes ?? 0));

            if (ShowRebuildableOnly)
            {
                CurrentPath = $"{SelectedDrive} (Re-downloadable & Rebuildable)";
                Breadcrumbs.Clear();
                var matches = await _stats.GetRebuildableArtifactsAsync(_currentScan.Id, minAllocatedBytes: 1024L * 1024L, maxResults: 500);
                TotalItems = matches.Count;
                TotalPages = 1;
                CurrentPage = 1;
                OnPropertyChanged(nameof(PageText));

                var totalFound = matches.Sum(m => m.Entry.AllocatedSize);
                SmallFilesSummary = $"Showing {matches.Count:N0} detected re-downloadable/rebuildable items totalling {PathUtil.FormatBytes(totalFound)} (read-only view; double-click to inspect in folder tree).";

                Entries.Clear();
                foreach (var m in matches)
                {
                    var e = m.Entry;
                    var allocDisplay = e.AllocatedSource switch
                    {
                        AllocatedSizeSource.Unavailable => "n/a",
                        AllocatedSizeSource.Estimated => PathUtil.FormatBytes(e.AllocatedSize) + " ≈",
                        _ => PathUtil.FormatBytes(e.AllocatedSize)
                    };
                    var pct = Math.Clamp((double)e.AllocatedSize / usedAtScan * 100.0, 0, 100);
                    Entries.Add(new AnalyzerEntryRow(
                        e,
                        e.IsDirectory ? "📁" : "💿",
                        allocDisplay,
                        m.RegenerationHint,
                        pct,
                        $"{m.Ecosystem} · {m.BadgeLabel}",
                        CanNavigate: e.IsDirectory || e.ParentEntryId.HasValue));
                }

                return;
            }

            var currentDir = await _stats.GetEntryAsync(_currentScan.Id, _currentParentEntryId);
            CurrentPath = currentDir?.FullPath ?? string.Empty;

            var crumbs = await _stats.GetBreadcrumbAsync(_currentScan.Id, _currentParentEntryId);
            Breadcrumbs.Clear();
            foreach (var c in crumbs)
            {
                Breadcrumbs.Add(c);
            }

            var page = await _stats.GetChildrenAsync(_currentScan.Id, _currentParentEntryId, SelectedSort, SortDescending, CurrentPage, PageSize);
            TotalItems = page.TotalCount;
            TotalPages = page.TotalPages;
            OnPropertyChanged(nameof(PageText));

            Entries.Clear();
            foreach (var e in page.Items)
            {
                var allocDisplay = e.AllocatedSource switch
                {
                    AllocatedSizeSource.Unavailable => "n/a",
                    AllocatedSizeSource.Estimated => PathUtil.FormatBytes(e.AllocatedSize) + " ≈",
                    _ => PathUtil.FormatBytes(e.AllocatedSize)
                };

                var allocTooltip = e.AllocatedSource switch
                {
                    AllocatedSizeSource.Unavailable => "Allocated size unavailable.",
                    AllocatedSizeSource.Estimated => "Estimated from cluster size (or 0 for cloud placeholders).",
                    _ => "Exact compressed/sparse allocated size via GetCompressedFileSizeW."
                };

                var pct = e.AllocatedSource == AllocatedSizeSource.Unavailable
                    ? 0
                    : Math.Clamp((double)e.AllocatedSize / usedAtScan * 100.0, 0, 100);

                var canNav = e.IsDirectory &&
                             (e.Flags & (EntryFlags.ReparsePointNotTraversed | EntryFlags.Excluded)) == 0;

                Entries.Add(new AnalyzerEntryRow(
                    e,
                    e.IsDirectory ? "📁" : "📄",
                    allocDisplay,
                    allocTooltip,
                    pct,
                    FormatFlags(e.Flags),
                    canNav));
            }

            // Compute omitted small files summary for the current directory
            if (currentDir is not null && _currentScan.LargeFileThresholdBytes > 0)
            {
                var listed = await _stats.GetListedFileStatsAsync(_currentScan.Id, currentDir.EntryId);
                var omittedCount = Math.Max(0, currentDir.DirectFileCount - listed.Count);
                var omittedBytes = Math.Max(0, currentDir.DirectFileBytes - listed.LogicalBytes);
                SmallFilesSummary = omittedCount > 0
                    ? $"This folder also directly contains {omittedCount:N0} file(s) smaller than {PathUtil.FormatBytes(_currentScan.LargeFileThresholdBytes)} totalling {PathUtil.FormatBytes(omittedBytes)} (not listed individually)."
                    : string.Empty;
            }
            else
            {
                SmallFilesSummary = string.Empty;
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

    private static string FormatFlags(EntryFlags flags)
    {
        if (flags == EntryFlags.None) return string.Empty;
        var parts = new List<string>();
        if (flags.HasFlag(EntryFlags.ReparsePointNotTraversed)) parts.Add("Not traversed (junction/link)");
        if (flags.HasFlag(EntryFlags.AccessDenied)) parts.Add("Access denied – partial");
        else if (flags.HasFlag(EntryFlags.Incomplete)) parts.Add("Partial");
        if (flags.HasFlag(EntryFlags.CloudPlaceholder)) parts.Add("Cloud-only");
        if (flags.HasFlag(EntryFlags.HardLinkDuplicate)) parts.Add("Hard-link duplicate");
        if (flags.HasFlag(EntryFlags.Excluded)) parts.Add("Excluded");
        if (flags.HasFlag(EntryFlags.EmptyDirectory)) parts.Add("Empty");
        return string.Join(", ", parts);
    }
}
