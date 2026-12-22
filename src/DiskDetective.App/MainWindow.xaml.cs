using System.ComponentModel;
using System.Windows;
using DiskDetective.App.ViewModels;
using DiskDetective.Core.Interfaces;

namespace DiskDetective.App;

public partial class MainWindow : Window
{
    private readonly ISettingsService _settingsService;
    public bool AllowClose { get; set; }

    public MainWindow(ShellViewModel viewModel, ISettingsService settingsService)
    {
        InitializeComponent();
        DataContext = viewModel;
        _settingsService = settingsService;
        StateChanged += (_, _) =>
        {
            var isMax = WindowState == WindowState.Maximized;
            MaxRestoreButton.Content = isMax ? "\uE923" : "\uE922";
            WindowRootBorder.Padding = isMax ? new Thickness(7) : new Thickness(0);
            WindowRootBorder.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);
        };
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxRestoreWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose && _settingsService.Current.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }
}
