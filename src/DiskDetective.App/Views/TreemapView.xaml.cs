using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskDetective.App.ViewModels;

namespace DiskDetective.App.Views;

public partial class TreemapView : UserControl
{
    public TreemapView()
    {
        InitializeComponent();
    }

    private void TreemapCanvasHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is TreemapViewModel vm && sender is FrameworkElement el)
        {
            vm.UpdateTreemapSize(el.ActualWidth - 10, el.ActualHeight - 10);
        }
    }

    private void OtherItemsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject dep)
        {
            return;
        }

        while (dep is not null and not DataGridRow)
        {
            dep = VisualTreeHelper.GetParent(dep);
        }

        if (dep is DataGridRow { Item: OverviewOtherRowViewModel row } &&
            DataContext is TreemapViewModel vm)
        {
            vm.OpenOtherRowInExplorerCommand.Execute(row);
        }
    }
}
