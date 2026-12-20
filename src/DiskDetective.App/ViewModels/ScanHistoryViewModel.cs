using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;

namespace DiskDetective.App.ViewModels;

public sealed partial class ScanHistoryViewModel : ObservableObject
{
    private const int PageSize = 50;

    private readonly IScanHistoryService _history;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private ScanSessionInfo? _selectedSession;

    [ObservableProperty]
    private int _sessionPage = 1;

    [ObservableProperty]
    private int _sessionTotalPages = 1;

    [ObservableProperty]
    private int _issuePage = 1;

    [ObservableProperty]
    private int _issueTotalPages = 1;

    [ObservableProperty]
    private long _issueTotalCount;

    public ObservableCollection<ScanSessionInfo> Sessions { get; } = new();
    public ObservableCollection<ScanIssue> Issues { get; } = new();

    public string IssuePageText => SelectedSession is null
        ? "Select a scan session to view issues"
        : $"Page {IssuePage} of {IssueTotalPages} ({IssueTotalCount:N0} issues)";

    public ScanHistoryViewModel(IScanHistoryService history, IDialogService dialogs, IToastService toasts)
    {
        _history = history;
        _dialogs = dialogs;
        _toasts = toasts;
    }

    partial void OnSelectedSessionChanged(ScanSessionInfo? value)
    {
        IssuePage = 1;
        _ = LoadIssuesAsync();
    }

    [RelayCommand]
    public async Task LoadSessionsAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var page = await _history.GetSessionsAsync(SessionPage, PageSize);
            SessionTotalPages = page.TotalPages;
            Sessions.Clear();
            foreach (var s in page.Items)
            {
                Sessions.Add(s);
            }

            if (SelectedSession is null && Sessions.Count > 0)
            {
                SelectedSession = Sessions[0];
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedSessionAsync()
    {
        if (SelectedSession is null)
        {
            return;
        }

        if (!_dialogs.Confirm("Delete Scan Session", $"Delete scan #{SelectedSession.Id} ({SelectedSession.DriveLetter}) and all of its stored details?", isWarning: true))
        {
            return;
        }

        try
        {
            await _history.DeleteSessionAsync(SelectedSession.Id);
            SelectedSession = null;
            Issues.Clear();
            _toasts.Show("Scan session deleted.", ToastLevel.Success);
            await LoadSessionsAsync();
        }
        catch (Exception ex)
        {
            _toasts.Show($"Delete failed: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private async Task PreviousIssuePageAsync()
    {
        if (IssuePage > 1)
        {
            IssuePage--;
            await LoadIssuesAsync();
        }
    }

    [RelayCommand]
    private async Task NextIssuePageAsync()
    {
        if (IssuePage < IssueTotalPages)
        {
            IssuePage++;
            await LoadIssuesAsync();
        }
    }

    private async Task LoadIssuesAsync()
    {
        Issues.Clear();
        if (SelectedSession is null)
        {
            IssueTotalCount = 0;
            IssueTotalPages = 1;
            OnPropertyChanged(nameof(IssuePageText));
            return;
        }

        try
        {
            var page = await _history.GetIssuesAsync(SelectedSession.Id, IssuePage, PageSize);
            IssueTotalCount = page.TotalCount;
            IssueTotalPages = page.TotalPages;
            OnPropertyChanged(nameof(IssuePageText));

            foreach (var i in page.Items)
            {
                Issues.Add(i);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }
}
