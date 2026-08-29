using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalCodingIntelligence.Models;
using LocalCodingIntelligence.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace LocalCodingIntelligence.ViewModels;

public partial class ModelMenuItem : ObservableObject
{
    [ObservableProperty] private bool _isChecked;
    public string Alias { get; }
    public string DisplayName { get; }
    public ModelMenuItem(string alias, bool isCached)
    {
        Alias = alias;
        DisplayName = isCached ? $"{alias} (cached)" : alias;
    }
}

public partial class MainViewModel : ObservableObject
{
    private readonly IRepositoryService _repo;
    private readonly ITrigramIndexService _index;
    private readonly ICodeGraphService _graph;
    private readonly IChatStore _chatStore;
    private readonly ISettingsService _settings;
    private readonly IFileWatcherService _watcher;
    private readonly IWorkspaceEditService _edit;
    private readonly IFoundryLocalService _foundry;
    private readonly ILogger<MainViewModel> _logger;

    public ExplorerViewModel Explorer { get; }
    public ChatViewModel Chat { get; }

    public ObservableCollection<DocumentViewModel> OpenDocuments { get; } = new();
    public ObservableCollection<ModelMenuItem> Models { get; } = new();

    [ObservableProperty] private DocumentViewModel? _activeDocument;
    [ObservableProperty] private int _rightPaneIndex;
    [ObservableProperty] private string _statusText = "Starting...";
    [ObservableProperty] private string _deviceText = "";
    [ObservableProperty] private string _modelText = "No model";
    [ObservableProperty] private bool _isIndexing;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isProgressVisible;
    [ObservableProperty] private bool _hasRepository;

    public MainViewModel(
        IRepositoryService repo,
        ITrigramIndexService index,
        ICodeGraphService graph,
        IChatStore chatStore,
        ISettingsService settings,
        IFileWatcherService watcher,
        IWorkspaceEditService edit,
        IFoundryLocalService foundry,
        ExplorerViewModel explorer,
        ChatViewModel chat,
        ILogger<MainViewModel> logger)
    {
        _repo = repo;
        _index = index;
        _graph = graph;
        _chatStore = chatStore;
        _settings = settings;
        _watcher = watcher;
        _edit = edit;
        _foundry = foundry;
        Explorer = explorer;
        Chat = chat;
        _logger = logger;

        Explorer.FileOpenRequested = OpenFile;
        Chat.ActiveDocumentPathProvider = () => ActiveDocument?.FilePath;

        _watcher.Changed += OnFileChanged;
        _edit.FileChanged += OnAppEdit;

        RightPaneIndex = _settings.Settings.RightPaneIndex;
    }

