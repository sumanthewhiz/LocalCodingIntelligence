using System.Windows;
using System.Windows.Controls;
using LocalCodingIntelligence.ViewModels;

namespace LocalCodingIntelligence.Converters;

/// <summary>
/// Chooses how an open document tab is rendered: Markdown files use the rendered
/// <c>MarkdownDocumentView</c>; everything else uses the read-only code editor.
/// </summary>
public class DocumentTemplateSelector : DataTemplateSelector
{
    public DataTemplate? CodeTemplate { get; set; }
    public DataTemplate? MarkdownTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is DocumentViewModel doc && doc.IsMarkdown && MarkdownTemplate is not null)
            return MarkdownTemplate;
        return CodeTemplate;
    }
}
