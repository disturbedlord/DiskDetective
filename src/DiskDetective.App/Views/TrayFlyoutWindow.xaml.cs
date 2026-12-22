using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

public sealed record TrayAlertItem(long Id, string Title, string TooltipText, string TimeText, Brush SeverityBrush);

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
    private const double CanvasW = 356;
    private const double CanvasH = 148;

    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IDiskMonitoringService _monitoring;
    private readonly Action<int> _onWindowHoursChanged;
    private readonly Action _openDashboard;
    private readonly Action _openAlerts;
    private readonly Action _exitApp;
    private readonly DispatcherTimer _liveTimer;
    private readonly ObservableCollection<TrayAlertItem> _alertItems = new();

    private int _selectedWindowHours;
    private string _activeMode = "Treemap";
    private bool _isPinned;
    private bool _hasMovedManually;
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
        Action openAlerts,
        Action exitApp)
    {
        InitializeComponent();
        _driveDiscovery = driveDiscovery;
        _monitoring = monitoring;
        _selectedWindowHours = initialWindowHours is 1 or 12 or 24 ? initialWindowHours : 24;
        _onWindowHoursChanged = onWindowHoursChanged;
        _openDashboard = openDashboard;
        _openAlerts = openAlerts;
        _exitApp = exitApp;

        AlertsList.ItemsSource = _alertItems;

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _liveTimer.Tick += (_, _) => _ = RefreshDataAsync();

        SizeChanged += (_, _) =>
        {
            if (!_hasMovedManually) PositionNearTray();
        };
        UpdateRangeButtons();
        UpdateModeButtons();
        UpdatePinButton();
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
            var (readyDrives, rate, top, alerts) = await Task.Run(async () =>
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
                    .Take(5)
                    .ToList();
                var recentAlerts = await _monitoring.GetAlertsAsync(unacknowledgedOnly: true, limit: 15).ConfigureAwait(false);
                return (ready, growthRate, topFolders, recentAlerts);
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

            _alertItems.Clear();
            foreach (var a in alerts)
            {
                var sevKey = a.Severity switch
                {
                    AlertSeverity.Critical => "HealthRed",
                    AlertSeverity.Warning => "HealthAmber",
                    _ => "AccentBrush"
                };
                _alertItems.Add(new TrayAlertItem(
                    a.Id,
                    a.Title,
                    $"{a.Title}\n{a.Message}\nClick to open Alerts in Dashboard",
                    a.CreatedAt.ToLocalTime().ToString("HH:mm"),
                    LookupBrush(sevKey)));
            }
            UpdateAlertsBadgeAndEmpty();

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
        var entries = folders.Take(5).ToList();

        var weights = entries.Select(f => (double)Math.Max(1L, useBytes ? Math.Max(0, f.NetBytesAdded) : f.EventCount)).ToList();
        var displayList = entries.Select(f => (f.Name, f.DirectoryPath, Bytes: f.NetBytesAdded, Events: f.EventCount)).ToList();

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

        var isTreemap = _activeMode == "Treemap";
        var isList = _activeMode == "List";
        var isAlerts = _activeMode == "Alerts";

        TreemapModeBtn.Background = isTreemap ? accent : transparent;
        TreemapModeBtn.Foreground = isTreemap ? white : muted;
        ListModeBtn.Background = isList ? accent : transparent;
        ListModeBtn.Foreground = isList ? white : muted;
        AlertsModeBtn.Background = isAlerts ? accent : transparent;
        AlertsModeBtn.Foreground = isAlerts ? white : muted;

        RangePillBorder.Visibility = isAlerts ? Visibility.Collapsed : Visibility.Visible;
        LiveGrowthHeaderText.Text = isAlerts ? "ALERTS" : "LIVE GROWTH";
        FooterCaptionText.Text = isAlerts
            ? "Unacknowledged alerts · Click × to dismiss."
            : "Showing top 5 growing folders · Open Dashboard for full view.";

        UpdateContentVisibility();
    }

    private void UpdateContentVisibility()
    {
        if (_activeMode == "Alerts")
        {
            EmptyStateBorder.Visibility = Visibility.Collapsed;
            TreemapBorder.Visibility = Visibility.Collapsed;
            TopFoldersBorder.Visibility = Visibility.Collapsed;
            AlertsBorder.Visibility = Visibility.Visible;
            return;
        }

        AlertsBorder.Visibility = Visibility.Collapsed;
        if (!_hasFolders)
        {
            EmptyStateBorder.Visibility = Visibility.Visible;
            TreemapBorder.Visibility = Visibility.Collapsed;
            TopFoldersBorder.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStateBorder.Visibility = Visibility.Collapsed;
        TreemapBorder.Visibility = _activeMode == "Treemap" ? Visibility.Visible : Visibility.Collapsed;
        TopFoldersBorder.Visibility = _activeMode == "List" ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Brush LookupBrush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;

    private void ShowTreemap_Click(object sender, RoutedEventArgs e)
    {
        _activeMode = "Treemap";
        UpdateModeButtons();
    }

    private void ShowList_Click(object sender, RoutedEventArgs e)
    {
        _activeMode = "List";
        UpdateModeButtons();
    }

    private void ShowAlerts_Click(object sender, RoutedEventArgs e)
    {
        _activeMode = "Alerts";
        UpdateModeButtons();
    }

    private void UpdateAlertsBadgeAndEmpty()
    {
        AlertsEmptyText.Visibility = _alertItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertsModeBtn.Content = _alertItems.Count > 0 ? $"Alerts ({_alertItems.Count})" : "Alerts";
    }

    private void AlertItem_Click(object sender, MouseButtonEventArgs e)
    {
        Close();
        _openAlerts();
    }

    private void DismissAlert_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is long alertId)
        {
            var match = _alertItems.FirstOrDefault(a => a.Id == alertId);
            if (match is not null)
            {
                _alertItems.Remove(match);
                UpdateAlertsBadgeAndEmpty();
            }

            _ = Task.Run(async () =>
            {
                try { await _monitoring.AcknowledgeAlertAsync(alertId).ConfigureAwait(false); } catch { }
            });
        }
    }

    private void TreemapTile_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string path && !string.IsNullOrWhiteSpace(path))
        {
            ExplorerLauncher.RevealInExplorer(path);
            Close();
        }
    }

    private void UpdatePinButton()
    {
        PinButton.Background = _isPinned ? LookupBrush("AccentBrush") : Brushes.Transparent;
        PinButton.Foreground = _isPinned ? Brushes.White : LookupBrush("TextSecondary");
        PinButton.ToolTip = _isPinned ? "Pinned on screen — click to unpin" : "Pin mini dashboard on screen (drag header to move)";
    }

    private void TogglePin_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        UpdatePinButton();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                _hasMovedManually = true;
                DragMove();
            }
            catch
            {
            }
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_isPinned)
        {
            return;
        }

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
