using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DiskDetective.App.Services;
using DiskDetective.App.ViewModels;
using DiskDetective.Core.Classification;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Services;
using DiskDetective.Infrastructure.Cleanup;
using DiskDetective.Infrastructure.Monitoring;
using DiskDetective.Infrastructure.Persistence;
using DiskDetective.Infrastructure.ProcessTracing;
using DiskDetective.Infrastructure.Services;
using DiskDetective.Infrastructure.Settings;
using DiskDetective.Infrastructure.Windows;
using DiskDetective.Scanner.DirectoryScanning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Formatting.Compact;

namespace DiskDetective.App;

public partial class App : Application
{
    private IHost? _host;
    private TrayIconService? _trayIcon;
    private string _dataDir = string.Empty;
    private string _logDir = string.Empty;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _dataDir = Path.Combine(localAppData, "PruneBox");
        _logDir = Path.Combine(_dataDir, "logs");
        Directory.CreateDirectory(_logDir);

        // Seamless one-time migration from legacy DiskDetective data folder if present.
        var legacyDir = Path.Combine(localAppData, "DiskDetective");
        var dbPath = Path.Combine(_dataDir, "prunebox.db");
        var legacyDb = Path.Combine(legacyDir, "diskdetective.db");
        if (!File.Exists(dbPath) && File.Exists(legacyDb))
        {
            try
            {
                File.Copy(legacyDb, dbPath, overwrite: false);
                var legacySettings = Path.Combine(legacyDir, "settings.json");
                var newSettings = Path.Combine(_dataDir, "settings.json");
                if (!File.Exists(newSettings) && File.Exists(legacySettings))
                {
                    File.Copy(legacySettings, newSettings, overwrite: false);
                }
            }
            catch
            {
            }
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                new CompactJsonFormatter(),
                Path.Combine(_logDir, "prunebox-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 10L * 1024 * 1024,
                rollOnFileSizeLimit: true)
            .CreateLogger();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        // Enable Shift + MouseWheel horizontal scrolling globally for all DataGrids.
        EventManager.RegisterClassHandler(
            typeof(DataGrid),
            UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnDataGridPreviewMouseWheel));

