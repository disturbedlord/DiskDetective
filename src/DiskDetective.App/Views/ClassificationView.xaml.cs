using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskDetective.App.ViewModels;

namespace DiskDetective.App.Views;

public partial class ClassificationView : UserControl
{
    public ClassificationView()
    {
        InitializeComponent();
    }

    private void CandidatesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // Only launch Explorer when double-clicking an actual data row, never column headers, scrollbars, or interactive controls.
        if (!HasAncestor<DataGridRow>(source) ||
            HasAncestor<System.Windows.Controls.Primitives.DataGridColumnHeader>(source) ||
            HasAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) ||
            HasAncestor<CheckBox>(source) ||
            HasAncestor<Button>(source))
        {
            return;
        }

        if (DataContext is ClassificationViewModel vm && vm.SelectedItem is not null)
        {
            vm.OpenInExplorerCommand.Execute(vm.SelectedItem.FullPath);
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
