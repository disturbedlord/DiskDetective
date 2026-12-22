using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DiskDetective.App.ViewModels;

public sealed partial class ExploreViewModel : ObservableObject
{
    public TreemapViewModel TreemapVm { get; }
    public DiskAnalyzerViewModel DiskAnalyzerVm { get; }
    public LargeFilesViewModel LargeFilesVm { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTreemapTab))]
    [NotifyPropertyChangedFor(nameof(IsFolderTreeTab))]
    [NotifyPropertyChangedFor(nameof(IsLargeFilesTab))]
    [NotifyPropertyChangedFor(nameof(ActiveContent))]
    private string _activeSubTab = "Treemap";

    public bool IsTreemapTab => ActiveSubTab == "Treemap";
    public bool IsFolderTreeTab => ActiveSubTab == "FolderTree";
    public bool IsLargeFilesTab => ActiveSubTab == "LargeFiles";

    public object ActiveContent => ActiveSubTab switch
    {
        "FolderTree" => DiskAnalyzerVm,
        "LargeFiles" => LargeFilesVm,
        _ => TreemapVm
    };

    public ExploreViewModel(
        TreemapViewModel treemapVm,
        DiskAnalyzerViewModel diskAnalyzerVm,
        LargeFilesViewModel largeFilesVm)
    {
        TreemapVm = treemapVm;
        DiskAnalyzerVm = diskAnalyzerVm;
        LargeFilesVm = largeFilesVm;
    }

    public async Task EnsureActiveLoadedAsync()
    {
        if (IsTreemapTab && !TreemapVm.HasScannedDrive)
        {
            await TreemapVm.LoadDrivesAsync();
        }
        else if (IsFolderTreeTab && !DiskAnalyzerVm.HasScannedDrive)
        {
            await DiskAnalyzerVm.LoadDrivesAsync();
        }
        else if (IsLargeFilesTab && !LargeFilesVm.HasScannedDrive)
        {
            await LargeFilesVm.LoadDrivesAsync();
        }
    }

    [RelayCommand]
    private async Task ShowTreemapAsync()
    {
        ActiveSubTab = "Treemap";
        if (!TreemapVm.HasScannedDrive)
        {
            await TreemapVm.LoadDrivesAsync();
        }
    }

    [RelayCommand]
    private async Task ShowFolderTreeAsync()
    {
        ActiveSubTab = "FolderTree";
        if (!DiskAnalyzerVm.HasScannedDrive)
        {
            await DiskAnalyzerVm.LoadDrivesAsync();
        }
    }

    [RelayCommand]
    private async Task ShowLargeFilesAsync()
    {
        ActiveSubTab = "LargeFiles";
        if (!LargeFilesVm.HasScannedDrive)
        {
            await LargeFilesVm.LoadDrivesAsync();
        }
    }
}
