using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskDetective.App.Services;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.ViewModels;

public sealed partial class ClassifiedItemRowViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public ClassifiedItemView Model { get; }
    public long EntryId => Model.EntryId;
    public long? ParentEntryId => Model.ParentEntryId;
    public string FullPath => Model.FullPath;
    public string Name => Model.Name;
    public bool IsDirectory => Model.IsDirectory;
    public long LogicalSize => Model.LogicalSize;
    public long AllocatedSize => Model.AllocatedSize;
    public long FileCount => Model.FileCount;
    public DateTime? ModifiedUtc => Model.ModifiedUtc;
    public DeletabilityCategory Classification => Model.Classification;
    public double Confidence => Model.Confidence;
    public ConfidenceLevel ConfidenceLevel => Model.ConfidenceLevel;
    public string RuleId => Model.RuleId;
    public string RuleName => Model.RuleName;
    public string Reason => Model.Reason;
    public string Consequences => Model.Consequences;
    public string RecommendedAction => Model.RecommendedAction;
    public string? SuggestedCommand => Model.SuggestedCommand;
    public bool HasSuggestedCommand => !string.IsNullOrWhiteSpace(Model.SuggestedCommand);
    public bool CanDeleteDirectly => Model.CanDeleteDirectly;
    public bool IsStaleBuild => Model.IsStaleBuild;
    public int? DaysSinceModified => Model.DaysSinceModified;
    public double PercentOfDrive => Model.PercentOfDrive;

    public bool CanSelectForCleanup =>
        Model.CanDeleteDirectly &&
        Model.Classification is DeletabilityCategory.SafeToDelete or DeletabilityCategory.ReviewBeforeDeleting;

    public string SelectionTooltip => CanSelectForCleanup
        ? "Select for cleanup preview"
        : DeletionStatusText;

    [ObservableProperty]
    private bool _isSelectedForCleanup;

    partial void OnIsSelectedForCleanupChanged(bool value) => _onSelectionChanged();

    public string AllocatedText => PathUtil.FormatBytes(Model.AllocatedSize);
    public string LogicalText => PathUtil.FormatBytes(Model.LogicalSize);
    public string FileCountText => Model.IsDirectory ? Model.FileCount.ToString("N0") : "1";
    public string ModifiedText => Model.ModifiedUtc.HasValue
        ? (Model.DaysSinceModified.HasValue
            ? $"{Model.ModifiedUtc.Value.ToLocalTime():yyyy-MM-dd} ({Model.DaysSinceModified.Value}d)"
            : $"{Model.ModifiedUtc.Value.ToLocalTime():yyyy-MM-dd}")
        : "—";

    public string CategoryLabel => Model.Classification switch
    {
        DeletabilityCategory.SafeToDelete => "SAFE",
        DeletabilityCategory.ReviewBeforeDeleting => Model.CanDeleteDirectly ? "REVIEW" : "COMPACT ONLY",
        DeletabilityCategory.Protected => "PROTECTED",
        _ => "UNKNOWN"
    };

    public string CategoryLongLabel => Model.Classification switch
    {
        DeletabilityCategory.SafeToDelete => "Safe to Delete",
        DeletabilityCategory.ReviewBeforeDeleting => Model.CanDeleteDirectly ? "Review Before Deleting" : "Review / Compact Only",
        DeletabilityCategory.Protected => "Protected (Blocked)",
        _ => "Unknown (Manual Review)"
    };

    public string ConfidenceText => $"{Model.ConfidenceLevel} ({Model.Confidence * 100:0}%)";

    public string DeletionStatusText => Model.Classification switch
    {
        DeletabilityCategory.Protected => "Blocked — Protected system/app item. Use recommended OS tool.",
        DeletabilityCategory.Unknown => "Blocked — Unknown items are never deleted automatically.",
        _ when !Model.CanDeleteDirectly => "Blocked — Direct deletion disabled; use supported tool/compaction.",
        _ => "Eligible for Recycle Bin or permanent cleanup (revalidated before deletion)."
    };

    public Brush BadgeBg => DriveCardItemViewModel.LookupBrush(Model.Classification switch
    {
        DeletabilityCategory.SafeToDelete => "BadgeGreenBg",
        DeletabilityCategory.ReviewBeforeDeleting => "BadgeAmberBg",
        DeletabilityCategory.Protected => "BadgeRedBg",
        _ => "BgCardAlt"
    });

    public Brush BadgeFg => DriveCardItemViewModel.LookupBrush(Model.Classification switch
    {
        DeletabilityCategory.SafeToDelete => "BadgeGreenText",
        DeletabilityCategory.ReviewBeforeDeleting => "BadgeAmberText",
        DeletabilityCategory.Protected => "BadgeRedText",
        _ => "TextSecondary"
    });

    public ClassifiedItemRowViewModel(ClassifiedItemView model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
    }
}

