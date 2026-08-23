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
        // Persist synchronously here: App.OnExit is async void and the process can terminate
        // before it finishes. Capture UI state on this thread, then run the file I/O on a
        // background thread and block until it completes so nothing is lost on close.
        if (DataContext is MainViewModel vm)
        {
            try
            {
                vm.PrepareShutdownOnUi();
                Task.Run(() => vm.ShutdownAsync()).GetAwaiter().GetResult();
            }
            catch { /* best effort */ }
        }
    }
}
