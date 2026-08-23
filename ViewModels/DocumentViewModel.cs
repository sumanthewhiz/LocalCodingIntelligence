using CommunityToolkit.Mvvm.ComponentModel;

namespace LocalCodingIntelligence.ViewModels;

/// <summary>
/// One open file tab shown in the read-only code viewer.
/// </summary>
public partial class DocumentViewModel : ObservableObject
{
    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private bool _wordWrap;

    public string FilePath { get; }
    public string FileName { get; }

    public DocumentViewModel(string filePath, string text)
    {
        FilePath = filePath;
        FileName = System.IO.Path.GetFileName(filePath);
        _text = text;
    }
}
