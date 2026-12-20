using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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

    private void OtherItemsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject dep)
        {
            return;
        }

        // Ignore double-clicks on column headers or empty grid area.
        while (dep is not null and not DataGridRow)
        {
            dep = VisualTreeHelper.GetParent(dep);
        }

        if (dep is DataGridRow { Item: OverviewOtherRowViewModel row } &&
            DataContext is OverviewViewModel vm)
        {
            vm.OpenOtherRowInExplorerCommand.Execute(row);
        }
    }
}
