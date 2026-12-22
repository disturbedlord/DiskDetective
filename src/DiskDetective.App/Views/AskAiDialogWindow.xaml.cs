using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.Views;

public partial class AskAiDialogWindow : Window
{
    private readonly IAiFolderAdvisorService _advisor;
    private readonly AiFolderAdviceRequest _request;
    private readonly CancellationTokenSource _cts = new();
    private string _sanitizedPrompt = string.Empty;
    private string? _suggestedCommand;

    public AskAiDialogWindow(IAiFolderAdvisorService advisor, AiFolderAdviceRequest request)
    {
        InitializeComponent();
        _advisor = advisor;
        _request = request;
        FolderSubtitleText.Text = $"{request.Name} · {PathUtil.FormatBytes(request.AllocatedBytes)} · {request.FileCount:N0} files";
        _sanitizedPrompt = _advisor.BuildSanitizedPrompt(request);
        PromptPreviewBox.Text = _sanitizedPrompt;
        Loaded += async (_, _) => await RunAnalysisAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    private async Task RunAnalysisAsync()
    {
        LoadingOverlay.IsLoading = true;
        try
        {
            var result = await Task.Run(() => _advisor.AnalyzeFolderAsync(_request, _cts.Token), _cts.Token);
            _sanitizedPrompt = result.SanitizedPrompt;
            PromptPreviewBox.Text = _sanitizedPrompt;
            ProviderFootnote.Text = $"Provider: {result.ProviderLabel} · Advisory only — built-in Protected rules are never overridden.";

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                ErrorBanner.Visibility = Visibility.Visible;
                ErrorText.Text = result.ErrorMessage;
            }
            else
            {
                ErrorBanner.Visibility = Visibility.Collapsed;
            }

            SummaryText.Text = string.IsNullOrWhiteSpace(result.Summary) ? "—" : result.Summary;
            RisksText.Text = string.IsNullOrWhiteSpace(result.Risks) ? "—" : result.Risks;
            ActionText.Text = string.IsNullOrWhiteSpace(result.RecommendedAction) ? "—" : result.RecommendedAction;

            _suggestedCommand = result.SuggestedCommand;
            if (!string.IsNullOrWhiteSpace(_suggestedCommand))
            {
                CommandText.Text = _suggestedCommand;
                CommandBorder.Visibility = Visibility.Visible;
            }

            if (result.Succeeded)
            {
                ScoreBadge.Visibility = Visibility.Visible;
                ScoreText.Text = $"{result.ReclaimableScore}/100";
                VerdictText.Text = result.Verdict.ToUpperInvariant();

                var (bgKey, fgKey) = result.ReclaimableScore >= 70
                    ? ("BadgeGreenBg", "BadgeGreenText")
                    : result.ReclaimableScore >= 40
                        ? ("BadgeAmberBg", "BadgeAmberText")
                        : ("BadgeRedBg", "BadgeRedText");
                ScoreBadge.Background = Application.Current?.TryFindResource(bgKey) as Brush ?? Brushes.Transparent;
                var fg = Application.Current?.TryFindResource(fgKey) as Brush ?? Brushes.Black;
                ScoreText.Foreground = fg;
                VerdictText.Foreground = fg;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            LoadingOverlay.IsLoading = false;
        }
    }

    private void CopyPrompt_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_sanitizedPrompt);
        }
        catch
        {
        }
    }

    private void CopyCommand_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_suggestedCommand))
        {
            try
            {
                Clipboard.SetText(_suggestedCommand);
            }
            catch
            {
            }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
