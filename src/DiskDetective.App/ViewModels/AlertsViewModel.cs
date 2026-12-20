using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DiskDetective.App.ViewModels;

/// <summary>
/// Dedicated sidebar page ViewModel for Alerts &amp; Thresholds, backed by GrowthMonitorViewModel's
/// live monitoring and alert history state.
/// </summary>
public sealed partial class AlertsViewModel : ObservableObject
{
    public GrowthMonitorViewModel Monitor { get; }

    public AlertsViewModel(GrowthMonitorViewModel monitor)
    {
        Monitor = monitor;
    }

    public async Task LoadAsync()
    {
        Monitor.PrepareAlertsView();
        await Monitor.RefreshAlertsPublicAsync();
    }
}
