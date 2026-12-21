using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.Views;

public sealed record TrayFolderItem(string Name, string DirectoryPath, string NetAddedText);

public sealed record TrayDriveItem(string LabelText, string FreeText, double UsedPercent, Brush HealthBrush);

public sealed record TrayTreemapTile(
    double X,
    double Y,
    double Width,
    double Height,
    string Name,
    string DirectoryPath,
    string DeltaText,
    string ShareText,
    string TooltipText,
    Brush FillBrush,
    Brush BorderBrush,
    Brush TextBrush)
{
    public bool ShowLabels => Width >= 60 && Height >= 40;
    public bool ShowShare => Width >= 84 && Height >= 54;
}

public partial class TrayFlyoutWindow : Window
{
    private const double CanvasW = 314;
    private const double CanvasH = 148;

    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IDiskMonitoringService _monitoring;
    private readonly Action<int> _onWindowHoursChanged;
    private readonly Action _openDashboard;
    private readonly Action _exitApp;
    private readonly DispatcherTimer _liveTimer;

    private int _selectedWindowHours;
    private bool _isTreemapMode = true;
    private bool _isRefreshing;
    private bool _refreshQueued;
    private bool _queuedShowLoader;
    private bool _hasFolders;

    public TrayFlyoutWindow(
        IDriveDiscoveryService driveDiscovery,
        IDiskMonitoringService monitoring,
        int initialWindowHours,
        Action<int> onWindowHoursChanged,
        Action openDashboard,
        Action exitApp)
    {
        InitializeComponent();
        _driveDiscovery = driveDiscovery;
        _monitoring = monitoring;
        _selectedWindowHours = initialWindowHours is 1 or 12 or 24 ? initialWindowHours : 24;
        _onWindowHoursChanged = onWindowHoursChanged;
        _openDashboard = openDashboard;
        _exitApp = exitApp;

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _liveTimer.Tick += (_, _) => _ = RefreshDataAsync();

        SizeChanged += (_, _) => PositionNearTray();
        UpdateRangeButtons();
        UpdateModeButtons();
    }

    public async Task ShowNearTrayAsync()
    {
        Opacity = 0;
        Show();
        UpdateLayout();
        PositionNearTray();
        Opacity = 1;
        Activate();

        await RefreshDataAsync();
        PositionNearTray();
        _liveTimer.Start();
    }

    private void PositionNearTray()
    {
        var workArea = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : 280;
        Left = Math.Max(workArea.Left, workArea.Right - w - 8);
        Top = Math.Max(workArea.Top, workArea.Bottom - h - 8);
    }

