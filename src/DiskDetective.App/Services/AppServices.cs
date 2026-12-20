using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace DiskDetective.App.Services;

public interface IUiDispatcher
{
    void Post(Action action);
    void PostBackground(Action action);
}

public sealed class WpfUiDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(action);
    }

    public void PostBackground(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }
}

public interface INavigationService
{
    void RegisterHost(Action<object> setPage);
    void NavigateTo(object viewModel);
}

public sealed class NavigationService : INavigationService
{
    private Action<object>? _setPage;

    public void RegisterHost(Action<object> setPage) => _setPage = setPage;

    public void NavigateTo(object viewModel) => _setPage?.Invoke(viewModel);
}

public interface IDialogService
{
    bool Confirm(string title, string message, bool isWarning = false, string? confirmText = null);
    void ShowError(string title, string message);
}

public sealed class WpfDialogService : IDialogService
{
    public bool Confirm(string title, string message, bool isWarning = false, string? confirmText = null) =>
        Views.ModernDialogWindow.ShowConfirm(title, message, isWarning, confirmText);

    public void ShowError(string title, string message) =>
        Views.ModernDialogWindow.ShowError(title, message);
}

public enum ToastLevel
{
    Info,
    Success,
    Warning,
    Error
}

public sealed class ToastItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Message { get; }
    public ToastLevel Level { get; }

    public string Icon => Level switch
    {
        ToastLevel.Success => "\uE73E",
        ToastLevel.Warning => "\uE7BA",
        ToastLevel.Error => "\uEA39",
        _ => "\uE946"
    };

    public System.Windows.Media.Brush BadgeBg => LookupBrush(Level switch
    {
        ToastLevel.Success => "BadgeGreenBg",
        ToastLevel.Warning => "BadgeAmberBg",
        ToastLevel.Error => "DangerBg",
        _ => "BgCardAlt"
    });

    public System.Windows.Media.Brush BadgeFg => LookupBrush(Level switch
    {
        ToastLevel.Success => "BadgeGreenText",
        ToastLevel.Warning => "BadgeAmberText",
        ToastLevel.Error => "DangerText",
        _ => "AccentBrush"
    });

    public System.Windows.Media.Brush AccentBorder => LookupBrush(Level switch
    {
        ToastLevel.Success => "HealthGreen",
        ToastLevel.Warning => "HealthAmber",
        ToastLevel.Error => "HealthRed",
        _ => "AccentBrush"
    });

    public ToastItem(string message, ToastLevel level)
    {
        Message = message;
        Level = level;
    }

    private static System.Windows.Media.Brush LookupBrush(string key) =>
        Application.Current?.TryFindResource(key) as System.Windows.Media.Brush
        ?? System.Windows.Media.Brushes.Transparent;
}

public interface IToastService
{
    ObservableCollection<ToastItem> Items { get; }
    void Show(string message, ToastLevel level = ToastLevel.Info);
}

public sealed class ToastService : IToastService
{
    private readonly IUiDispatcher _dispatcher;

    public ObservableCollection<ToastItem> Items { get; } = new();

    public ToastService(IUiDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void Show(string message, ToastLevel level = ToastLevel.Info)
    {
        _dispatcher.Post(() =>
        {
            var toast = new ToastItem(message, level);
            Items.Add(toast);
            while (Items.Count > 4)
            {
                Items.RemoveAt(0);
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Items.Remove(toast);
            };
            timer.Start();
        });
    }
}

public interface IThemeService
{
    string CurrentTheme { get; }
    event EventHandler? ThemeChanged;
    void ApplyTheme(string theme);
}

public sealed class ThemeService : IThemeService
{
    private static readonly Uri DarkUri = new("Themes/Colors.Dark.xaml", UriKind.Relative);
    private static readonly Uri LightUri = new("Themes/Colors.Light.xaml", UriKind.Relative);

    public string CurrentTheme { get; private set; } = "Light";
    public event EventHandler? ThemeChanged;

    public void ApplyTheme(string theme)
    {
        var isLight = !string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase);
        CurrentTheme = isLight ? "Light" : "Dark";

        var merged = Application.Current?.Resources.MergedDictionaries;
        if (merged is null)
        {
            return;
        }

        var existing = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.Contains("Colors.Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("Colors.Light.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = isLight ? LightUri : DarkUri };
        if (existing is not null)
        {
            var index = merged.IndexOf(existing);
            merged[index] = newDict;
        }
        else
        {
            merged.Insert(0, newDict);
        }

        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }
}

public static class ExplorerLauncher
{
    public static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add("/select,");
                psi.ArgumentList.Add(path);
                Process.Start(psi);
                return;
            }

            if (Directory.Exists(path))
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
                return;
            }

            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(parent);
                Process.Start(psi);
            }
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }
}
