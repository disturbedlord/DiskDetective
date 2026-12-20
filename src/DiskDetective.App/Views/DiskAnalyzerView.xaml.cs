using System.Windows.Controls;
using System.Windows.Input;
using DiskDetective.App.ViewModels;

namespace DiskDetective.App.Views;

public partial class DiskAnalyzerView : UserControl
{
    public DiskAnalyzerView()
    {
        InitializeComponent();
    }

    private void AnalyzerGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is DiskAnalyzerViewModel vm && AnalyzerGrid.SelectedItem is AnalyzerEntryRow row)
        {
            vm.OpenEntryCommand.Execute(row);
        }
    }
}
