using System;
using System.Windows;
using System.Windows.Controls;
using DiskDetective.App.ViewModels;

namespace DiskDetective.App.Views;

public partial class ProcessActivityView : UserControl
{
    public ProcessActivityView()
    {
        InitializeComponent();
    }

    private void ProcessTreemapContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ProcessActivityViewModel vm)
        {
            vm.UpdateTreemapSize(Math.Max(0, e.NewSize.Width - 14), Math.Max(0, e.NewSize.Height - 14));
        }
    }
}
