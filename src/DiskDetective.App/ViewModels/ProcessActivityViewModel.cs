using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed class ProcessActivityRowViewModel
{
    public ProcessActivitySummary Model { get; }
    public int ProcessId => Model.ProcessId;
    public string ProcessName => Model.ProcessName;
    public string ExecutablePath => string.IsNullOrWhiteSpace(Model.ExecutablePath) ? "Unavailable (protected or exited process)" : Model.ExecutablePath;
    public bool HasExecutablePath => !string.IsNullOrWhiteSpace(Model.ExecutablePath);
    public long BytesWritten => Model.BytesWritten;
    public string BytesWrittenText => PathUtil.FormatBytes(Model.BytesWritten);
    public long WriteOperations => Model.WriteOperations;
    public string WriteOperationsText => Model.WriteOperations.ToString("N0");
    public int FilesWrittenCount => Model.FilesWrittenCount;
    public string PrimaryLocation => string.IsNullOrWhiteSpace(Model.PrimaryLocation)
        ? (Model.Confidence == AttributionConfidence.High ? "—" : "Requires Admin (ETW)")
        : Model.PrimaryLocation;
    public string WindowText => Model.MonitoringWindow.TotalSeconds < 60
        ? $"{Math.Max(1, (int)Model.MonitoringWindow.TotalSeconds)}s"
        : $"{Model.MonitoringWindow.TotalMinutes:0.0}m";
    public string ConfidenceLabel => Model.Confidence.ToString().ToUpperInvariant();
    public string AttributionSource => Model.AttributionSource;
    public bool HasAssociatedDirectories => Model.AssociatedDirectories.Count > 0;
    public bool HasRecentFiles => Model.RecentFiles.Count > 0;

    public Brush BadgeBg => DriveCardItemViewModel.LookupBrush(Model.Confidence switch
    {
        AttributionConfidence.High => "BadgeGreenBg",
        AttributionConfidence.Medium => "BadgeAmberBg",
        _ => "BgCardAlt"
    });

    public Brush BadgeFg => DriveCardItemViewModel.LookupBrush(Model.Confidence switch
    {
        AttributionConfidence.High => "BadgeGreenText",
        AttributionConfidence.Medium => "BadgeAmberText",
        _ => "TextSecondary"
    });

    public ProcessActivityRowViewModel(ProcessActivitySummary model) => Model = model;
}

public sealed class ProcessHistoryRowViewModel
{
    public ProcessActivityHistoryRow Model { get; }
    public DateTimeOffset Timestamp => Model.Timestamp;
    public string TimeText => Model.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public int ProcessId => Model.ProcessId;
    public string ProcessName => Model.ProcessName;
    public long BytesWritten => Model.BytesWritten;
    public string BytesWrittenText => PathUtil.FormatBytes(Model.BytesWritten);
    public long WriteOperations => Model.WriteOperations;
    public string WriteOperationsText => Model.WriteOperations.ToString("N0");
    public string PrimaryLocation => string.IsNullOrWhiteSpace(Model.PrimaryLocation) ? "—" : Model.PrimaryLocation;
    public string ConfidenceLabel => Model.Confidence.ToString().ToUpperInvariant();
    public string Source => Model.Source;

    public ProcessHistoryRowViewModel(ProcessActivityHistoryRow model) => Model = model;
}

public sealed partial class ProcessTreemapItemViewModel : ObservableObject
{
    public bool IsGroupHeader { get; init; }
    public bool IsTile => !IsGroupHeader;
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public string Name { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string ShareText { get; init; } = string.Empty;
    public string TooltipText { get; init; } = string.Empty;
    public ProcessActivityRowViewModel? ProcessRow { get; init; }
    public System.Collections.Generic.IReadOnlyList<ProcessActivityRowViewModel>? RolledUpProcesses { get; init; }
    public bool IsOtherRollup => RolledUpProcesses is { Count: > 0 };
    public int RolledUpCount => RolledUpProcesses?.Count ?? 0;
    public string ZoomButtonText => $"Zoom into Other ({RolledUpCount})";
    public string? TargetPath { get; init; }
    public string WriteRateText { get; init; } = string.Empty;
    public string MetricSummaryText { get; init; } = string.Empty;
    public bool ShowLabels => Width >= 64 && Height >= 44;
    public bool ShowShare => Width >= 90 && Height >= 54;
    public string FillKey { get; init; } = "TileDevFill";
    public string BorderKey { get; init; } = "TileDevBorder";
    public string TextKey { get; init; } = "TileDevText";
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
}

public sealed partial class ProcessActivityViewModel : ObservableObject
{
    private readonly IProcessActivityService _service;
    private readonly ISettingsService _settingsService;
    private readonly IToastService _toasts;
    private readonly IUiDispatcher _dispatcher;
    private readonly int _currentPid = Environment.ProcessId;

