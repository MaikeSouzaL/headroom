using System.Windows;
using System.Windows.Controls;
using Headroom.App.ViewModels;

namespace Headroom.App.Views;

public partial class ShredderView : UserControl
{
    public ShredderView()
    {
        InitializeComponent();
        DragOver += OnDragOver;
        Drop += OnDrop;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        bool allowed = DataContext is ShredderViewModel { CanEditList: true } && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (DataContext is ShredderViewModel viewModel && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            viewModel.AddPaths(paths);
        }

        e.Handled = true;
    }
}
