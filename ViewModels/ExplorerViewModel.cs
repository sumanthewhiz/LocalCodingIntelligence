using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalCodingIntelligence.Models;
using LocalCodingIntelligence.Services;

namespace LocalCodingIntelligence.ViewModels;

public partial class ExplorerViewModel : ObservableObject
{
    private readonly IRepositoryService _repo;

    public ObservableCollection<FileNode> Roots { get; } = new();

    /// <summary>Invoked when the user double-clicks a file node.</summary>
    public Action<string>? FileOpenRequested { get; set; }

    public ExplorerViewModel(IRepositoryService repo)
    {
        _repo = repo;
    }

    public void LoadRoot()
    {
        Roots.Clear();
        if (_repo.Current is null) return;
        var root = new FileNode
        {
            Name = Path.GetFileName(_repo.Current.RootPath.TrimEnd(Path.DirectorySeparatorChar)),
            FullPath = _repo.Current.RootPath,
            IsDirectory = true,
            IsExpanded = true
        };
        PopulateChildren(root);
        Roots.Add(root);
    }

    public void PopulateChildren(FileNode node)
    {
        if (!node.IsDirectory) return;
        node.Children.Clear();
        foreach (var child in _repo.GetChildren(node.FullPath))
            node.Children.Add(child);
    }

    /// <summary>Lazy-load a node's children when expanded (placeholder replacement).</summary>
    public void EnsureLoaded(FileNode node)
    {
        if (!node.IsDirectory) return;
        if (node.Children.Count == 1 && node.Children[0].IsPlaceholder)
            PopulateChildren(node);
    }

    public void RequestOpen(FileNode node)
    {
        if (!node.IsDirectory)
            FileOpenRequested?.Invoke(node.FullPath);
    }

    public void Refresh() => LoadRoot();
}
