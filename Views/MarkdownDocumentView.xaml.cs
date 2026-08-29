using System;
using System.Diagnostics;
using System.Windows.Controls;
using MdXaml.Plugins;

namespace LocalCodingIntelligence.Views;

public partial class MarkdownDocumentView : UserControl
{
    public MarkdownDocumentView()
    {
        InitializeComponent();

        // Enable SVG images (e.g. shields.io badges) alongside the built-in raster loader.
        // MarkdownScrollViewer.Plugins is null until *assigned* (mutating the getter has no effect
        // and does not re-render), so we build a plugins set with the SVG loader and set it.
        // Guarded: if SVG support can't initialize, Markdown still renders (raster images load;
        // undecodable images fall back to MdXaml's placeholder).
        try
        {
            var plugins = MdXamlPlugins.Default.Clone();
            new MdXaml.Svg.SvgPluginSetup().Setup(plugins);
            Viewer.Plugins = plugins;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SVG image support unavailable: {ex.Message}");
        }
    }
}