        try
        {
            var builder = Host.CreateApplicationBuilder(e.Args);
            builder.Services.AddSerilog(Log.Logger, dispose: false);

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var usersRoot = string.IsNullOrWhiteSpace(userProfile) ? null : Path.GetDirectoryName(userProfile);

            var knownFolders = new KnownFolders(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                usersRoot);

            builder.Services.AddSingleton(knownFolders);
            builder.Services.AddSingleton<StorageCategoryResolver>();
            builder.Services.AddSingleton(new SqliteConnectionFactory(dbPath));
            builder.Services.AddSingleton<ISettingsService>(_ => new JsonSettingsService(_dataDir));
            builder.Services.AddSingleton<IFileAllocationInfo, WindowsFileAllocationInfo>();
            builder.Services.AddSingleton<DriveMediaTypeDetector>();
            builder.Services.AddSingleton<IDriveDiscoveryService, WindowsDriveDiscoveryService>();
            builder.Services.AddSingleton<IDiskScanner, FileSystemScanner>();
            builder.Services.AddSingleton<IScanRepository, SqliteScanRepository>();
            builder.Services.AddSingleton<IStorageStatisticsService, SqliteStorageStatisticsService>();
            builder.Services.AddSingleton<IScanHistoryService, SqliteScanHistoryService>();
            builder.Services.AddSingleton<ClassificationEngine>();
            builder.Services.AddSingleton<IFileClassificationService, SqliteClassificationService>();
            builder.Services.AddSingleton<ICleanupService, WindowsCleanupService>();
            builder.Services.AddSingleton<IInstalledAppsProvider, RegistryInstalledAppsProvider>();
            builder.Services.AddSingleton<IApplicationDiscoveryService, SqliteApplicationDiscoveryService>();
            builder.Services.AddSingleton<IDatabaseMaintenance, SqliteDatabaseMaintenance>();
            builder.Services.AddSingleton<IDiskMonitoringService, DiskMonitoringService>();
            builder.Services.AddSingleton<IProcessActivityService, WindowsProcessActivityService>();
            builder.Services.AddSingleton<IScanCoordinator, ScanCoordinator>();

            // App / UI services
            builder.Services.AddSingleton<IUiDispatcher, WpfUiDispatcher>();
            builder.Services.AddSingleton<INavigationService, NavigationService>();
            builder.Services.AddSingleton<IDialogService, WpfDialogService>();
            builder.Services.AddSingleton<IToastService, ToastService>();
            builder.Services.AddSingleton<IThemeService, ThemeService>();

            // ViewModels (singletons preserve page state across sidebar switches)
            builder.Services.AddSingleton<OverviewViewModel>();
            builder.Services.AddSingleton<ExploreViewModel>();
            builder.Services.AddSingleton<DiskAnalyzerViewModel>();
            builder.Services.AddSingleton<TreemapViewModel>();
            builder.Services.AddSingleton<ClassificationViewModel>();
            builder.Services.AddSingleton<GrowthMonitorViewModel>();
            builder.Services.AddSingleton<AlertsViewModel>();
            builder.Services.AddSingleton<ProcessActivityViewModel>();
            builder.Services.AddSingleton<ApplicationsViewModel>();
            builder.Services.AddSingleton<LargeFilesViewModel>();
            builder.Services.AddSingleton<ScanHistoryViewModel>();
            builder.Services.AddSingleton(sp => new SettingsViewModel(
                sp.GetRequiredService<ISettingsService>(),
                sp.GetRequiredService<IThemeService>(),
                sp.GetRequiredService<IDatabaseMaintenance>(),
                sp.GetRequiredService<IToastService>(),
                sp.GetRequiredService<ScanHistoryViewModel>(),
                _logDir));
            builder.Services.AddSingleton<ShellViewModel>();
            builder.Services.AddSingleton<MainWindow>();

            _host = builder.Build();
            await _host.StartAsync();

            var repo = _host.Services.GetRequiredService<IScanRepository>();
            await repo.InitializeAsync();

            var settings = _host.Services.GetRequiredService<ISettingsService>().Current;
            _host.Services.GetRequiredService<IThemeService>().ApplyTheme(settings.Theme);

            var startMinimized = Array.Exists(e.Args, a => string.Equals(a, WindowsStartupManager.MinimizedArg, StringComparison.OrdinalIgnoreCase));

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            var shellVm = _host.Services.GetRequiredService<ShellViewModel>();
            if (!startMinimized)
            {
                mainWindow.Show();
            }
            shellVm.Initialize();

            _trayIcon = new TrayIconService(
                _host.Services.GetRequiredService<IDriveDiscoveryService>(),
                _host.Services.GetRequiredService<IDiskMonitoringService>(),
                _host.Services.GetRequiredService<ISettingsService>(),
                _host.Services.GetRequiredService<IUiDispatcher>(),
                openDashboard: () =>
                {
                    if (!mainWindow.IsVisible) mainWindow.Show();
                    if (mainWindow.WindowState == WindowState.Minimized) mainWindow.WindowState = WindowState.Normal;
                    mainWindow.Activate();
                },
                openAlerts: () =>
                {
                    if (!mainWindow.IsVisible) mainWindow.Show();
                    if (mainWindow.WindowState == WindowState.Minimized) mainWindow.WindowState = WindowState.Normal;
                    mainWindow.Activate();
                    var nav = _host.Services.GetRequiredService<INavigationService>();
                    shellVm.GrowthMonitorVm.ShowAlertsTabCommand.Execute(null);
                    nav.NavigateTo(shellVm.GrowthMonitorVm);
                },
                exitApp: () =>
                {
                    mainWindow.AllowClose = true;
                    Shutdown();
                });
            _trayIcon.Initialize();

            if (settings.AutoStartMonitoring)
            {
                var monitoring = _host.Services.GetRequiredService<IDiskMonitoringService>();
                _ = monitoring.StartAsync();
            }

            Log.Information("PruneBox started successfully. DataDir={DataDir}", _dataDir);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "PruneBox failed to start.");
            MessageBox.Show($"PruneBox failed to start:\n\n{ex.Message}", "PruneBox Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _trayIcon = null;

        if (_host is not null)
        {
            try
            {
                var processActivity = _host.Services.GetService<IProcessActivityService>();
                if (processActivity is not null)
                {
                    await processActivity.StopAsync();
                }

                var monitoring = _host.Services.GetService<IDiskMonitoringService>();
                if (monitoring is not null)
                {
                    await monitoring.StopAsync();
                }

                var coordinator = _host.Services.GetService<IScanCoordinator>();
                if (coordinator is not null)
                {
                    await coordinator.CancelAllAsync(TimeSpan.FromSeconds(3));
                }

                await _host.StopAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error during shutdown.");
            }
            finally
            {
                _host.Dispose();
            }
        }

        Log.CloseAndFlush();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception.");
        _host?.Services.GetService<IToastService>()?.Show($"Unexpected error: {e.Exception.Message}", ToastLevel.Error);
        e.Handled = true;
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unobserved task exception.");
        e.SetObserved();
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            Log.Fatal(ex, "Unhandled domain exception (IsTerminating={IsTerminating}).", e.IsTerminating);
        }
    }

    private static void OnDataGridPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || sender is not DataGrid grid)
        {
            return;
        }

        var sv = FindDescendant<ScrollViewer>(grid);
        if (sv is null || sv.ScrollableWidth <= 0)
        {
            return;
        }

        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