public sealed class CleanupPreviewItemViewModel
{
    public CleanupPreviewItem Model { get; }
    public string Name => Model.Request.Name;
    public string FullPath => Model.Request.FullPath;
    public string VerifiedSizeText => Model.VerifiedBytes > 0 ? PathUtil.FormatBytes(Model.VerifiedBytes) : "—";
    public string Reason => Model.Reason;
    public string Consequences => Model.Consequences;
    public string? BlockOrWarningMessage => Model.BlockOrWarningMessage;
    public bool HasWarning => !string.IsNullOrWhiteSpace(Model.BlockOrWarningMessage);
    public bool RequiresReviewConfirmation => Model.RequiresReviewConfirmation;

    public string StatusLabel => Model.Status switch
    {
        CleanupItemStatus.Eligible => Model.RequiresReviewConfirmation ? "REVIEW" : "ELIGIBLE",
        CleanupItemStatus.InUse => "IN USE",
        CleanupItemStatus.NotFound => "MISSING",
        CleanupItemStatus.Blocked => "BLOCKED",
        _ => "FAILED"
    };

    public Brush BadgeBg => DriveCardItemViewModel.LookupBrush(Model.Status switch
    {
        CleanupItemStatus.Eligible => Model.RequiresReviewConfirmation ? "BadgeAmberBg" : "BadgeGreenBg",
        CleanupItemStatus.InUse => "BadgeAmberBg",
        _ => "BadgeRedBg"
    });

    public Brush BadgeFg => DriveCardItemViewModel.LookupBrush(Model.Status switch
    {
        CleanupItemStatus.Eligible => Model.RequiresReviewConfirmation ? "BadgeAmberText" : "BadgeGreenText",
        CleanupItemStatus.InUse => "BadgeAmberText",
        _ => "BadgeRedText"
    });

    public CleanupPreviewItemViewModel(CleanupPreviewItem model) => Model = model;
}

public sealed class CleanupHistoryRowViewModel
{
    public CleanupHistoryEntry Model { get; }
    public string Name => Model.Name;
    public string FullPath => Model.FullPath;
    public string TimestampText => Model.ExecutedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string ActionText => Model.Action == CleanupAction.RecycleBin ? "Recycle Bin" : "Permanent";
    public string FreedText => Model.Status == CleanupItemStatus.Succeeded ? PathUtil.FormatBytes(Model.FreedBytes) : "0 B";
    public string Message => Model.Message;

    public string StatusLabel => Model.Status switch
    {
        CleanupItemStatus.Succeeded => "SUCCEEDED",
        CleanupItemStatus.InUse => "IN USE",
        CleanupItemStatus.NotFound => "MISSING",
        CleanupItemStatus.Blocked => "BLOCKED",
        _ => "FAILED"
    };

    public Brush BadgeBg => DriveCardItemViewModel.LookupBrush(Model.Status switch
    {
        CleanupItemStatus.Succeeded => "BadgeGreenBg",
        CleanupItemStatus.InUse => "BadgeAmberBg",
        _ => "BadgeRedBg"
    });

    public Brush BadgeFg => DriveCardItemViewModel.LookupBrush(Model.Status switch
    {
        CleanupItemStatus.Succeeded => "BadgeGreenText",
        CleanupItemStatus.InUse => "BadgeAmberText",
        _ => "BadgeRedText"
    });

    public CleanupHistoryRowViewModel(CleanupHistoryEntry model) => Model = model;
}

public sealed partial class ClassificationRuleRowViewModel : ObservableObject
{
    public ClassificationRuleDefinition Model { get; }
    public string RuleId => Model.RuleId;
    public string Name => Model.Name;
    public string Description => Model.Description;
    public DeletabilityCategory Category => Model.Category;
    public ClassificationPatternKind PatternKind => Model.PatternKind;
    public string Pattern => Model.Pattern;
    public string? RequiredParentPathContains => Model.RequiredParentPathContains;
    public int? MinAgeDays => Model.MinAgeDays;
    public bool IsBuiltIn => Model.IsBuiltIn;
    public int Priority => Model.Priority;
    public bool CanToggleEnabled => !(Model.IsBuiltIn && Model.Category == DeletabilityCategory.Protected);
    public bool CanDelete => !Model.IsBuiltIn;
    public string OriginLabel => Model.IsBuiltIn ? "Built-in" : "Custom";

    public string CategoryLabel => Model.Category switch
    {
        DeletabilityCategory.SafeToDelete => "Safe",
        DeletabilityCategory.ReviewBeforeDeleting => "Review",
        DeletabilityCategory.Protected => "Protected",
        _ => "Unknown"
    };

    public Brush BadgeBg => DriveCardItemViewModel.LookupBrush(Model.Category switch
    {
        DeletabilityCategory.SafeToDelete => "BadgeGreenBg",
        DeletabilityCategory.ReviewBeforeDeleting => "BadgeAmberBg",
        DeletabilityCategory.Protected => "BadgeRedBg",
        _ => "BgCardAlt"
    });

    public Brush BadgeFg => DriveCardItemViewModel.LookupBrush(Model.Category switch
    {
        DeletabilityCategory.SafeToDelete => "BadgeGreenText",
        DeletabilityCategory.ReviewBeforeDeleting => "BadgeAmberText",
        DeletabilityCategory.Protected => "BadgeRedText",
        _ => "TextSecondary"
    });

