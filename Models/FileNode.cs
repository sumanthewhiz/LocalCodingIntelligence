using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LocalCodingIntelligence.Models;

/// <summary>
/// A node in the repository explorer tree (folder or file). Lazy loaded.
/// </summary>
public partial class FileNode : ObservableObject
{
    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSelected;

    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }

    public ObservableCollection<FileNode> Children { get; } = new();

    /// <summary>Marker used to enable lazy expansion.</summary>
    public bool IsPlaceholder { get; set; }
}
