using System;
using System.Drawing;
using System.Linq;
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
    private readonly Action _exitApp;

    private NotifyIcon? _notifyIcon;
    private Icon? _currentIcon;
    private TrayFlyoutWindow? _activeFlyout;
    private int _trayWindowHours = 24;
    private bool _disposed;

    public TrayIconService(
        IDriveDiscoveryService driveDiscovery,
        IDiskMonitoringService monitoring,
        ISettingsService settingsService,
        IUiDispatcher dispatcher,
        Action openDashboard,
        Action exitApp)
    {
        _driveDiscovery = driveDiscovery;
        _monitoring = monitoring;
        _settingsService = settingsService;
        _dispatcher = dispatcher;
        _openDashboard = openDashboard;
        _exitApp = exitApp;
    }

    public void Initialize()
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        var menu = CreateModernTrayMenu();
        menu.Items.Add("Open Dashboard", null, (_, _) => _dispatcher.Post(_openDashboard));
        menu.Items.Add("Pause / Resume Monitoring", null, (_, _) => ToggleMonitoring());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit PruneBox", null, (_, _) => _dispatcher.Post(_exitApp));

        _currentIcon = CreateHealthIcon(DriveHealth.Healthy);
        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = "PruneBox — Native Disk Space Analyzer",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                _dispatcher.Post(() => _ = ShowFlyoutAsync());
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

            _dispatcher.Post(() =>
            {
                if (_notifyIcon is null || _disposed)
                {
                    return;
                }

                var nextIcon = CreateHealthIcon(worst);
                _notifyIcon.Icon = nextIcon;
                _currentIcon?.Dispose();
                _currentIcon = nextIcon;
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
            _exitApp);
        await _activeFlyout.ShowNearTrayAsync();
    }

    private ContextMenuStrip CreateModernTrayMenu()
    {
        var isDark = _settingsService.Current.Theme.Equals("Dark", StringComparison.OrdinalIgnoreCase);
        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            Padding = new Padding(4),
            BackColor = isDark ? Color.FromArgb(30, 32, 38) : Color.FromArgb(255, 255, 255),
            ForeColor = isDark ? Color.FromArgb(241, 245, 249) : Color.FromArgb(24, 24, 27),
            Renderer = new ModernTrayMenuRenderer(isDark)
        };
        return menu;
    }

    private sealed class ModernTrayMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly bool _isDark;

        public ModernTrayMenuRenderer(bool isDark) : base(new ModernTrayColorTable(isDark))
        {
            _isDark = isDark;
            RoundedEdges = false;
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Selected)
            {
                var hoverColor = _isDark ? Color.FromArgb(50, 54, 66) : Color.FromArgb(238, 242, 255);
                using var path = CreateRoundedRect(rect, 5);
                using var brush = new SolidBrush(hoverColor);
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.FillPath(brush, path);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = _isDark ? Color.FromArgb(241, 245, 249) : Color.FromArgb(24, 24, 27);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            var y = e.Item.Height / 2;
            var sepColor = _isDark ? Color.FromArgb(55, 59, 72) : Color.FromArgb(228, 228, 231);
            using var pen = new Pen(sepColor, 1f);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var borderColor = _isDark ? Color.FromArgb(58, 62, 76) : Color.FromArgb(218, 220, 224);
            using var pen = new Pen(borderColor, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }
    }

    private sealed class ModernTrayColorTable(bool isDark) : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => isDark ? Color.FromArgb(30, 32, 38) : Color.White;
        public override Color MenuBorder => isDark ? Color.FromArgb(58, 62, 76) : Color.FromArgb(218, 220, 224);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => isDark ? Color.FromArgb(50, 54, 66) : Color.FromArgb(238, 242, 255);
        public override Color ImageMarginGradientBegin => ToolStripDropDownBackground;
        public override Color ImageMarginGradientMiddle => ToolStripDropDownBackground;
        public override Color ImageMarginGradientEnd => ToolStripDropDownBackground;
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

        return Icon.FromHandle(bmp.GetHicon());
    }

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
