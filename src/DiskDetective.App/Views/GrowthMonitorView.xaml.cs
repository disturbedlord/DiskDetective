using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskDetective.App.ViewModels;

namespace DiskDetective.App.Views;

public partial class GrowthMonitorView : UserControl
{
    public GrowthMonitorView()
    {
        InitializeComponent();
    }

    private void GrowthTreemapContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is GrowthMonitorViewModel vm)
        {
            vm.UpdateGrowthTreemapSize(Math.Max(0, e.NewSize.Width - 14), Math.Max(0, e.NewSize.Height - 14));
        }
    }

    private void LiveTreemapContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is GrowthMonitorViewModel vm)
        {
            vm.UpdateLiveTreemapSize(Math.Max(0, e.NewSize.Width - 14), Math.Max(0, e.NewSize.Height - 14));
        }
    }

    private void LiveChangesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (!HasAncestor<DataGridRow>(source) ||
            HasAncestor<System.Windows.Controls.Primitives.DataGridColumnHeader>(source) ||
            HasAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) ||
            HasAncestor<Button>(source) ||
            HasAncestor<CheckBox>(source))
        {
            return;
        }

        if (DataContext is GrowthMonitorViewModel vm && LiveChangesGrid.SelectedItem is LiveChangeRowViewModel row)
        {
            vm.OpenPathInExplorerCommand.Execute(row.FullPath);
        }
    }

    private static bool HasAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        DependencyObject? node = current;
        while (node is not null)
        {
            if (node is T)
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }
}
