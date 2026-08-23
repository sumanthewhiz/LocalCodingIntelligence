using System.Text.Json;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class SettingsService : ISettingsService
{
    private readonly ILogger<SettingsService> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public AppSettings Settings { get; private set; } = new();
    public AppDefaults Defaults { get; private set; } = new();

    public string AppDataRoot { get; }

    public SettingsService(ILogger<SettingsService> logger)
    {
        _logger = logger;
        AppDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalCodingIntelligence");
        Directory.CreateDirectory(AppDataRoot);
        Directory.CreateDirectory(Path.Combine(AppDataRoot, "repos"));
    }

    public string RepoDataDir(string repoId)
    {
        var dir = Path.Combine(AppDataRoot, "repos", repoId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string SettingsPath => Path.Combine(AppDataRoot, "settings.json");

    public void Load()
    {
        LoadDefaults();

        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                Settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load settings; using defaults.");
            Settings = new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(Settings.SelectedModelAlias))
            Settings.SelectedModelAlias = Defaults.DefaultModelAlias;
        if (Settings.IgnoreGlobs.Count == 0)
            Settings.IgnoreGlobs = new List<string>(Defaults.IgnoreGlobs);
    }

    private void LoadDefaults()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                Defaults = JsonSerializer.Deserialize<AppDefaults>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppDefaults();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load appsettings.json; using built-in defaults.");
            Defaults = new AppDefaults();
        }

        if (Defaults.IgnoreGlobs.Count == 0)
        {
            Defaults.IgnoreGlobs = new List<string>
            {
                ".git", "node_modules", "bin", "obj", ".vs", "dist", "out", "packages",
                "Debug", "Release", "x64", "x86", "ARM64", "ipch", ".tlog"
            };
        }
        if (Defaults.SkipIndexExtensions.Count == 0)
        {
            Defaults.SkipIndexExtensions = new List<string>
            {
                ".tlog", ".obj", ".iobj", ".pdb", ".exe", ".dll", ".lib", ".ilk", ".exp",
                ".pch", ".idb", ".ipdb", ".res", ".recipe", ".lastbuildstate", ".suo", ".cache",
                ".zip", ".7z", ".gz", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".pdf", ".dat", ".bin"
            };
        }
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Settings, JsonOptions);
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings.");
        }
    }
}
