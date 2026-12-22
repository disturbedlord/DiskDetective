using System;
using System.Windows;
using System.Windows.Media;

namespace DiskDetective.App.Views;

public partial class TrayContextMenuWindow : Window
{
    private readonly Action _showMiniDashboard;
    private readonly Action _openDashboard;
    private readonly Action _toggleMonitoring;
    private readonly Action _exitApp;

    public TrayContextMenuWindow(
        bool isMonitoringRunning,
        Action showMiniDashboard,
        Action openDashboard,
        Action toggleMonitoring,
        Action exitApp)
    {
        InitializeComponent();
        _showMiniDashboard = showMiniDashboard;
        _openDashboard = openDashboard;
        _toggleMonitoring = toggleMonitoring;
        _exitApp = exitApp;

        MonitorGlyph.Text = isMonitoringRunning ? "\uE769" : "\uE768";
        MonitorLabel.Text = isMonitoringRunning ? "Pause Monitoring" : "Resume Monitoring";
    }

    public void ShowAtCursor()
    {
        Opacity = 0;
        Show();
        UpdateLayout();

        var cursor = System.Windows.Forms.Cursor.Position;
        var dpi = VisualTreeHelper.GetDpi(this);
        var cx = cursor.X / dpi.DpiScaleX;
        var cy = cursor.Y / dpi.DpiScaleY;

        var workArea = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : 230;
        var h = ActualHeight > 0 ? ActualHeight : 140;

        Left = Math.Clamp(cx - w + 16, workArea.Left, Math.Max(workArea.Left, workArea.Right - w));
        Top = Math.Clamp(cy - h + 8, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - h));
        Opacity = 1;
        Activate();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        try { Close(); } catch { }
    }

    private void MiniDashboard_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _showMiniDashboard();
    }

    private void OpenDashboard_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _openDashboard();
    }

    private void ToggleMonitoring_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _toggleMonitoring();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _exitApp();
    }
}
