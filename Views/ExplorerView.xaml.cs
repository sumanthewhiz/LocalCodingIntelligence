using System.Windows;
using System.Windows.Controls;
using LocalCodingIntelligence.Models;
using LocalCodingIntelligence.ViewModels;

namespace LocalCodingIntelligence.Views;

public partial class ExplorerView : UserControl
{
    public ExplorerView()
    {
        InitializeComponent();
    }

    private void OnItemExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: FileNode node }
            && DataContext is ExplorerViewModel vm)
        {
            vm.EnsureLoaded(node);
        }
    }

    private void OnItemDoubleClick(object sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem { DataContext: FileNode node } item
            && DataContext is ExplorerViewModel vm)
        {
            // Only act on the directly-clicked node.
            if (!item.IsSelected) return;
            if (node.IsDirectory)
                node.IsExpanded = !node.IsExpanded;
            else
                vm.RequestOpen(node);
            e.Handled = true;
        }
    }
}