    [ObservableProperty]
    private bool _isLiveTab = true;

    [ObservableProperty]
    private bool _isHistoryTab;

    [ObservableProperty]
    private bool _isTreemapView = true;

    [ObservableProperty]
    private bool _isTableView;

    [ObservableProperty]
    private string _selectedWindow = "15 min";

    [ObservableProperty]
    private string _selectedMetric = "Bytes Written";

    [ObservableProperty]
    private ProcessTreemapItemViewModel? _selectedTreemapTile;

    [ObservableProperty]
    private bool _isZoomedIntoOther;

    [ObservableProperty]
    private string _otherZoomBreadcrumbTitle = string.Empty;

    [ObservableProperty]
    private bool _isOtherTreemapView = true;

    [ObservableProperty]
    private bool _isOtherTableView;

    public bool ShowProcessTreemapCanvas => !IsZoomedIntoOther || IsOtherTreemapView;
    public bool ShowProcessOtherTable => IsZoomedIntoOther && IsOtherTableView;

    private readonly System.Collections.Generic.Stack<(string Title, System.Collections.Generic.List<ProcessActivityRowViewModel> Processes)> _otherZoomStack = new();
    private System.Collections.Generic.List<ProcessActivityRowViewModel> _zoomedOtherProcesses = new();
    private double _treemapWidth = 900;
    private double _treemapHeight = 320;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isStopped = true;

    [ObservableProperty]
    private bool _isElevated;

    [ObservableProperty]
    private bool _showElevateButton = true;

    [ObservableProperty]
    private string _engineNameText = "Process I/O Counters";

    [ObservableProperty]
    private string _confidenceSummaryText = "MEDIUM (I/O Counters)";

    [ObservableProperty]
    private string _totalBytesWrittenText = "0 B";

    [ObservableProperty]
    private string _activeWritersText = "0";

    [ObservableProperty]
    private string _limitationNote = string.Empty;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private ProcessActivityRowViewModel? _selectedProcess;

    public ObservableCollection<ProcessActivityRowViewModel> Processes { get; } = new();
    public ObservableCollection<ProcessHistoryRowViewModel> History { get; } = new();
    public ObservableCollection<ProcessTreemapItemViewModel> TreemapItems { get; } = new();
    public ObservableCollection<ProcessActivityRowViewModel> ZoomedOtherProcesses { get; } = new();
    public string[] WindowOptions { get; } = ["15 min", "1 hr", "24 hr"];
    public string[] MetricOptions { get; } = ["Bytes Written", "Net Disk Growth"];

    public ProcessActivityViewModel(
        IProcessActivityService service,
        ISettingsService settingsService,
        IToastService toasts,
        IUiDispatcher dispatcher)
    {
        _service = service;
        _settingsService = settingsService;
        _toasts = toasts;
        _dispatcher = dispatcher;

        ApplyStatus(_service.Status);
        _service.StatusChanged += OnStatusChanged;
        _service.ActivityUpdated += OnActivityUpdated;
    }

    partial void OnSearchTextChanged(string value) => RefreshLiveList();
    partial void OnSelectedWindowChanged(string value) => RefreshLiveList();
    partial void OnSelectedMetricChanged(string value) => RebuildProcessTreemap();

    partial void OnIsZoomedIntoOtherChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowProcessTreemapCanvas));
        OnPropertyChanged(nameof(ShowProcessOtherTable));
    }

    partial void OnIsOtherTreemapViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowProcessTreemapCanvas));
        OnPropertyChanged(nameof(ShowProcessOtherTable));
    }

    partial void OnIsOtherTableViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowProcessTreemapCanvas));
        OnPropertyChanged(nameof(ShowProcessOtherTable));
    }

    [RelayCommand]
    private void ZoomIntoOther(ProcessTreemapItemViewModel? tile)
    {
        var target = tile ?? SelectedTreemapTile;
        if (target?.RolledUpProcesses is not { Count: > 0 } rolledUp)
        {
            return;
        }

        if (IsZoomedIntoOther && _zoomedOtherProcesses.Count > 0)
        {
            _otherZoomStack.Push((OtherZoomBreadcrumbTitle, _zoomedOtherProcesses));
        }

        _zoomedOtherProcesses = rolledUp.OrderByDescending(p => p.BytesWritten).ToList();
        var total = _zoomedOtherProcesses.Sum(p => p.BytesWritten);
        var depthPrefix = _otherZoomStack.Count > 0 ? $"Level {_otherZoomStack.Count + 1} · " : string.Empty;
        OtherZoomBreadcrumbTitle = $"{depthPrefix}Other processes · {_zoomedOtherProcesses.Count:N0} processes · {PathUtil.FormatBytes(total)}";
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        IsZoomedIntoOther = true;

        ZoomedOtherProcesses.Clear();
        foreach (var p in _zoomedOtherProcesses)
        {
            ZoomedOtherProcesses.Add(p);
        }

        RebuildProcessTreemap();
    }

    [RelayCommand]
    private void ExitOtherZoom()
    {
        if (_otherZoomStack.Count > 0)
        {
            var (prevTitle, prevProcs) = _otherZoomStack.Pop();
            OtherZoomBreadcrumbTitle = prevTitle;
            _zoomedOtherProcesses = prevProcs;
            ZoomedOtherProcesses.Clear();
            foreach (var p in _zoomedOtherProcesses)
            {
                ZoomedOtherProcesses.Add(p);
            }

            RebuildProcessTreemap();
            return;
        }

        _otherZoomStack.Clear();
        _zoomedOtherProcesses = new();
        ZoomedOtherProcesses.Clear();
        OtherZoomBreadcrumbTitle = string.Empty;
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        IsZoomedIntoOther = false;
        RebuildProcessTreemap();
    }

    [RelayCommand]
    private void ShowOtherTreemapView()
    {
        IsOtherTreemapView = true;
        IsOtherTableView = false;
        RebuildProcessTreemap();
    }

    [RelayCommand]
    private void ShowOtherTableView()
    {
        IsOtherTreemapView = false;
        IsOtherTableView = true;
    }

    [RelayCommand]
    private void ShowTableView()
    {
        IsTableView = true;
        IsTreemapView = false;
    }

    [RelayCommand]
    private void ShowTreemapView()
    {
        IsTableView = false;
        IsTreemapView = true;
        RebuildProcessTreemap();
    }

    [RelayCommand]
    private void SelectTreemapTile(ProcessTreemapItemViewModel? tile)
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

        SelectedTreemapTile = tile;
        if (tile.ProcessRow is not null)
        {
            SelectedProcess = tile.ProcessRow;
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
        if (IsTreemapView)
        {
            RebuildProcessTreemap();
        }
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        ApplyStatus(_service.Status);
        RefreshLiveList();
        if (IsHistoryTab)
        {
            await RefreshHistoryAsync();
        }
    }

    [RelayCommand]
    private void ShowLiveTab()
    {
        IsLiveTab = true;
        IsHistoryTab = false;
        RefreshLiveList();
    }

    [RelayCommand]
    private async Task ShowHistoryTabAsync()
    {
        IsLiveTab = false;
        IsHistoryTab = true;
        await RefreshHistoryAsync();
    }

    [RelayCommand]
    private async Task StartTracingAsync()
    {
        try
        {
            await _service.StartAsync();
            _toasts.Show(
                _service.Status.EtwActive
                    ? "ETW Kernel FileIO process tracing started."
                    : "Process I/O counter tracing started (standard user mode).",
                ToastLevel.Success);
            RefreshLiveList();
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not start process tracing: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private async Task StopTracingAsync()
    {
        await _service.StopAsync();
        _toasts.Show("Process tracing stopped and session deltas persisted.", ToastLevel.Info);
        if (IsHistoryTab)
        {
            await RefreshHistoryAsync();
        }
    }

    [RelayCommand]
    private void ResetSession()
    {
        _service.ResetSession();
        RefreshLiveList();
        _toasts.Show("Cleared current process activity session.", ToastLevel.Info);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        ApplyStatus(_service.Status);
        RefreshLiveList();
        await RefreshHistoryAsync();
    }

    [RelayCommand]
    private void RestartAsAdmin()
    {
        try
        {
            var exe = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(exe))
            {
                _toasts.Show("Unable to locate DiskDetective executable path.", ToastLevel.Error);
                return;
            }

            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            });

            Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            _toasts.Show($"Elevation cancelled or failed: {ex.Message}", ToastLevel.Warning);
        }
    }

    [RelayCommand]
    private void OpenPathInExplorer(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            ExplorerLauncher.RevealInExplorer(path);
        }
    }

    private async Task RefreshHistoryAsync()
    {
        try
        {
            var rows = await _service.GetPersistedHistoryAsync(200);
            History.Clear();
            foreach (var r in rows)
            {
                History.Add(new ProcessHistoryRowViewModel(r));
            }
        }
        catch (Exception ex)
        {
            _toasts.Show($"Failed to load process history: {ex.Message}", ToastLevel.Error);
        }
    }

    private void RefreshLiveList()
    {
        var selectedPid = SelectedProcess?.ProcessId;
        var items = _service.GetLiveProcessActivity(150);

        if (_settingsService.Current.HideSelfFromMonitoring)
        {
            items = items.Where(p =>
                p.ProcessId != _currentPid &&
                !p.ProcessName.Equals("DiskDetective", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            items = items.Where(p =>
                p.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (p.ExecutablePath?.Contains(term, StringComparison.OrdinalIgnoreCase) == true) ||
                (p.PrimaryLocation?.Contains(term, StringComparison.OrdinalIgnoreCase) == true) ||
                p.ProcessId.ToString().Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var cutoff = DateTimeOffset.UtcNow - SelectedWindow switch
        {
            "1 hr" => TimeSpan.FromHours(1),
            "24 hr" => TimeSpan.FromHours(24),
            _ => TimeSpan.FromMinutes(15)
        };
        items = items.Where(p => p.LastSeenUtc >= cutoff).ToList();

        Processes.Clear();
        foreach (var item in items)
        {
            Processes.Add(new ProcessActivityRowViewModel(item));
        }

        if (selectedPid.HasValue)
        {
            SelectedProcess = Processes.FirstOrDefault(p => p.ProcessId == selectedPid.Value) ?? Processes.FirstOrDefault();
        }
        else if (SelectedProcess is null && Processes.Count > 0)
        {
            SelectedProcess = Processes[0];
        }

        if (IsTreemapView)
        {
            RebuildProcessTreemap();
        }
    }

    private void RebuildProcessTreemap()
    {
        var prevPid = SelectedTreemapTile?.ProcessRow?.ProcessId ?? SelectedProcess?.ProcessId;
        var prevTargetPath = SelectedTreemapTile?.TargetPath;
        var prevName = SelectedTreemapTile?.Name;
        var prevWasRolledUp = SelectedTreemapTile is not null && SelectedTreemapTile.ProcessRow is null;

        TreemapItems.Clear();
        SelectedTreemapTile = null;
        if (Processes.Count == 0 || _treemapWidth < 80 || _treemapHeight < 80)
        {
            return;
        }

        var sourceProcesses = IsZoomedIntoOther && _zoomedOtherProcesses.Count > 0
            ? _zoomedOtherProcesses
            : Processes.ToList();

        const long rollupThreshold = 1024L * 1024L; // 1 MiB
        var allSum = sourceProcesses.Sum(p => Math.Max(0L, p.BytesWritten));
        var minPctBytes = (long)(allSum * 0.02); // Roll up tiny writers (< 2% of window) beyond top entries
        var hasLarge = sourceProcesses.Any(p => p.BytesWritten >= rollupThreshold);

        var major = new System.Collections.Generic.List<ProcessActivityRowViewModel>();
        var rolledUpRows = new System.Collections.Generic.List<ProcessActivityRowViewModel>();
        long otherBytes = 0;
        if (IsZoomedIntoOther)
        {
            major.AddRange(sourceProcesses.Take(18));
            foreach (var extra in sourceProcesses.Skip(18))
            {
                rolledUpRows.Add(extra);
                otherBytes += Math.Max(0L, extra.BytesWritten);
            }
        }
        else
        {
            foreach (var p in sourceProcesses)
            {
                var isTiny = (hasLarge && p.BytesWritten < rollupThreshold) ||
                             (major.Count >= 10) ||
                             (major.Count >= 6 && p.BytesWritten < minPctBytes);
                if (isTiny)
                {
                    rolledUpRows.Add(p);
                    otherBytes += Math.Max(0L, p.BytesWritten);
                }
                else
                {
                    major.Add(p);
                }
            }

            if (major.Count == 0 && sourceProcesses.Count > 0)
            {
                major.AddRange(sourceProcesses.Take(8));
                rolledUpRows.Clear();
                otherBytes = 0;
                foreach (var extra in sourceProcesses.Skip(8))
                {
                    rolledUpRows.Add(extra);
                    otherBytes += Math.Max(0L, extra.BytesWritten);
                }
            }
        }

        var groupEntries = major.Select(p => (
            Label: $"{p.ProcessName} (PID {p.ProcessId})",
            Bytes: Math.Max(1L, p.BytesWritten),
            Row: (ProcessActivityRowViewModel?)p,
            RolledUp: (System.Collections.Generic.IReadOnlyList<ProcessActivityRowViewModel>?)null)).ToList();
        if (otherBytes > 0 && rolledUpRows.Count > 0)
        {
            groupEntries.Add(($"Other processes ({rolledUpRows.Count})", otherBytes, null, rolledUpRows));
        }

        var groupWeights = groupEntries.Select(g => (double)g.Bytes).ToList();
        var totalBytes = groupWeights.Sum();
        var groupRects = SquarifiedTreemap.Layout(groupWeights, new TreemapRect(0, 0, _treemapWidth, _treemapHeight));

        for (var i = 0; i < groupEntries.Count; i++)
        {
            var g = groupEntries[i];
            var r = groupRects[i];
            var rx = Math.Floor(r.X);
            var ry = Math.Floor(r.Y);
            var rw = Math.Floor(r.X + r.Width) - rx;
            var rh = Math.Floor(r.Y + r.Height) - ry;
            if (rw < 8 || rh < 8)
            {
                continue;
            }

            var pct = totalBytes > 0 ? g.Bytes / totalBytes * 100.0 : 0;
            var showHeader = rw >= 56 && rh >= 36;
            double headerH = showHeader ? 18 : 0;

            if (showHeader)
            {
                TreemapItems.Add(new ProcessTreemapItemViewModel
                {
                    IsGroupHeader = true,
                    X = rx + 2,
                    Y = ry + 1,
                    Width = Math.Max(0, rw - 4),
                    Height = headerH,
                    Name = $"{g.Label} · {Math.Round(pct):0}%"
                });
            }

            var innerBounds = new TreemapRect(
                rx + 2,
                ry + headerH + (showHeader ? 0 : 2),
                Math.Max(0, rw - 4),
                Math.Max(0, rh - headerH - (showHeader ? 2 : 4)));
            if (innerBounds.Width < 4 || innerBounds.Height < 4)
            {
                continue;
            }

            var (fillKey, borderKey, textKey) = g.Row?.Model.Confidence switch
            {
                AttributionConfidence.High => ("TileCacheFill", "TileCacheBorder", "TileCacheText"),
                AttributionConfidence.Low => ("TileSystemFill", "TileSystemBorder", "TileSystemText"),
                _ => ("TileDevFill", "TileDevBorder", "TileDevText")
            };

            var mins = g.Row is not null ? Math.Max(1.0 / 60.0, g.Row.Model.MonitoringWindow.TotalMinutes) : 1.0;
            var rateText = $"{PathUtil.FormatBytes((long)(g.Bytes / mins))}/min";
            var metricText = SelectedMetric == "Net Disk Growth"
                ? $"Bytes Written: {PathUtil.FormatBytes(g.Bytes)} · Net Growth: estimated via live watcher deltas"
                : $"Bytes Written: {PathUtil.FormatBytes(g.Bytes)} · Write Ops: {g.Row?.WriteOperationsText ?? "—"}";

            if (g.Row is not null && g.Row.Model.AssociatedDirectories.Count > 0 && innerBounds.Width >= 60 && innerBounds.Height >= 40)
            {
                var dirs = g.Row.Model.AssociatedDirectories.Take(6).ToList();
                var dWeights = Enumerable.Range(0, dirs.Count).Select(idx => (double)(dirs.Count - idx)).ToList();
                var dSum = dWeights.Sum();
                var dRects = SquarifiedTreemap.Layout(dWeights, innerBounds);
                for (var j = 0; j < dirs.Count; j++)
                {
                    var dr = dRects[j];
                    var dx = Math.Floor(dr.X) + 1;
                    var dy = Math.Floor(dr.Y) + 1;
                    var dw = Math.Floor(dr.X + dr.Width) - dx - 1;
                    var dh = Math.Floor(dr.Y + dr.Height) - dy - 1;
                    if (dw < 4 || dh < 4) continue;
                    var dirName = System.IO.Path.GetFileName(dirs[j].TrimEnd('\\'));
                    if (string.IsNullOrWhiteSpace(dirName)) dirName = dirs[j];
                    var share = dSum > 0 ? dWeights[j] / dSum * 100.0 : 0;
                    TreemapItems.Add(new ProcessTreemapItemViewModel
                    {
                        IsGroupHeader = false,
                        X = dx,
                        Y = dy,
                        Width = dw,
                        Height = dh,
                        Name = dirName,
                        SizeText = PathUtil.FormatBytes((long)(g.Bytes * share / 100.0)),
                        ShareText = $"{share:0}% of process writes",
                        TooltipText = $"{g.Label}\n{dirs[j]}\n{PathUtil.FormatBytes(g.Bytes)} ({rateText})",
                        ProcessRow = g.Row,
                        TargetPath = dirs[j],
                        WriteRateText = rateText,
                        MetricSummaryText = metricText,
                        FillKey = fillKey,
                        BorderKey = borderKey,
                        TextKey = textKey
                    });
                }
            }
            else
            {
                var tx = Math.Floor(innerBounds.X) + 1;
                var ty = Math.Floor(innerBounds.Y) + 1;
                var tw = Math.Floor(innerBounds.X + innerBounds.Width) - tx - 1;
                var th = Math.Floor(innerBounds.Y + innerBounds.Height) - ty - 1;
                if (tw < 4 || th < 4) continue;

                TreemapItems.Add(new ProcessTreemapItemViewModel
                {
                    IsGroupHeader = false,
                    X = tx,
                    Y = ty,
                    Width = tw,
                    Height = th,
                    Name = g.Row?.ProcessName ?? g.Label,
                    SizeText = PathUtil.FormatBytes(g.Bytes),
                    ShareText = $"{Math.Round(pct):0}% of window · {g.Row?.ConfidenceLabel ?? "ROLLED UP"}",
                    TooltipText = g.RolledUp is { Count: > 0 }
                        ? $"{g.Label}\n{PathUtil.FormatBytes(g.Bytes)} ({rateText})\nDouble-click to zoom into all {g.RolledUp.Count} processes."
                        : $"{g.Label}\n{PathUtil.FormatBytes(g.Bytes)} ({rateText})",
                    ProcessRow = g.Row,
                    RolledUpProcesses = g.RolledUp,
                    TargetPath = g.Row?.Model.ExecutablePath,
                    WriteRateText = rateText,
                    MetricSummaryText = metricText,
                    FillKey = fillKey,
                    BorderKey = borderKey,
                    TextKey = textKey
                });
            }
        }

        ProcessTreemapItemViewModel? restored = null;
        if (prevWasRolledUp)
        {
            restored = TreemapItems.FirstOrDefault(t =>
                t.IsTile && t.ProcessRow is null &&
                string.Equals(t.Name, prevName, StringComparison.OrdinalIgnoreCase));
        }
        else if (prevPid.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(prevTargetPath))
            {
                restored = TreemapItems.FirstOrDefault(t =>
                    t.IsTile && t.ProcessRow?.ProcessId == prevPid.Value &&
                    string.Equals(t.TargetPath, prevTargetPath, StringComparison.OrdinalIgnoreCase));
            }

            restored ??= TreemapItems.FirstOrDefault(t =>
                t.IsTile && t.ProcessRow?.ProcessId == prevPid.Value);
        }

        var targetTile = restored ?? TreemapItems.FirstOrDefault(t => t.IsTile);
        if (targetTile is not null)
        {
            SelectTreemapTile(targetTile);
        }
    }

    private void ApplyStatus(ProcessTracingStatus status)
    {
        IsRunning = status.State == ProcessTracingState.Running;
        IsStopped = status.State == ProcessTracingState.Stopped;
        IsElevated = status.IsElevated;
        ShowElevateButton = !status.IsElevated;
        EngineNameText = status.EtwActive ? "ETW Kernel FileIO" : "Process I/O Counters";
        ConfidenceSummaryText = status.EtwActive ? "HIGH (Kernel ETW)" : "MEDIUM (I/O Counters)";
        TotalBytesWrittenText = PathUtil.FormatBytes(status.TotalBytesWrittenSession);
        ActiveWritersText = status.ActiveProcessCount.ToString("N0");
        LimitationNote = status.LimitationNote;
    }

    private void OnStatusChanged(object? sender, ProcessTracingStatus status)
    {
        _dispatcher.Post(() => ApplyStatus(status));
    }

    private void OnActivityUpdated(object? sender, EventArgs e)
    {
        _dispatcher.Post(() =>
        {
            ApplyStatus(_service.Status);
            if (IsLiveTab)
            {
                RefreshLiveList();
            }
        });
    }
}
