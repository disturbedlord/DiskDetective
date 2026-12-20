using System.Windows;
using System.Windows.Controls;
using DiskDetective.App.ViewModels;

namespace DiskDetective.App.Views;

public partial class OverviewView : UserControl
{
    public OverviewView()
    {
        InitializeComponent();
    }

    private void TreemapHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is OverviewViewModel vm && sender is FrameworkElement el)
        {
            var innerW = el.ActualWidth - 10;
            var innerH = el.ActualHeight - 10;
            vm.UpdateTreemapSize(innerW, innerH);
        }
    }
}
