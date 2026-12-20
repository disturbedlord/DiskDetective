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
    }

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
