using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskDetective.App.ViewModels;

namespace DiskDetective.App.Views;

public partial class LargeFilesView : UserControl
{
    public LargeFilesView()
    {
        InitializeComponent();
    }

    private void LargeFilesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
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

        if (DataContext is LargeFilesViewModel vm && LargeFilesGrid.SelectedItem is SearchResultRow row)
        {
            vm.OpenContainingFolderCommand.Execute(row);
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
