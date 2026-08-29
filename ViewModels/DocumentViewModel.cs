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

    /// <summary>True for Markdown files, which are shown rendered (not raw) in a read-only view.</summary>
    public bool IsMarkdown { get; }

    private static readonly HashSet<string> MarkdownExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".md", ".markdown", ".mdown", ".mkd" };

    public DocumentViewModel(string filePath, string text)
    {
        FilePath = filePath;
        FileName = System.IO.Path.GetFileName(filePath);
        IsMarkdown = MarkdownExtensions.Contains(System.IO.Path.GetExtension(filePath));
        _text = text;
    }
}
