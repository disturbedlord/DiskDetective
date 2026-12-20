using System.Windows;
using System.Windows.Controls;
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
}