    private async Task RefreshDataAsync(bool showLoader = false)
    {
        if (_isRefreshing)
        {
            _refreshQueued = true;
            if (showLoader)
            {
                _queuedShowLoader = true;
                RangeLoadingOverlay.IsLoading = true;
            }
            return;
        }

        _isRefreshing = true;
        if (showLoader)
        {
            RangeLoadingOverlay.IsLoading = true;
        }
        try
        {
            var windowHours = _selectedWindowHours;

            // Offload drive discovery + SQLite queries to thread pool so the flyout opens immediately.
            var (readyDrives, rate, top) = await Task.Run(async () =>
            {
                var drives = await _driveDiscovery.GetDrivesAsync().ConfigureAwait(false);
                var ready = drives.Where(d => d.IsReady).ToList();
                var primaryDrive = ready.FirstOrDefault(d => d.RootPath.StartsWith("C", StringComparison.OrdinalIgnoreCase))
                                   ?? ready.FirstOrDefault();
                var growthRate = primaryDrive is not null
                    ? await _monitoring.GetGrowthRateAsync(primaryDrive.RootPath).ConfigureAwait(false)
                    : null;
                var topFolders = (await _monitoring.GetTopGrowingFoldersAsync(null, TimeSpan.FromHours(windowHours), 15).ConfigureAwait(false))
                    .Where(f => f.NetBytesAdded > 0 && System.IO.Directory.Exists(f.DirectoryPath))
                    .Take(10)
                    .ToList();
                return (ready, growthRate, topFolders);
            });

            var driveRows = new List<TrayDriveItem>(readyDrives.Count);
            var worstHealth = DriveHealth.Healthy;

            foreach (var d in readyDrives)
            {
                if (d.Health == DriveHealth.Critical) worstHealth = DriveHealth.Critical;
                else if (d.Health == DriveHealth.Low && worstHealth != DriveHealth.Critical) worstHealth = DriveHealth.Low;

                var dBrushKey = d.Health switch
                {
                    DriveHealth.Critical => "HealthRed",
                    DriveHealth.Low => "HealthAmber",
                    _ => "HealthGreen"
                };
                var label = string.IsNullOrWhiteSpace(d.VolumeLabel)
                    ? d.RootPath.TrimEnd('\\')
                    : $"{d.RootPath.TrimEnd('\\')} {d.VolumeLabel}";

                driveRows.Add(new TrayDriveItem(
                    $"{label}  ({d.UsedPercent:0}%)",
                    $"{PathUtil.FormatBytes(d.FreeBytes)} free",
                    d.UsedPercent,
                    LookupBrush(dBrushKey)));
            }

            DrivesSummaryList.ItemsSource = driveRows;

            var worstBrushKey = worstHealth switch
            {
                DriveHealth.Critical => "HealthRed",
                DriveHealth.Low => "HealthAmber",
                _ => "HealthGreen"
            };
            HealthDot.Fill = LookupBrush(worstBrushKey);

            if (rate is not null)
            {
                HourlyRateText.Text = rate.GrowthLastHourBytes.HasValue
                    ? $"{(rate.GrowthLastHourBytes.Value >= 0 ? "+" : "")}{PathUtil.FormatBytes(rate.GrowthLastHourBytes.Value)}/hr"
                    : (_monitoring.Status.State == MonitoringState.Running ? "Live" : "Paused/Off");
            }

            LiveGrowthHeaderText.Text = "LIVE GROWTH";

            _hasFolders = top.Count > 0;

            var listItems = top.Take(5).Select(f => new TrayFolderItem(
                f.Name,
                f.DirectoryPath,
                (f.NetBytesAdded >= 0 ? "+" : "") + PathUtil.FormatBytes(f.NetBytesAdded))).ToList();
            TopFoldersList.ItemsSource = listItems;

            BuildMiniTreemap(top);
            UpdateContentVisibility();

            ToggleMonitorButton.Content = _monitoring.Status.State == MonitoringState.Running ? "Pause" : "Resume";
        }
        catch
        {
        }
        finally
        {
            _isRefreshing = false;
            if (_refreshQueued)
            {
                var nextLoader = _queuedShowLoader;
                _refreshQueued = false;
                _queuedShowLoader = false;
                _ = RefreshDataAsync(nextLoader);
            }
            else
            {
                RangeLoadingOverlay.IsLoading = false;
            }
        }
    }

    private void BuildMiniTreemap(IReadOnlyList<FolderGrowthStat> folders)
    {
        if (folders.Count == 0)
        {
            MiniTreemapControl.ItemsSource = null;
            return;
        }

        var useBytes = folders.Any(f => f.NetBytesAdded > 0);
        var entries = folders.Take(6).ToList();
        var otherBytes = folders.Skip(6).Sum(f => Math.Max(0, f.NetBytesAdded));
        var otherEvents = folders.Skip(6).Sum(f => f.EventCount);

        var weights = entries.Select(f => (double)Math.Max(1L, useBytes ? Math.Max(0, f.NetBytesAdded) : f.EventCount)).ToList();
        var displayList = entries.Select(f => (f.Name, f.DirectoryPath, Bytes: f.NetBytesAdded, Events: f.EventCount)).ToList();

        if (folders.Count > 6 && ((useBytes && otherBytes > 0) || (!useBytes && otherEvents > 0)))
        {
            weights.Add(useBytes ? otherBytes : otherEvents);
            displayList.Add(($"Other ({folders.Count - 6})", folders[6].DirectoryPath, otherBytes, otherEvents));
        }

        var totalWeight = weights.Sum();
        var rects = SquarifiedTreemap.Layout(weights, new TreemapRect(0, 0, CanvasW, CanvasH));
        var tiles = new List<TrayTreemapTile>(displayList.Count);

        for (var i = 0; i < displayList.Count; i++)
        {
            var r = rects[i];
            if (r.Width < 4 || r.Height < 4)
            {
                continue;
            }

            var item = displayList[i];
            var share = totalWeight > 0 ? Math.Round(weights[i] / totalWeight * 100.0) : 0;
            var deltaText = (item.Bytes >= 0 ? "+" : "") + PathUtil.FormatBytes(item.Bytes);
            var isGrowing = item.Bytes > 0;

            tiles.Add(new TrayTreemapTile(
                Math.Floor(r.X + 1),
                Math.Floor(r.Y + 1),
                Math.Max(2, Math.Floor(r.Width - 2)),
                Math.Max(2, Math.Floor(r.Height - 2)),
                item.Name,
                item.DirectoryPath,
                deltaText,
                $"{share:0}% of live",
                $"{item.DirectoryPath}\n{deltaText} ({item.Events:N0} events) — Click to open in Explorer",
                LookupBrush(isGrowing ? "TileSystemFill" : "TileDevFill"),
                LookupBrush(isGrowing ? "TileSystemBorder" : "TileDevBorder"),
                LookupBrush(isGrowing ? "TileSystemText" : "TileDevText")));
        }

        MiniTreemapControl.ItemsSource = tiles;
    }

