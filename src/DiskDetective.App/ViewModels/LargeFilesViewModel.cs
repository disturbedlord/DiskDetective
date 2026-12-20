using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed partial class ExtensionBarItem : ObservableObject
{
    public string Extension { get; }
    public string Display { get; }
    public long Bytes { get; }
    public double Percent { get; }

    [ObservableProperty]
    private bool _isSelected;

    public ExtensionBarItem(string extension, string display, long bytes, double percent)
    {
        Extension = extension;
        Display = display;
        Bytes = bytes;
        Percent = percent;
    }
}

public sealed record SearchResultRow(
    EntryView Entry,
    string TypeLabel,
    string RecommendationText,
    string SuggestedCommand,
    bool HasSuggestedCommand,
    bool IsStaleBuild);

public sealed partial class LargeFilesViewModel : ObservableObject
{
    private const int PageSize = 50;

    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IStorageStatisticsService _stats;
    private readonly IScanRepository _scanRepository;
    private readonly INavigationService _navigation;
    private readonly DiskAnalyzerViewModel _analyzerVm;
    private readonly IToastService _toasts;
    private ScanSessionInfo? _currentScan;
    private DateTime? _modifiedBeforeUtc;
    private DateTime? _modifiedAfterUtc;
    private CancellationTokenSource? _loadCts;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasScannedDrive;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _selectedDrive;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _extensionFilter = string.Empty;

    [ObservableProperty]
    private double _minSizeMb;

    [ObservableProperty]
    private string _maxSizeMbText = string.Empty;

    [ObservableProperty]
    private string _selectedScope = "Files Only";

    [ObservableProperty]
    private EntrySortField _selectedSort = EntrySortField.AllocatedSize;

    [ObservableProperty]
    private string _activePreset = "Largest100";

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
    private string _thresholdNote = string.Empty;

    public ObservableCollection<string> ScannedDrives { get; } = new();
    public ObservableCollection<SearchResultRow> Results { get; } = new();
    public ObservableCollection<ExtensionBarItem> TopExtensions { get; } = new();

    public IReadOnlyList<string> ScopeOptions { get; } = ["Files Only", "Folders Only", "Files & Folders"];
    public IReadOnlyList<EntrySortField> SortOptions { get; } = [EntrySortField.AllocatedSize, EntrySortField.LogicalSize, EntrySortField.Modified, EntrySortField.Name];

    public string PageText => $"Page {CurrentPage} of {TotalPages} ({TotalItems:N0} items)";

    public LargeFilesViewModel(
        IDriveDiscoveryService driveDiscovery,
        IStorageStatisticsService stats,
        IScanRepository scanRepository,
        INavigationService navigation,
        DiskAnalyzerViewModel analyzerVm,
        IToastService toasts)
    {
        _driveDiscovery = driveDiscovery;
        _stats = stats;
        _scanRepository = scanRepository;
        _navigation = navigation;
        _analyzerVm = analyzerVm;
        _toasts = toasts;
    }

