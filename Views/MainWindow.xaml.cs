using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using LocalCodingIntelligence.ViewModels;

namespace LocalCodingIntelligence.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnCloseTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DocumentViewModel doc }
            && DataContext is MainViewModel vm)
        {
            vm.CloseDocument(doc);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // Persistence happens in App.OnExit via ShutdownAsync.
    }
}
