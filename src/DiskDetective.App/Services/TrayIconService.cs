using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using DiskDetective.App.Views;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;

namespace DiskDetective.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IDiskMonitoringService _monitoring;
    private readonly ISettingsService _settingsService;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action _openDashboard;
    private readonly Action _openAlerts;
    private readonly Action _exitApp;

    private NotifyIcon? _notifyIcon;
    private Icon? _currentIcon;
    private DriveHealth? _currentHealth;
    private TrayFlyoutWindow? _activeFlyout;
    private TrayContextMenuWindow? _activeContextMenu;
    private int _trayWindowHours = 24;
    private bool _disposed;

    public TrayIconService(
        IDriveDiscoveryService driveDiscovery,
        IDiskMonitoringService monitoring,
        ISettingsService settingsService,
        IUiDispatcher dispatcher,
        Action openDashboard,
        Action openAlerts,
        Action exitApp)
    {
        _driveDiscovery = driveDiscovery;
        _monitoring = monitoring;
        _settingsService = settingsService;
        _dispatcher = dispatcher;
        _openDashboard = openDashboard;
        _openAlerts = openAlerts;
        _exitApp = exitApp;
    }

    public void Initialize()
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        _currentHealth = DriveHealth.Healthy;
        _currentIcon = CreateHealthIcon(DriveHealth.Healthy);
        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = "PruneBox — Native Disk Space Analyzer",
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                _dispatcher.Post(() => _ = ShowFlyoutAsync());
            }
            else if (e.Button == MouseButtons.Right)
            {
                _dispatcher.Post(ShowContextMenu);
            }
        };

        _monitoring.StatusChanged += (_, _) => _ = RefreshHealthIconAsync();
        _ = RefreshHealthIconAsync();
    }

    public async Task RefreshHealthIconAsync()
    {
        try
        {
            var drives = await _driveDiscovery.GetDrivesAsync();
            var worst = DriveHealth.Healthy;
            foreach (var d in drives.Where(d => d.IsReady && d.DriveType == System.IO.DriveType.Fixed))
            {
                if (d.Health == DriveHealth.Critical)
                {
                    worst = DriveHealth.Critical;
                    break;
                }

                if (d.Health == DriveHealth.Low)
                {
                    worst = DriveHealth.Low;
                }
            }

            if (_currentHealth == worst)
            {
                return;
            }

            _dispatcher.Post(() =>
            {
                if (_notifyIcon is null || _disposed || _currentHealth == worst)
                {
                    return;
                }

                try
                {
                    var nextIcon = CreateHealthIcon(worst);
                    _notifyIcon.Icon = nextIcon;
                    _currentIcon?.Dispose();
                    _currentIcon = nextIcon;
                    _currentHealth = worst;
                }
                catch
                {
                }
            });
        }
        catch
        {
        }
    }

    private async Task ShowFlyoutAsync()
    {
        if (_activeFlyout is not null && _activeFlyout.IsVisible)
        {
            _activeFlyout.Close();
            _activeFlyout = null;
            return;
        }

        _activeFlyout = new TrayFlyoutWindow(
            _driveDiscovery,
            _monitoring,
            _trayWindowHours,
            hours => _trayWindowHours = hours,
            _openDashboard,
            _openAlerts,
            _exitApp);
        await _activeFlyout.ShowNearTrayAsync();
    }

    private void ShowContextMenu()
    {
        try { _activeFlyout?.Close(); } catch { }
        _activeFlyout = null;

        if (_activeContextMenu is not null && _activeContextMenu.IsVisible)
        {
            try { _activeContextMenu.Close(); } catch { }
            _activeContextMenu = null;
            return;
        }

        _activeContextMenu = new TrayContextMenuWindow(
            _monitoring.Status.State == MonitoringState.Running,
            () => _ = ShowFlyoutAsync(),
            _openDashboard,
            ToggleMonitoring,
            _exitApp);
        _activeContextMenu.ShowAtCursor();
    }

    private void ToggleMonitoring()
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
    }

    private static Icon CreateHealthIcon(DriveHealth health)
    {
        var dotColor = health switch
        {
            DriveHealth.Critical => Color.FromArgb(220, 38, 38),
            DriveHealth.Low => Color.FromArgb(217, 119, 6),
            _ => Color.FromArgb(22, 163, 74)
        };

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Same Disk Detective blue rounded-square badge
            var rect = new RectangleF(2, 2, 28, 28);
            using (var path = CreateRoundedRect(rect, 7))
            using (var bg = new System.Drawing.Drawing2D.LinearGradientBrush(
                rect, Color.FromArgb(37, 99, 235), Color.FromArgb(29, 78, 216), 45f))
            {
                g.FillPath(bg, path);
            }

            // Same PruneBox hard-drive glyph (\uEDA2) as the app icon & sidebar
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var font = new Font("Segoe MDL2 Assets", 15f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var whiteBrush = new SolidBrush(Color.White))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("\uEDA2", font, whiteBrush, new RectangleF(2, 3, 28, 28), sf);
            }

            // Bottom-right drive health status indicator dot with white ring
            using (var ring = new SolidBrush(Color.White))
            using (var dot = new SolidBrush(dotColor))
            {
                g.FillEllipse(ring, 19, 19, 13, 13);
                g.FillEllipse(dot, 21, 21, 9, 9);
            }
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static System.Drawing.Drawing2D.GraphicsPath CreateRoundedRect(RectangleF b, float r)
    {
        var d = r * 2;
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(b.X, b.Y, d, d, 180, 90);
        p.AddArc(b.Right - d, b.Y, d, d, 270, 90);
        p.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
        p.AddArc(b.X, b.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _currentIcon?.Dispose();
        _currentIcon = null;
    }
}