    partial void OnSelectedDriveChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            CurrentPage = 1;
            _ = LoadDataAsync();
        }
    }

    public async Task OpenWithExtensionAsync(string driveRoot, string extension)
    {
        await LoadDrivesAsync();
        ActivePreset = "Custom";
        _modifiedBeforeUtc = null;
        _modifiedAfterUtc = null;
        SelectedScope = "Files Only";
        ExtensionFilter = extension == "(none)" ? string.Empty : extension;
        MinSizeMb = 0;
        MaxSizeMbText = string.Empty;
        CurrentPage = 1;

        var match = ScannedDrives.FirstOrDefault(d => d.Equals(driveRoot, StringComparison.OrdinalIgnoreCase));
        if (match is not null && SelectedDrive != match)
        {
            SelectedDrive = match;
        }
        else
        {
            await LoadDataAsync();
        }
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
            var displayedPaths = Results.Select(r => r.Entry.FullPath).ToList();
            var pruned = await _scanRepository.ReconcileMissingEntriesAsync(_currentScan.Id, displayedPaths);
            await LoadDataAsync();
            _toasts.Show(
                pruned > 0 ? $"Refreshed — removed {pruned} deleted item(s)." : "Refreshed — all listed items still exist.",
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
            foreach (var d in withScans) ScannedDrives.Add(d);

            HasScannedDrive = ScannedDrives.Count > 0;
            if (!HasScannedDrive)
            {
                Results.Clear();
                TopExtensions.Clear();
                return;
            }

            var target = ScannedDrives.Contains(prev ?? "") ? prev! : ScannedDrives[0];
            if (SelectedDrive != target)
            {
                SelectedDrive = target;
            }
            else
            {
                await LoadDataAsync();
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
    private async Task ApplyPresetAsync(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return;
        ActivePreset = preset;
        _modifiedBeforeUtc = null;
        _modifiedAfterUtc = null;
        SearchText = string.Empty;
        ExtensionFilter = string.Empty;
        MaxSizeMbText = string.Empty;
        CurrentPage = 1;

        switch (preset)
        {
            case "Largest100":
                SelectedScope = "Files Only";
                MinSizeMb = 0;
                SelectedSort = EntrySortField.AllocatedSize;
                break;
            case "Over1GB":
                SelectedScope = "Files Only";
                MinSizeMb = 1024;
                SelectedSort = EntrySortField.AllocatedSize;
                break;
            case "Old6Months":
                SelectedScope = "Files Only";
                MinSizeMb = 1;
                _modifiedBeforeUtc = DateTime.UtcNow.AddMonths(-6);
                SelectedSort = EntrySortField.AllocatedSize;
                break;
            case "Recent7Days":
                SelectedScope = "Files Only";
                MinSizeMb = 1;
                _modifiedAfterUtc = DateTime.UtcNow.AddDays(-7);
                SelectedSort = EntrySortField.Modified;
                break;
            case "StaleBuilds":
            case "RebuildableDev":
                SelectedScope = "Folders Only";
                MinSizeMb = 1;
                break;
        }

        await LoadDataAsync();
    }

    partial void OnExtensionFilterChanged(string value) => UpdateExtensionSelectionHighlights();

    private void UpdateExtensionSelectionHighlights()
    {
        var active = ExtensionFilter?.Trim().TrimStart('.') ?? string.Empty;
        foreach (var item in TopExtensions)
        {
            item.IsSelected = !string.IsNullOrWhiteSpace(active) &&
                              string.Equals(item.Extension.TrimStart('.'), active, StringComparison.OrdinalIgnoreCase);
        }
    }

    [RelayCommand]
    private async Task FilterByExtensionAsync(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return;
        ActivePreset = "Custom";
        _modifiedBeforeUtc = null;
        _modifiedAfterUtc = null;
        SelectedScope = "Files Only";
        ExtensionFilter = extension == "(none)" ? string.Empty : extension;
        UpdateExtensionSelectionHighlights();
        CurrentPage = 1;
        await LoadDataAsync();
    }

    [RelayCommand]
    private async Task ApplyFiltersAsync()
    {
        if (ActivePreset is "StaleBuilds" or "RebuildableDev")
        {
            ActivePreset = "Custom";
        }

        CurrentPage = 1;
        await LoadDataAsync();
    }

    [RelayCommand]
    private async Task ResetFiltersAsync()
    {
        await ApplyPresetAsync("Largest100");
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (CurrentPage > 1)
        {
            CurrentPage--;
            await LoadDataAsync();
        }
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (CurrentPage < TotalPages)
        {
            CurrentPage++;
            await LoadDataAsync();
        }
    }

    [RelayCommand]
    private void OpenContainingFolder(SearchResultRow? row)
    {
        if (row is not null)
        {
            ExplorerLauncher.RevealInExplorer(row.Entry.FullPath);
        }
    }

    [RelayCommand]
    private async Task InspectInAnalyzerAsync(SearchResultRow? row)
    {
        if (row is null || SelectedDrive is null) return;
        var id = row.Entry.IsDirectory ? row.Entry.EntryId : (row.Entry.ParentEntryId ?? row.Entry.EntryId);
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

    private async Task LoadDataAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDrive)) return;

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
            _currentScan = await _stats.GetLatestCompletedScanAsync(SelectedDrive, ct);
            ct.ThrowIfCancellationRequested();
            if (_currentScan is null)
            {
                Results.Clear();
                TopExtensions.Clear();
                ThresholdNote = string.Empty;
                return;
            }

            await LoadTopExtensionsAsync(_currentScan.Id);

            if (ActivePreset is "StaleBuilds" or "RebuildableDev")
            {
                await LoadArtifactPresetAsync(_currentScan);
                return;
            }

            var scanTime = (_currentScan.CompletedAt ?? _currentScan.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            ThresholdNote = _currentScan.LargeFileThresholdBytes > 0
                ? $"Data from scan: {scanTime} · Files < {PathUtil.FormatBytes(_currentScan.LargeFileThresholdBytes)} excluded from individual indexing. Active preset: {ActivePreset}."
                : $"Data from scan: {scanTime} · All files indexed individually. Active preset: {ActivePreset}.";

            bool? isDir = SelectedScope switch
            {
                "Files Only" => false,
                "Folders Only" => true,
                _ => null
            };

            var minBytes = MinSizeMb <= 0 ? 0L : (long)Math.Round(MinSizeMb * 1024.0 * 1024.0);
            long? maxBytes = double.TryParse(MaxSizeMbText?.Trim(), out var maxMb) && maxMb > 0
                ? (long)Math.Round(maxMb * 1024.0 * 1024.0)
                : null;

            var query = new SearchEntriesQuery(
                _currentScan.Id,
                SearchText,
                ExtensionFilter,
                minBytes,
                maxBytes,
                _modifiedBeforeUtc,
                _modifiedAfterUtc,
                isDir,
                SelectedSort,
                Descending: true,
                CurrentPage,
                PageSize);

            var page = await _stats.SearchEntriesAsync(query, ct);
            ct.ThrowIfCancellationRequested();
            TotalItems = page.TotalCount;
            TotalPages = page.TotalPages;
            OnPropertyChanged(nameof(PageText));

            Results.Clear();
            foreach (var e in page.Items)
            {
                var artifact = e.IsDirectory || string.Equals(e.Extension, "vhdx", StringComparison.OrdinalIgnoreCase)
                    ? RebuildableArtifactDetector.Evaluate(e)
                    : null;

                var recText = artifact is null
                    ? string.Empty
                    : (artifact.IsStaleBuild ? $"STALE ({artifact.DaysSinceModified}d) · {artifact.BadgeLabel}" : artifact.BadgeLabel);

                Results.Add(new SearchResultRow(
                    e,
                    e.IsDirectory ? "Folder" : (e.Extension ?? "File"),
                    recText,
                    artifact?.SuggestedCommand ?? string.Empty,
                    !string.IsNullOrWhiteSpace(artifact?.SuggestedCommand),
                    artifact?.IsStaleBuild ?? false));
            }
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

    private async Task LoadArtifactPresetAsync(ScanSessionInfo scan)
    {
        var matches = await _stats.GetRebuildableArtifactsAsync(scan.Id, minAllocatedBytes: 1024L * 1024L, maxResults: 500);
        if (ActivePreset == "StaleBuilds")
        {
            matches = matches.Where(m => m.IsStaleBuild).ToList();
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            matches = matches.Where(m => m.Entry.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                                         m.Ecosystem.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var scanTime = (scan.CompletedAt ?? scan.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var totalBytes = matches.Sum(m => m.Entry.AllocatedSize);
        ThresholdNote = ActivePreset == "StaleBuilds"
            ? $"Data from scan: {scanTime} · Showing {matches.Count:N0} stale build/dependency folder(s) unused > 3 mo totalling {PathUtil.FormatBytes(totalBytes)}."
            : $"Data from scan: {scanTime} · Showing {matches.Count:N0} re-downloadable & rebuildable items totalling {PathUtil.FormatBytes(totalBytes)} (≥ 1 MB).";

        TotalItems = matches.Count;
        TotalPages = 1;
        CurrentPage = 1;
        OnPropertyChanged(nameof(PageText));

        Results.Clear();
        foreach (var m in matches)
        {
            var rec = m.IsStaleBuild
                ? $"STALE ({m.DaysSinceModified}d) · {m.BadgeLabel}"
                : $"{m.Ecosystem} · {m.BadgeLabel}";

            Results.Add(new SearchResultRow(
                m.Entry,
                m.Entry.IsDirectory ? "Folder" : (m.Entry.Extension ?? "File"),
                rec,
                m.SuggestedCommand ?? string.Empty,
                !string.IsNullOrWhiteSpace(m.SuggestedCommand),
                m.IsStaleBuild));
        }
    }

    private async Task LoadTopExtensionsAsync(long scanId)
    {
        TopExtensions.Clear();
        var exts = await _stats.GetExtensionUsageAsync(scanId, 10);
        var max = exts.Count > 0 ? Math.Max(1L, exts.Max(e => e.AllocatedBytes)) : 1L;
        foreach (var e in exts)
        {
            var label = e.Extension == "(none)" ? "(none)" : "." + e.Extension;
            TopExtensions.Add(new ExtensionBarItem(e.Extension, $"{label} · {PathUtil.FormatBytes(e.AllocatedBytes)}", e.AllocatedBytes, (double)e.AllocatedBytes / max * 100.0));
        }

        UpdateExtensionSelectionHighlights();
    }
}
