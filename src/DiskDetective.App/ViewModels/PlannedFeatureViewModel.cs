using CommunityToolkit.Mvvm.ComponentModel;

namespace DiskDetective.App.ViewModels;

public sealed class PlannedFeatureViewModel : ObservableObject
{
    public string Title { get; }
    public string Phase { get; }
    public string Description { get; }

    public PlannedFeatureViewModel(string title, string phase, string description)
    {
        Title = title;
        Phase = phase;
        Description = description;
    }
}