    public async Task InitializeAsync()
    {
        // Background: initialize Foundry Local + model.
        _ = Task.Run(InitializeFoundryAsync);

        var last = _settings.Settings.LastRepoPath;
        if (!string.IsNullOrWhiteSpace(last) && Directory.Exists(last))
        {
            await LoadRepositoryAsync(last, restore: true);
        }
        else
        {
            HasRepository = false;
            StatusText = "Open a repository to begin.";
            // Prompt on first run.
            _ = Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (OpenRepositoryCommand.CanExecute(null))
                    OpenRepositoryCommand.Execute(null);
            }));
        }
    }

    private async Task InitializeFoundryAsync()
    {
        var status = new Progress<string>(s => Dispatch(() =>
        {
            StatusText = s;
            DeviceText = _foundry.DeviceLabel;
        }));
        await _foundry.InitializeAsync(status, CancellationToken.None);

        Dispatch(() =>
        {
            Models.Clear();
            foreach (var m in _foundry.AvailableModels)
                Models.Add(new ModelMenuItem(m.Alias, m.IsCached));
            DeviceText = _foundry.DeviceLabel;
        });

        if (_foundry.IsReady)
        {
            var alias = _settings.Settings.SelectedModelAlias;
            if (_foundry.AvailableModels.Any(m => m.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                await LoadModelAsync(alias);
            else if (_foundry.AvailableModels.Count > 0)
                await LoadModelAsync(_foundry.AvailableModels[0].Alias);
        }
    }

    private async Task LoadModelAsync(string alias)
    {
        try
        {
            Dispatch(() => { IsProgressVisible = true; ModelText = $"Loading {alias}..."; });
            var download = new Progress<double>(p => Dispatch(() => ProgressValue = p));
            var status = new Progress<string>(s => Dispatch(() => StatusText = s));
            await _foundry.LoadModelAsync(alias, download, status, CancellationToken.None);
            Dispatch(() =>
            {
                ModelText = $"{alias} - {_foundry.DeviceLabel}";
                foreach (var m in Models) m.IsChecked = m.Alias == alias;
                _settings.Settings.SelectedModelAlias = alias;
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Model load failed for {Alias}", alias);
            Dispatch(() => { ModelText = "Model load failed"; StatusText = $"Model load failed: {ex.Message}"; });
        }
        finally
        {
            Dispatch(() => { IsProgressVisible = false; ProgressValue = 0; });
        }
    }

    [RelayCommand]
    private async Task SelectModelAsync(ModelMenuItem? item)
    {
        if (item is null) return;
        await LoadModelAsync(item.Alias);
    }

    [RelayCommand]
    private void OpenRepository()
    {
        var dialog = new OpenFolderDialog { Title = "Open Repository" };
        if (dialog.ShowDialog() == true)
        {
            _ = LoadRepositoryAsync(dialog.FolderName, restore: false);
        }
    }

    private async Task LoadRepositoryAsync(string path, bool restore)
    {
        try
        {
            _watcher.Stop();
            OpenDocuments.Clear();
            ActiveDocument = null;
            _index.Clear();

            _repo.Open(path);
            var repoId = _repo.Current!.RepoId;

            HasRepository = true;
            StatusText = $"Loading {path}...";

            Explorer.LoadRoot();
            await _chatStore.LoadAsync(repoId);
            Chat.LoadFromStore();

            // Index: load persisted then verify/rebuild in background.
            await _index.LoadAsync(repoId);
            await _graph.LoadAsync(_settings.RepoDataDir(repoId));
            _ = Task.Run(() => BuildIndexAsync(repoId));

            _watcher.Start(path);

            _settings.Settings.LastRepoPath = path;

            RightPaneIndex = restore ? _settings.Settings.RightPaneIndex : 0; // Explorer first time
            _settings.Save();

            if (restore)
            {
                foreach (var tabPath in _settings.Settings.OpenTabPaths.ToList())
                    if (File.Exists(tabPath)) OpenFile(tabPath);
                var active = _settings.Settings.ActiveTabPath;
                if (!string.IsNullOrEmpty(active))
                    ActiveDocument = OpenDocuments.FirstOrDefault(d =>
                        string.Equals(d.FilePath, active, StringComparison.OrdinalIgnoreCase));
            }

            // Land on the repo's README by default (rendered for .md, plain text for .txt).
            OpenDefaultReadme();

            StatusText = "Ready.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open repository {Path}", path);
            StatusText = $"Failed to open repository: {ex.Message}";
            MessageBox.Show($"Failed to open repository:\n{ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task BuildIndexAsync(string repoId)
    {
        try
        {
            Dispatch(() => { IsIndexing = true; IsProgressVisible = true; StatusText = "Indexing..."; });
            var progress = new Progress<double>(p => Dispatch(() => ProgressValue = p));
            await _index.BuildAsync(_repo.Current!.RootPath, progress, CancellationToken.None);
            await _index.SaveAsync(repoId);

            // Tree-sitter code graph: parse supported sources into a navigable symbol graph.
            Dispatch(() => StatusText = "Building code graph (tree-sitter)...");
            await Task.Run(BuildCodeGraph);
            await _graph.SaveAsync(_settings.RepoDataDir(repoId));

            Dispatch(() => StatusText =
                $"Indexed {_index.FileCount} files. Code graph: {_graph.SymbolCount} symbols, {_graph.ReferenceCount} refs.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Indexing failed.");
            Dispatch(() => StatusText = "Indexing failed.");
        }
        finally
        {
            Dispatch(() => { IsIndexing = false; IsProgressVisible = false; ProgressValue = 0; });
        }
    }

    private void BuildCodeGraph()
    {
        _graph.Clear();
        long maxBytes = _settings.Defaults.MaxFileBytes;
        foreach (var file in _repo.EnumerateFiles())
        {
            if (!_graph.IsSupportedFile(file)) continue;
            try
            {
                var fi = new FileInfo(file);
                if (!fi.Exists || fi.Length == 0 || fi.Length > maxBytes) continue; // skip huge/vendored files
                _graph.IndexFile(file, File.ReadAllText(file));
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Code graph parse failed for {File}", file); }
        }
    }

    private void GraphUpdateFile(string path)
    {
        if (!_graph.IsSupportedFile(path)) return;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0 || fi.Length > _settings.Defaults.MaxFileBytes) { _graph.RemoveFile(path); return; }
            _graph.IndexFile(path, File.ReadAllText(path));
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Code graph update failed for {Path}", path); }
    }

    [RelayCommand]
    private void CloseRepository()
    {
        PersistOpenTabs();
        _watcher.Stop();
        _repo.Close();
        _index.Clear();
        _graph.Clear();
        _chatStore.Clear();
        OpenDocuments.Clear();
        ActiveDocument = null;
        Explorer.Roots.Clear();
        Chat.Messages.Clear();
        HasRepository = false;
        _settings.Settings.LastRepoPath = null;
        _settings.Save();
        StatusText = "No repository open.";
    }

    [RelayCommand]
    private void Exit() => Application.Current.Shutdown();

    public void OpenFile(string fullPath)
    {
        var existing = OpenDocuments.FirstOrDefault(d =>
            string.Equals(d.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ActiveDocument = existing;
            return;
        }
        try
        {
            var text = File.ReadAllText(fullPath);
            var doc = new DocumentViewModel(fullPath, text)
            {
                WordWrap = _settings.Settings.WordWrap
            };
            OpenDocuments.Add(doc);
            ActiveDocument = doc;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open file {Path}", fullPath);
            MessageBox.Show($"Cannot open file:\n{ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void CloseDocument(DocumentViewModel doc)
    {
        OpenDocuments.Remove(doc);
        if (ActiveDocument == doc)
            ActiveDocument = OpenDocuments.LastOrDefault();
    }

    private static readonly string[] MarkdownReadmeExtensions = { ".md", ".markdown", ".mdown", ".mkd" };

    /// <summary>Open the repo's README by default: README.md (rendered) &gt; README.txt (plain) &gt; nothing.</summary>
    private void OpenDefaultReadme()
    {
        try
        {
            var readme = FindReadme();
            if (readme is not null) OpenFile(readme);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Opening default README failed."); }
    }

    /// <summary>Locate a README, preferring Markdown over .txt and the repo root over nested folders.</summary>
    private string? FindReadme()
    {
        var root = _repo.Current?.RootPath;
        if (string.IsNullOrEmpty(root)) return null;

        static bool IsReadmeStem(string p) =>
            Path.GetFileNameWithoutExtension(p).Equals("readme", StringComparison.OrdinalIgnoreCase);

        var candidates = _repo.EnumerateFiles()
            .Where(IsReadmeStem)
            .OrderByDescending(f => string.Equals(Path.GetDirectoryName(f), root,
                StringComparison.OrdinalIgnoreCase))   // repo root first
            .ToList();

        // Markdown README (if any) wins; only if none exists do we fall back to a .txt README.
        return candidates.FirstOrDefault(f =>
                   MarkdownReadmeExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault(f =>
                   Path.GetExtension(f).Equals(".txt", StringComparison.OrdinalIgnoreCase));
    }

    private void OnAppEdit(string fullPath) => Dispatch(() =>
    {
        ReloadIfOpen(fullPath);
        GraphUpdateFile(fullPath);
    });

    private void OnFileChanged(FileChangeEvent e)
    {
        Dispatch(() =>
        {
            switch (e.Kind)
            {
                case FileChangeKind.Changed:
                    ReloadIfOpen(e.FullPath);
                    _ = _index.UpdateFileAsync(e.FullPath);
                    GraphUpdateFile(e.FullPath);
                    break;
                case FileChangeKind.Created:
                    _ = _index.UpdateFileAsync(e.FullPath);
                    GraphUpdateFile(e.FullPath);
                    Explorer.Refresh();
                    break;
                case FileChangeKind.Deleted:
                    _ = _index.RemoveFileAsync(e.FullPath);
                    _graph.RemoveFile(e.FullPath);
                    Explorer.Refresh();
                    break;
                case FileChangeKind.Renamed:
                    if (e.OldFullPath is not null) { _ = _index.RemoveFileAsync(e.OldFullPath); _graph.RemoveFile(e.OldFullPath); }
                    _ = _index.UpdateFileAsync(e.FullPath);
                    GraphUpdateFile(e.FullPath);
                    Explorer.Refresh();
                    break;
            }
        });
    }

    private void ReloadIfOpen(string fullPath)
    {
        var doc = OpenDocuments.FirstOrDefault(d =>
            string.Equals(d.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (doc is null) return;
        try
        {
            if (File.Exists(fullPath))
                doc.Text = File.ReadAllText(fullPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reload failed {Path}", fullPath);
        }
    }

    private void PersistOpenTabs()
    {
        _settings.Settings.OpenTabPaths = OpenDocuments.Select(d => d.FilePath).ToList();
        _settings.Settings.ActiveTabPath = ActiveDocument?.FilePath;
        _settings.Settings.RightPaneIndex = RightPaneIndex;
    }

    public async Task ShutdownAsync()
    {
        try
        {
            PersistOpenTabs();
            _settings.Save();
            if (_repo.Current is not null)
            {
                await _index.SaveAsync(_repo.Current.RepoId);
                await _graph.SaveAsync(_settings.RepoDataDir(_repo.Current.RepoId));
                await _chatStore.SaveAsync(_repo.Current.RepoId);
            }
            _watcher.Stop();
            await _foundry.UnloadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Shutdown persistence failed.");
        }
    }

    partial void OnRightPaneIndexChanged(int value)
    {
        _settings.Settings.RightPaneIndex = value;
    }

    private static void Dispatch(Action action)
    {
        var app = Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }
}