    public string PatternSummary => string.IsNullOrWhiteSpace(Model.RequiredParentPathContains)
        ? $"{Model.PatternKind}: {Model.Pattern}"
        : $"{Model.PatternKind}: {Model.Pattern} in {Model.RequiredParentPathContains}";

    [ObservableProperty]
    private bool _isEnabled;

    public ClassificationRuleRowViewModel(ClassificationRuleDefinition model)
    {
        Model = model;
        _isEnabled = model.IsEnabled;
    }
}

public sealed partial class ClassificationViewModel : ObservableObject
{
    private readonly IDriveDiscoveryService _driveDiscovery;
    private readonly IStorageStatisticsService _stats;
    private readonly IFileClassificationService _classification;
    private readonly ICleanupService _cleanupService;
    private readonly IScanRepository _scanRepository;
    private readonly IAiFolderAdvisorService _aiAdvisor;
    private readonly INavigationService _navigation;
    private readonly DiskAnalyzerViewModel _analyzerVm;
    private readonly IScanCoordinator _coordinator;
    private readonly IUiDispatcher _dispatcher;
    private readonly IToastService _toasts;
    private readonly IDialogService _dialogs;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _cleanupCts;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isClassifying;

    public bool IsBusy => IsLoading || IsClassifying;

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsClassifyingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));

    [ObservableProperty]
    private bool _hasScanData;

    [ObservableProperty]
    private string? _selectedDriveRoot;

    [ObservableProperty]
    private ScanSessionInfo? _selectedScan;

    [ObservableProperty]
    private string _activeTab = "Items";

    public bool IsItemsTab => ActiveTab == "Items";
    public bool IsHistoryTab => ActiveTab == "History";
    public bool IsRulesTab => ActiveTab == "Rules";

    partial void OnActiveTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsItemsTab));
        OnPropertyChanged(nameof(IsHistoryTab));
        OnPropertyChanged(nameof(IsRulesTab));
    }

    [ObservableProperty]
    private string _selectedFilter = "All";

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _safeTotalText = "—";

    [ObservableProperty]
    private string _safeCountText = "0 items";

    [ObservableProperty]
    private string _reviewTotalText = "—";

    [ObservableProperty]
    private string _reviewCountText = "0 items";

    [ObservableProperty]
    private string _staleTotalText = "—";

    [ObservableProperty]
    private string _staleCountText = "0 folders";

    [ObservableProperty]
    private string _protectedTotalText = "—";

    [ObservableProperty]
    private string _protectedCountText = "0 items";

    [ObservableProperty]
    private ClassifiedItemRowViewModel? _selectedItem;

    // === Cleanup selection state ===
    [ObservableProperty]
    private int _selectedCleanupCount;

    [ObservableProperty]
    private string _selectedCleanupBytesText = "0 B";

    [ObservableProperty]
    private bool _hasSelectedCleanupItems;

    // === Preview & Confirm modal state ===
    [ObservableProperty]
    private bool _isPreviewOpen;

    [ObservableProperty]
    private bool _isPreviewLoading;

    [ObservableProperty]
    private bool _isExecutingCleanup;

    [ObservableProperty]
    private CleanupPreview? _currentPreview;

    [ObservableProperty]
    private string _previewSummaryText = string.Empty;

    [ObservableProperty]
    private bool _useRecycleBin = true;

    public bool UsePermanentDelete
    {
        get => !UseRecycleBin;
        set
        {
            if (value) UseRecycleBin = false;
        }
    }

    partial void OnUseRecycleBinChanged(bool value)
    {
        OnPropertyChanged(nameof(UsePermanentDelete));
    }

    [ObservableProperty]
    private bool _reviewItemsConfirmed;

    [ObservableProperty]
    private bool _previewHasReviewItems;

    [ObservableProperty]
    private string _cleanupProgressText = string.Empty;

    [ObservableProperty]
    private double _cleanupProgressPercent;

    public string PreviewModalTitle => IsExecutingCleanup ? "Cleaning Up Selected Items..." : "Preview & Confirm Cleanup";

    [ObservableProperty]
    private string? _executionBannerText;

    public bool CanConfirmCleanup =>
        !IsPreviewLoading &&
        !IsExecutingCleanup &&
        CurrentPreview is { EligibleCount: > 0 } &&
        (!CurrentPreview.HasReviewItems || ReviewItemsConfirmed);

    partial void OnIsPreviewLoadingChanged(bool value) => OnPropertyChanged(nameof(CanConfirmCleanup));
    partial void OnIsExecutingCleanupChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfirmCleanup));
        OnPropertyChanged(nameof(PreviewModalTitle));
    }
    partial void OnCurrentPreviewChanged(CleanupPreview? value)
    {
        PreviewHasReviewItems = value?.HasReviewItems == true;
        OnPropertyChanged(nameof(CanConfirmCleanup));
    }
    partial void OnReviewItemsConfirmedChanged(bool value) => OnPropertyChanged(nameof(CanConfirmCleanup));

    // === Cleanup History state ===
    [ObservableProperty]
    private string _totalReclaimedHistoryText = "0 B";

    [ObservableProperty]
    private int _historyCount;

    // === Custom Rules form state ===
    [ObservableProperty]
    private string _newRuleName = string.Empty;

    [ObservableProperty]
    private DeletabilityCategory _newRuleCategory = DeletabilityCategory.ReviewBeforeDeleting;

    [ObservableProperty]
    private ClassificationPatternKind _newRulePatternKind = ClassificationPatternKind.PathContains;

    [ObservableProperty]
    private string _newRulePattern = string.Empty;

    [ObservableProperty]
    private string _newRuleParentScope = string.Empty;

    [ObservableProperty]
    private string _newRuleReason = string.Empty;

    [ObservableProperty]
    private string _newRuleConsequences = string.Empty;

    [ObservableProperty]
    private string _newRuleAction = string.Empty;

    [ObservableProperty]
    private string _newRuleCommand = string.Empty;

    [ObservableProperty]
    private string? _ruleFormError;

    public ObservableCollection<string> Drives { get; } = new();
    public ObservableCollection<ClassifiedItemRowViewModel> Items { get; } = new();
    public ObservableCollection<CleanupPreviewItemViewModel> PreviewItems { get; } = new();
    public ObservableCollection<CleanupHistoryRowViewModel> HistoryItems { get; } = new();
    public ObservableCollection<ClassificationRuleRowViewModel> Rules { get; } = new();

    public IReadOnlyList<DeletabilityCategory> RuleCategories { get; } =
    [
        DeletabilityCategory.ReviewBeforeDeleting,
        DeletabilityCategory.SafeToDelete,
        DeletabilityCategory.Protected
    ];

    public IReadOnlyList<ClassificationPatternKind> PatternKinds { get; } =
    [
        ClassificationPatternKind.PathContains,
        ClassificationPatternKind.PathPrefix,
        ClassificationPatternKind.FolderNameExact,
        ClassificationPatternKind.FileExtensionInFolder
    ];

    public ClassificationViewModel(
        IDriveDiscoveryService driveDiscovery,
        IStorageStatisticsService stats,
        IFileClassificationService classification,
        ICleanupService cleanupService,
        IScanRepository scanRepository,
        IAiFolderAdvisorService aiAdvisor,
        INavigationService navigation,
        DiskAnalyzerViewModel analyzerVm,
        IScanCoordinator coordinator,
        IUiDispatcher dispatcher,
        IToastService toasts,
        IDialogService dialogs)
    {
        _driveDiscovery = driveDiscovery;
        _stats = stats;
        _classification = classification;
        _cleanupService = cleanupService;
        _scanRepository = scanRepository;
        _aiAdvisor = aiAdvisor;
        _navigation = navigation;
        _analyzerVm = analyzerVm;
        _coordinator = coordinator;
        _dispatcher = dispatcher;
        _toasts = toasts;
        _dialogs = dialogs;

        _coordinator.ScanFinished += OnScanFinished;
    }

    public async Task LoadDrivesAsync(string? preferredDrive = null)
    {
        IsLoading = true;
        try
        {
            var drives = await _driveDiscovery.GetDrivesAsync();
            var readyRoots = drives.Where(d => d.IsReady).Select(d => d.RootPath).ToList();

            var prev = preferredDrive ?? SelectedDriveRoot;
            Drives.Clear();
            foreach (var r in readyRoots)
            {
                Drives.Add(r);
            }

            SelectedDriveRoot = readyRoots.FirstOrDefault(r => r.Equals(prev, StringComparison.OrdinalIgnoreCase))
                                ?? readyRoots.FirstOrDefault();

            await LoadCurrentDriveAsync(forceReclassify: false);
            await RefreshHistoryAsync();
            await LoadRulesAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error loading classification data: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task OpenForDriveAsync(string driveRoot, string filter = "All")
    {
        SelectedFilter = filter;
        ActiveTab = "Items";
        await LoadDrivesAsync(driveRoot);
    }

    partial void OnSelectedDriveRootChanged(string? value)
    {
        if (!IsLoading && !string.IsNullOrWhiteSpace(value))
        {
            _ = LoadCurrentDriveAsync(forceReclassify: false);
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!IsLoading && HasScanData)
        {
            _ = RefreshItemsAsync();
        }
    }

    [RelayCommand]
    private void ShowItemsTab() => ActiveTab = "Items";

    [RelayCommand]
    private async Task ShowHistoryTabAsync()
    {
        ActiveTab = "History";
        await RefreshHistoryAsync();
    }

    [RelayCommand]
    private async Task ShowRulesTabAsync()
    {
        ActiveTab = "Rules";
        await LoadRulesAsync();
    }

    [RelayCommand]
    private async Task SetFilterAsync(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return;
        }

        SelectedFilter = filter;
        await RefreshItemsAsync();
    }

    [RelayCommand]
    private void SelectAllSafe()
    {
        foreach (var item in Items)
        {
            if (item.CanSelectForCleanup && item.Classification == DeletabilityCategory.SafeToDelete)
            {
                item.IsSelectedForCleanup = true;
            }
        }

        UpdateCleanupSelectionSummary();
    }

    [RelayCommand]
    private void SelectAllStale()
    {
        foreach (var item in Items)
        {
            if (item.CanSelectForCleanup && item.IsStaleBuild)
            {
                item.IsSelectedForCleanup = true;
            }
        }

        UpdateCleanupSelectionSummary();
    }

    [RelayCommand]
    private void SelectAllEligible()
    {
        foreach (var item in Items)
        {
            if (item.CanSelectForCleanup)
            {
                item.IsSelectedForCleanup = true;
            }
        }

        UpdateCleanupSelectionSummary();
    }

    [RelayCommand]
    private void ClearCleanupSelection()
    {
        foreach (var item in Items)
        {
            if (item.IsSelectedForCleanup)
            {
                item.IsSelectedForCleanup = false;
            }
        }

        UpdateCleanupSelectionSummary();
    }

    [RelayCommand]
    private async Task PreviewCleanupAsync()
    {
        var selected = Items.Where(i => i.IsSelectedForCleanup && i.CanSelectForCleanup).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        IsPreviewOpen = true;
        IsPreviewLoading = true;
        ReviewItemsConfirmed = false;
        UseRecycleBin = true;
        ExecutionBannerText = null;
        CleanupProgressText = string.Empty;
        PreviewItems.Clear();
        CurrentPreview = null;
        PreviewSummaryText = string.Empty;

        try
        {
            var requests = selected.Select(i => new CleanupRequestItem(
                SelectedScan?.Id,
                i.EntryId,
                i.FullPath,
                i.Name,
                i.IsDirectory,
                i.AllocatedSize,
                i.Classification)).ToList();

            var preview = await Task.Run(() => _cleanupService.PreviewAsync(requests));
            CurrentPreview = preview;
            foreach (var p in preview.Items)
            {
                PreviewItems.Add(new CleanupPreviewItemViewModel(p));
            }

            PreviewSummaryText =
                $"{preview.EligibleCount} eligible ({PathUtil.FormatBytes(preview.TotalEligibleBytes)}) · " +
                $"{preview.BlockedCount} blocked · {preview.InUseCount} in use · {preview.MissingCount} missing";
        }
        catch (Exception ex)
        {
            PreviewSummaryText = $"Preview failed: {ex.Message}";
            _toasts.Show($"Preview failed: {ex.Message}", ToastLevel.Error);
        }
        finally
        {
            IsPreviewLoading = false;
        }
    }

    [RelayCommand]
    private void ClosePreview()
    {
        if (IsExecutingCleanup)
        {
            _cleanupCts?.Cancel();
            CleanupProgressText = "Cancelling cleanup...";
            PreviewSummaryText = "Cancelling cleanup...";
            return;
        }

        IsPreviewOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmAndExecuteCleanupAsync()
    {
        if (CurrentPreview is null || !CanConfirmCleanup)
        {
            return;
        }

        var action = UseRecycleBin ? CleanupAction.RecycleBin : CleanupAction.PermanentDelete;
        if (action == CleanupAction.PermanentDelete)
        {
            var ok = _dialogs.Confirm(
                "Confirm Permanent Deletion",
                $"Permanently delete {CurrentPreview.EligibleCount} item(s) ({PathUtil.FormatBytes(CurrentPreview.TotalEligibleBytes)})?\n\nThis bypasses the Recycle Bin and cannot be undone.",
                isWarning: true,
                confirmText: "Permanently Delete");
            if (!ok)
            {
                return;
            }
        }

        IsExecutingCleanup = true;
        ExecutionBannerText = null;
        CleanupProgressPercent = 0;
        CleanupProgressText = $"Cleaning 0 of {CurrentPreview.EligibleCount} (0%) · 0 B freed";

        _cleanupCts?.Dispose();
        _cleanupCts = new CancellationTokenSource();
        var ct = _cleanupCts.Token;

        try
        {
            var progress = new Progress<CleanupProgress>(p =>
            {
                _dispatcher.Post(() =>
                {
                    var itemPct = p.TotalCount > 0 ? Math.Clamp((double)p.CompletedCount / p.TotalCount * 100.0, 0, 100) : 0;
                    CleanupProgressPercent = itemPct;
                    CleanupProgressText = $"Cleaning {p.CompletedCount} of {p.TotalCount} ({itemPct:0}%) · {PathUtil.FormatBytes(p.BytesFreedSoFar)} freed";
                });
            });

            var result = await Task.Run(() => _cleanupService.ExecuteAsync(CurrentPreview, action, ReviewItemsConfirmed, progress, ct), ct);

            // Sync PreviewItems: remove every item that was successfully deleted so only failed/in-use items (if any) remain.
            var succeededPaths = new HashSet<string>(
                result.Outcomes
                    .Where(o => o.Status == CleanupItemStatus.Succeeded)
                    .Select(o => o.FullPath),
                StringComparer.OrdinalIgnoreCase);
            for (var i = PreviewItems.Count - 1; i >= 0; i--)
            {
                if (succeededPaths.Contains(PreviewItems[i].FullPath))
                {
                    PreviewItems.RemoveAt(i);
                }
            }

            PreviewSummaryText = PreviewItems.Count == 0
                ? $"Cleaned {result.SucceededCount} item(s) · {PathUtil.FormatBytes(result.TotalBytesFreed)} freed."
                : $"{result.SucceededCount} cleaned ({PathUtil.FormatBytes(result.TotalBytesFreed)}) · {PreviewItems.Count} remaining (failed or in use).";

            ExecutionBannerText = result.FailedOrBlockedCount == 0
                ? $"Completed: freed {PathUtil.FormatBytes(result.TotalBytesFreed)} across {result.SucceededCount} item(s)."
                : $"Completed with issues: freed {PathUtil.FormatBytes(result.TotalBytesFreed)} ({result.SucceededCount} succeeded, {result.FailedOrBlockedCount} skipped/failed). Check Cleanup History for details.";

            _toasts.Show(
                result.FailedOrBlockedCount == 0
                    ? $"Cleaned {PathUtil.FormatBytes(result.TotalBytesFreed)} ({result.SucceededCount} items)"
                    : $"Freed {PathUtil.FormatBytes(result.TotalBytesFreed)} ({result.SucceededCount} ok, {result.FailedOrBlockedCount} failed/skipped)",
                result.FailedOrBlockedCount == 0 ? ToastLevel.Success : ToastLevel.Warning);

            await RefreshSummaryAndItemsAfterCleanupAsync();
            await RefreshHistoryAsync();
            CurrentPreview = null; // Prevent accidental double-execution
            CleanupProgressText = string.Empty;
        }
        catch (OperationCanceledException)
        {
            ExecutionBannerText = "Cleanup cancelled. Any items already deleted were recorded in Cleanup History.";
            PreviewSummaryText = "Cleanup cancelled.";
            _toasts.Show("Cleanup cancelled.", ToastLevel.Warning);
            await RefreshItemsAsync();
            await RefreshHistoryAsync();
        }
        catch (Exception ex)
        {
            ExecutionBannerText = $"Cleanup error: {ex.Message}";
            _toasts.Show(ex.Message, ToastLevel.Error);
        }
        finally
        {
            IsExecutingCleanup = false;
            _cleanupCts?.Dispose();
            _cleanupCts = null;
        }
    }

    [RelayCommand]
    private async Task RefreshHistoryAsync()
    {
        try
        {
            var history = await _cleanupService.GetHistoryAsync(250);
            var totalReclaimed = await _cleanupService.GetTotalReclaimedBytesAsync();

            HistoryItems.Clear();
            foreach (var h in history)
            {
                HistoryItems.Add(new CleanupHistoryRowViewModel(h));
            }

            HistoryCount = history.Count;
            TotalReclaimedHistoryText = PathUtil.FormatBytes(totalReclaimed);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Failed to load cleanup history: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (SelectedScan is null)
        {
            await LoadDrivesAsync();
            return;
        }

        IsClassifying = true;
        try
        {
            var scanId = SelectedScan.Id;
            var displayedPaths = Items.Select(i => i.FullPath).ToList();
            var pruned = await Task.Run(() => _scanRepository.ReconcileMissingEntriesAsync(scanId, displayedPaths));
            await RefreshSummaryAndItemsAfterCleanupAsync();
            await RefreshHistoryAsync();
            if (IsRulesTab)
            {
                await LoadRulesAsync();
            }

            _toasts.Show(
                pruned > 0 ? $"Refreshed — updated/removed {pruned} item(s)." : "Refreshed — all listed items still match disk.",
                pruned > 0 ? ToastLevel.Success : ToastLevel.Info);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Refresh failed: {ex.Message}", ToastLevel.Error);
        }
        finally
        {
            IsClassifying = false;
        }
    }

    [RelayCommand]
    private async Task ReclassifyCurrentScanAsync()
    {
        if (SelectedScan is null)
        {
            return;
        }

        IsClassifying = true;
        try
        {
            var scanId = SelectedScan.Id;
            var displayedPaths = Items.Select(i => i.FullPath).ToList();
            await Task.Run(() => _scanRepository.ReconcileMissingEntriesAsync(scanId, displayedPaths));
            await LoadCurrentDriveAsync(forceReclassify: true);
            _toasts.Show("Re-classified scan using active rules.", ToastLevel.Success);
        }
        finally
        {
            IsClassifying = false;
        }
    }

    [RelayCommand]
    private async Task InspectInAnalyzerAsync(ClassifiedItemRowViewModel? item)
    {
        var target = item ?? SelectedItem;
        if (target is null || string.IsNullOrWhiteSpace(SelectedDriveRoot))
        {
            return;
        }

        var entryId = target.IsDirectory ? target.EntryId : (target.ParentEntryId ?? target.EntryId);
        await _analyzerVm.OpenAtEntryAsync(SelectedDriveRoot, entryId);
        _navigation.NavigateTo(_analyzerVm);
    }

    [RelayCommand]
    private void OpenInExplorer(string? path)
    {
        var target = path ?? SelectedItem?.FullPath;
        if (!string.IsNullOrWhiteSpace(target))
        {
            ExplorerLauncher.RevealInExplorer(target);
        }
    }

    [RelayCommand]
    private void AskAi(ClassifiedItemRowViewModel? item)
    {
        var target = item ?? SelectedItem;
        if (target is null)
        {
            return;
        }

        var samples = new List<string>();
        if (target.IsDirectory)
        {
            try
            {
                foreach (var child in System.IO.Directory.EnumerateFileSystemEntries(target.FullPath).Take(10))
                {
                    samples.Add(System.IO.Path.GetFileName(child));
                }
            }
            catch
            {
            }
        }

        var req = new AiFolderAdviceRequest(
            target.FullPath,
            target.Name,
            target.IsDirectory,
            target.AllocatedSize,
            target.FileCount,
            target.ModifiedUtc,
            samples,
            BuiltInClassification: target.Classification.ToString(),
            BuiltInRuleName: target.RuleName,
            BuiltInReason: target.Reason);

        var dlg = new Views.AskAiDialogWindow(_aiAdvisor, req)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        dlg.ShowDialog();
    }

    [RelayCommand]
    private void CopyCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        try
        {
            Clipboard.SetText(command);
            _toasts.Show($"Copied: {command}", ToastLevel.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Clipboard error: {ex.Message}", ToastLevel.Error);
        }
    }

    [RelayCommand]
    private async Task ToggleRuleEnabledAsync(ClassificationRuleRowViewModel? rule)
    {
        if (rule is null)
        {
            return;
        }

        try
        {
            await _classification.SetRuleEnabledAsync(rule.RuleId, rule.IsEnabled);
            _toasts.Show($"{rule.Name} {(rule.IsEnabled ? "enabled" : "disabled")}. Re-classify to apply.", ToastLevel.Info);
        }
        catch (Exception ex)
        {
            rule.IsEnabled = !rule.IsEnabled;
            _toasts.Show(ex.Message, ToastLevel.Warning);
        }
    }

    [RelayCommand]
    private async Task AddCustomRuleAsync()
    {
        RuleFormError = null;
        try
        {
            var def = new ClassificationRuleDefinition(
                RuleId: $"custom.{Guid.NewGuid():N}",
                Name: NewRuleName,
                Description: "User-defined classification rule.",
                Category: NewRuleCategory,
                PatternKind: NewRulePatternKind,
                Pattern: NewRulePattern,
                RequiredParentPathContains: string.IsNullOrWhiteSpace(NewRuleParentScope) ? null : NewRuleParentScope.Trim(),
                MinAgeDays: null,
                AppliesToDirectories: true,
                AppliesToFiles: true,
                CanDeleteDirectly: NewRuleCategory != DeletabilityCategory.Protected,
                Confidence: 0.85,
                Reason: string.IsNullOrWhiteSpace(NewRuleReason) ? "Matched user-defined rule." : NewRuleReason,
                Consequences: string.IsNullOrWhiteSpace(NewRuleConsequences) ? "Review carefully before deleting." : NewRuleConsequences,
                RecommendedAction: string.IsNullOrWhiteSpace(NewRuleAction) ? "Inspect before cleanup." : NewRuleAction,
                SuggestedCommand: string.IsNullOrWhiteSpace(NewRuleCommand) ? null : NewRuleCommand,
                IsBuiltIn: false,
                IsEnabled: true,
                Priority: 850);

            await _classification.SaveCustomRuleAsync(def);

            NewRuleName = string.Empty;
            NewRulePattern = string.Empty;
            NewRuleParentScope = string.Empty;
            NewRuleReason = string.Empty;
            NewRuleConsequences = string.Empty;
            NewRuleAction = string.Empty;
            NewRuleCommand = string.Empty;

            await LoadRulesAsync();
            _toasts.Show("Custom rule saved. Click Re-classify to update results.", ToastLevel.Success);
        }
        catch (Exception ex)
        {
            RuleFormError = ex.Message;
        }
    }

    [RelayCommand]
    private void ClearCustomRuleForm()
    {
        RuleFormError = null;
        NewRuleName = string.Empty;
        NewRuleCategory = DeletabilityCategory.ReviewBeforeDeleting;
        NewRulePatternKind = ClassificationPatternKind.PathContains;
        NewRulePattern = string.Empty;
        NewRuleParentScope = string.Empty;
        NewRuleReason = string.Empty;
        NewRuleConsequences = string.Empty;
        NewRuleAction = string.Empty;
        NewRuleCommand = string.Empty;
    }

    [RelayCommand]
    private async Task DeleteCustomRuleAsync(ClassificationRuleRowViewModel? rule)
    {
        if (rule is null || rule.IsBuiltIn)
        {
            return;
        }

        if (!_dialogs.Confirm("Delete Custom Rule", $"Delete rule '{rule.Name}'?", isWarning: true))
        {
            return;
        }

        try
        {
            await _classification.DeleteCustomRuleAsync(rule.RuleId);
            await LoadRulesAsync();
            _toasts.Show($"Deleted rule '{rule.Name}'.", ToastLevel.Info);
        }
        catch (Exception ex)
        {
            _toasts.Show(ex.Message, ToastLevel.Error);
        }
    }

    private void UpdateCleanupSelectionSummary()
    {
        var selected = Items.Where(i => i.IsSelectedForCleanup && i.CanSelectForCleanup).ToList();
        SelectedCleanupCount = selected.Count;
        SelectedCleanupBytesText = PathUtil.FormatBytes(selected.Sum(i => i.AllocatedSize));
        HasSelectedCleanupItems = selected.Count > 0;
    }

    private async Task RefreshSummaryAndItemsAfterCleanupAsync()
    {
        if (SelectedScan is null)
        {
            return;
        }

        var summary = await _classification.GetSummaryAsync(SelectedScan.Id);
        if (summary is not null)
        {
            ApplySummary(summary);
        }
        else
        {
            ResetKpis();
        }

        await RefreshItemsAsync();
    }

    private async Task LoadCurrentDriveAsync(bool forceReclassify)
    {
        var previous = _loadCts;
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try { previous?.Cancel(); } catch { }
        previous?.Dispose();
        var ct = cts.Token;

        Items.Clear();
        SelectedItem = null;
        SelectedScan = null;
        HasScanData = false;
        ResetKpis();
        UpdateCleanupSelectionSummary();

        if (string.IsNullOrWhiteSpace(SelectedDriveRoot))
        {
            return;
        }

        IsClassifying = true;
        try
        {
            var latest = await _stats.GetLatestCompletedScanAsync(SelectedDriveRoot, ct);
            ct.ThrowIfCancellationRequested();
            if (latest is null)
            {
                StatusMessage = $"No completed scan for {SelectedDriveRoot}. Scan the drive from Overview first.";
                return;
            }

            SelectedScan = latest;
            HasScanData = true;
            StatusMessage = forceReclassify ? "Re-classifying scan entries..." : "Loading classification results...";

            var summary = await Task.Run(() => _classification.ClassifyScanAsync(latest.Id, forceReclassify, ct), ct);
            ct.ThrowIfCancellationRequested();
            ApplySummary(summary);
            await RefreshItemsAsync();

            var scanTime = (latest.CompletedAt ?? latest.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            StatusMessage = summary.ClassifiedAtUtc.HasValue
                ? $"Data from scan: {scanTime} · Classified {summary.ClassifiedAtUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm} · Select eligible items to preview Recycle Bin cleanup."
                : $"Data from scan: {scanTime} · Select eligible items to preview Recycle Bin cleanup.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                StatusMessage = $"Classification failed: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsClassifying = false;
            }
        }
    }

    private async Task RefreshItemsAsync()
    {
        if (SelectedScan is null)
        {
            Items.Clear();
            UpdateCleanupSelectionSummary();
            return;
        }

        DeletabilityCategory? cat = SelectedFilter switch
        {
            "SafeToDelete" => DeletabilityCategory.SafeToDelete,
            "ReviewBeforeDeleting" => DeletabilityCategory.ReviewBeforeDeleting,
            "Protected" => DeletabilityCategory.Protected,
            "Unknown" => DeletabilityCategory.Unknown,
            _ => null
        };
        var staleOnly = SelectedFilter == "StaleBuilds";

        var results = await _classification.QueryItemsAsync(new ClassificationQuery(
            SelectedScan.Id,
            Category: cat,
            StaleBuildsOnly: staleOnly,
            SearchText: SearchText,
            Limit: 500));

        Items.Clear();
        foreach (var r in results)
        {
            Items.Add(new ClassifiedItemRowViewModel(r, UpdateCleanupSelectionSummary));
        }

        SelectedItem = Items.FirstOrDefault();
        UpdateCleanupSelectionSummary();
    }

    private async Task LoadRulesAsync()
    {
        var rules = await _classification.GetRulesAsync();
        Rules.Clear();
        foreach (var r in rules)
        {
            Rules.Add(new ClassificationRuleRowViewModel(r));
        }
    }

    private void ApplySummary(ClassificationSummary s)
    {
        SafeTotalText = PathUtil.FormatBytes(s.SafeBytes);
        SafeCountText = $"{s.SafeCount:N0} items";
        ReviewTotalText = PathUtil.FormatBytes(s.ReviewBytes);
        ReviewCountText = $"{s.ReviewCount:N0} items";
        StaleTotalText = PathUtil.FormatBytes(s.StaleBuildBytes);
        StaleCountText = $"{s.StaleBuildCount:N0} folders (> 3 mo)";
        ProtectedTotalText = PathUtil.FormatBytes(s.ProtectedBytes);
        ProtectedCountText = $"{s.ProtectedCount:N0} blocked items";
    }

    private void ResetKpis()
    {
        SafeTotalText = "—";
        SafeCountText = "0 items";
        ReviewTotalText = "—";
        ReviewCountText = "0 items";
        StaleTotalText = "—";
        StaleCountText = "0 folders";
        ProtectedTotalText = "—";
        ProtectedCountText = "0 items";
    }

    private void OnScanFinished(object? sender, ScanSessionInfo info)
    {
        if (info.Status != ScanStatus.Completed)
        {
            return;
        }

        _dispatcher.Post(async () =>
        {
            if (SelectedDriveRoot is not null && SelectedDriveRoot.Equals(info.DriveLetter, StringComparison.OrdinalIgnoreCase))
            {
                await LoadCurrentDriveAsync(forceReclassify: false);
            }
        });
    }
}
