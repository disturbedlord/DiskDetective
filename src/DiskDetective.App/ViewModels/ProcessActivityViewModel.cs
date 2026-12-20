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
    private readonly IToastService _toasts;
    private readonly IUiDispatcher _dispatcher;

    [ObservableProperty]
    private bool _isLiveTab = true;

    [ObservableProperty]
    private bool _isHistoryTab;

    [ObservableProperty]
    private bool _isTreemapView;

    [ObservableProperty]
    private bool _isTableView = true;

    [ObservableProperty]
    private string _selectedWindow = "15 min";

    [ObservableProperty]
    private string _selectedMetric = "Bytes Written";

    [ObservableProperty]
    private ProcessTreemapItemViewModel? _selectedTreemapTile;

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
    public string[] WindowOptions { get; } = ["15 min", "1 hr", "24 hr"];
    public string[] MetricOptions { get; } = ["Bytes Written", "Net Disk Growth"];

    public ProcessActivityViewModel(
        IProcessActivityService service,
        IToastService toasts,
        IUiDispatcher dispatcher)
    {
        _service = service;
        _toasts = toasts;
        _dispatcher = dispatcher;

        ApplyStatus(_service.Status);
        _service.StatusChanged += OnStatusChanged;
        _service.ActivityUpdated += OnActivityUpdated;
    }

    partial void OnSearchTextChanged(string value) => RefreshLiveList();
    partial void OnSelectedWindowChanged(string value) => RefreshLiveList();
    partial void OnSelectedMetricChanged(string value) => RebuildProcessTreemap();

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
        TreemapItems.Clear();
        SelectedTreemapTile = null;
        if (Processes.Count == 0 || _treemapWidth < 80 || _treemapHeight < 80)
        {
            return;
        }

        const long rollupThreshold = 1024L * 1024L; // 1 MiB
        var hasLarge = Processes.Any(p => p.BytesWritten >= rollupThreshold);
        var major = hasLarge ? Processes.Where(p => p.BytesWritten >= rollupThreshold).Take(12).ToList() : Processes.Take(12).ToList();
        var otherBytes = hasLarge ? Processes.Where(p => p.BytesWritten < rollupThreshold).Sum(p => p.BytesWritten) : 0L;

        var groupEntries = major.Select(p => (Label: $"{p.ProcessName} (PID {p.ProcessId})", Bytes: Math.Max(1L, p.BytesWritten), Row: (ProcessActivityRowViewModel?)p)).ToList();
        if (otherBytes > 0)
        {
            groupEntries.Add(("Other processes (< 1 MB)", otherBytes, null));
        }

        var groupWeights = groupEntries.Select(g => (double)g.Bytes).ToList();
        var totalBytes = groupWeights.Sum();
        var groupRects = SquarifiedTreemap.Layout(groupWeights, new TreemapRect(0, 0, _treemapWidth, _treemapHeight));

        for (var i = 0; i < groupEntries.Count; i++)
        {
            var g = groupEntries[i];
            var r = groupRects[i];
            if (r.Width < 12 || r.Height < 12)
            {
                continue;
            }

            const double headerH = 18;
            var pct = totalBytes > 0 ? g.Bytes / totalBytes * 100.0 : 0;
            TreemapItems.Add(new ProcessTreemapItemViewModel
            {
                IsGroupHeader = true,
                X = r.X + 2,
                Y = r.Y + 1,
                Width = Math.Max(0, r.Width - 4),
                Height = headerH,
                Name = $"{g.Label} · {Math.Round(pct):0}%"
            });

            var innerBounds = new TreemapRect(r.X + 2, r.Y + headerH, Math.Max(0, r.Width - 4), Math.Max(0, r.Height - headerH - 2));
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

            if (g.Row is not null && g.Row.Model.AssociatedDirectories.Count > 0)
            {
                var dirs = g.Row.Model.AssociatedDirectories.Take(6).ToList();
                var dWeights = Enumerable.Range(0, dirs.Count).Select(idx => (double)(dirs.Count - idx)).ToList();
                var dSum = dWeights.Sum();
                var dRects = SquarifiedTreemap.Layout(dWeights, innerBounds);
                for (var j = 0; j < dirs.Count; j++)
                {
                    var dr = dRects[j];
                    if (dr.Width < 3 || dr.Height < 3) continue;
                    var dirName = System.IO.Path.GetFileName(dirs[j].TrimEnd('\\'));
                    if (string.IsNullOrWhiteSpace(dirName)) dirName = dirs[j];
                    var share = dSum > 0 ? dWeights[j] / dSum * 100.0 : 0;
                    TreemapItems.Add(new ProcessTreemapItemViewModel
                    {
                        IsGroupHeader = false,
                        X = dr.X + 1,
                        Y = dr.Y + 1,
                        Width = Math.Max(0, dr.Width - 2),
                        Height = Math.Max(0, dr.Height - 2),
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
                TreemapItems.Add(new ProcessTreemapItemViewModel
                {
                    IsGroupHeader = false,
                    X = innerBounds.X + 1,
                    Y = innerBounds.Y + 1,
                    Width = Math.Max(0, innerBounds.Width - 2),
                    Height = Math.Max(0, innerBounds.Height - 2),
                    Name = g.Row?.ProcessName ?? g.Label,
                    SizeText = PathUtil.FormatBytes(g.Bytes),
                    ShareText = $"{Math.Round(pct):0}% of window · {g.Row?.ConfidenceLabel ?? "ROLLED UP"}",
                    TooltipText = $"{g.Label}\n{PathUtil.FormatBytes(g.Bytes)} ({rateText})",
                    ProcessRow = g.Row,
                    TargetPath = g.Row?.Model.ExecutablePath,
                    WriteRateText = rateText,
                    MetricSummaryText = metricText,
                    FillKey = fillKey,
                    BorderKey = borderKey,
                    TextKey = textKey
                });
            }
        }

        var firstTile = TreemapItems.FirstOrDefault(t => t.IsTile);
        if (firstTile is not null)
        {
            SelectTreemapTile(firstTile);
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
