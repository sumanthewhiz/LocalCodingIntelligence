using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit.Highlighting;
using LocalCodingIntelligence.ViewModels;

namespace LocalCodingIntelligence.Views;

public partial class CodeDocumentView : UserControl
{
    private DocumentViewModel? _vm;

    public CodeDocumentView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;

        _vm = e.NewValue as DocumentViewModel;
        if (_vm is null) return;

        _vm.PropertyChanged += OnVmPropertyChanged;
        ApplyHighlighting(_vm.FilePath);
        UpdateText();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentViewModel.Text))
            UpdateText();
    }

    private void UpdateText()
    {
        if (_vm is null) return;
        if (Editor.Text == _vm.Text) return;
        var caret = Editor.CaretOffset;
        var vScroll = Editor.VerticalOffset;
        Editor.Text = _vm.Text;
        // Restore position where feasible.
        if (caret <= Editor.Document.TextLength)
            Editor.CaretOffset = caret;
        Editor.ScrollToVerticalOffset(vScroll);
    }

    private void ApplyHighlighting(string path)
    {
        try
        {
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext))
                Editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinitionByExtension(ext);
        }
        catch { /* no highlighting available */ }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;
    }
}
