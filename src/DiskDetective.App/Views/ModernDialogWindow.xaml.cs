using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskDetective.App.Views;

public partial class ModernDialogWindow : Window
{
    public ModernDialogWindow()
    {
        InitializeComponent();
    }

    public static bool ShowConfirm(
        string title,
        string message,
        bool isWarning = false,
        string? confirmText = null,
        string? cancelText = null)
    {
        var dialog = new ModernDialogWindow();
        ConfigureOwner(dialog);

        dialog.Title = title;
        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.CancelButton.Content = string.IsNullOrWhiteSpace(cancelText) ? "Cancel" : cancelText;
        dialog.ConfirmButton.Content = string.IsNullOrWhiteSpace(confirmText) ? (isWarning ? "Confirm" : "Yes") : confirmText;

        if (isWarning)
        {
            dialog.IconGlyph.Text = "\uE7BA"; // Warning triangle
            dialog.IconBadge.Background = LookupBrush("DangerBg");
            dialog.IconGlyph.Foreground = LookupBrush("DangerText");
            dialog.ConfirmButton.Style = Application.Current?.TryFindResource("DangerButton") as Style;
        }
        else
        {
            dialog.IconGlyph.Text = "\uE946"; // Info / question
            dialog.IconBadge.Background = LookupBrush("BgCardAlt");
            dialog.IconGlyph.Foreground = LookupBrush("AccentBrush");
            dialog.ConfirmButton.Style = Application.Current?.TryFindResource("PrimaryButton") as Style;
        }

        return dialog.ShowDialog() == true;
    }

    public static void ShowError(string title, string message)
    {
        var dialog = new ModernDialogWindow();
        ConfigureOwner(dialog);

        dialog.Title = title;
        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.CancelButton.Visibility = Visibility.Collapsed;
        dialog.ConfirmButton.Content = "OK";
        dialog.IconGlyph.Text = "\uEA39"; // Error badge
        dialog.IconBadge.Background = LookupBrush("DangerBg");
        dialog.IconGlyph.Foreground = LookupBrush("DangerText");
        dialog.ConfirmButton.Style = Application.Current?.TryFindResource("PrimaryButton") as Style;

        dialog.ShowDialog();
    }

    private static void ConfigureOwner(Window dialog)
    {
        var owner = Application.Current?.MainWindow;
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private static Brush LookupBrush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