    private void UpdateRangeButtons()
    {
        var accent = LookupBrush("AccentBrush");
        var white = Brushes.White;
        var transparent = Brushes.Transparent;
        var muted = LookupBrush("TextSecondary");

        Range1hBtn.Background = _selectedWindowHours == 1 ? accent : transparent;
        Range1hBtn.Foreground = _selectedWindowHours == 1 ? white : muted;
        Range12hBtn.Background = _selectedWindowHours == 12 ? accent : transparent;
        Range12hBtn.Foreground = _selectedWindowHours == 12 ? white : muted;
        Range24hBtn.Background = _selectedWindowHours == 24 ? accent : transparent;
        Range24hBtn.Foreground = _selectedWindowHours == 24 ? white : muted;
    }

    private void RangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out var hours) && hours is 1 or 12 or 24)
        {
            if (_selectedWindowHours == hours)
            {
                return;
            }

            _selectedWindowHours = hours;
            _onWindowHoursChanged(hours);
            UpdateRangeButtons();
            _ = RefreshDataAsync(showLoader: true);
        }
    }

    private void UpdateModeButtons()
    {
        var accent = LookupBrush("AccentBrush");
        var white = Brushes.White;
        var transparent = Brushes.Transparent;
        var muted = LookupBrush("TextSecondary");

        TreemapModeBtn.Background = _isTreemapMode ? accent : transparent;
        TreemapModeBtn.Foreground = _isTreemapMode ? white : muted;
        ListModeBtn.Background = !_isTreemapMode ? accent : transparent;
        ListModeBtn.Foreground = !_isTreemapMode ? white : muted;
        UpdateContentVisibility();
    }

    private void UpdateContentVisibility()
    {
        if (!_hasFolders)
        {
            EmptyStateBorder.Visibility = Visibility.Visible;
            TreemapBorder.Visibility = Visibility.Collapsed;
            TopFoldersList.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStateBorder.Visibility = Visibility.Collapsed;
        TreemapBorder.Visibility = _isTreemapMode ? Visibility.Visible : Visibility.Collapsed;
        TopFoldersList.Visibility = !_isTreemapMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Brush LookupBrush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;

    private void ShowTreemap_Click(object sender, RoutedEventArgs e)
    {
        _isTreemapMode = true;
        UpdateModeButtons();
    }

    private void ShowList_Click(object sender, RoutedEventArgs e)
    {
        _isTreemapMode = false;
        UpdateModeButtons();
    }

    private void TreemapTile_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string path && !string.IsNullOrWhiteSpace(path))
        {
            ExplorerLauncher.RevealInExplorer(path);
            Close();
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        try { Close(); } catch { }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _liveTimer.Stop();
    }

    private void FolderItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path && !string.IsNullOrWhiteSpace(path))
        {
            ExplorerLauncher.RevealInExplorer(path);
            Close();
        }
    }

    private void OpenDashboard_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _openDashboard();
    }

    private void ToggleMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (_monitoring.Status.State == MonitoringState.Running)
        {
            _monitoring.Pause();
        }
        else if (_monitoring.Status.State == MonitoringState.Paused)
        {
            _monitoring.Resume();
        }
        else
        {
            _ = _monitoring.StartAsync();
        }

        Close();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _exitApp();
    }
}
