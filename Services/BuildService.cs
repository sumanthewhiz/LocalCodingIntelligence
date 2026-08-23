using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Compiles the open repository so the agent can verify its edits actually build.
/// Auto-detects a .NET solution/project (runs <c>dotnet build</c>); a custom command
/// can be set via <c>appsettings.json → BuildCommand</c>. Build output is redirected to a
/// temp folder so a target that is currently running is not locked/overwritten.
/// </summary>
public class BuildService : IBuildService
{
    private readonly IRepositoryService _repo;
    private readonly ISettingsService _settings;
    private readonly ILogger<BuildService> _logger;

    public BuildService(IRepositoryService repo, ISettingsService settings, ILogger<BuildService> logger)
    {
        _repo = repo;
        _settings = settings;
        _logger = logger;
    }

    public bool CanBuild =>
        _repo.Current is not null &&
        (!string.IsNullOrWhiteSpace(_settings.Defaults.BuildCommand) || FindTarget() is not null);

    private string? FindTarget()
    {
        var root = _repo.Current?.RootPath;
        if (root is null) return null;
        try
        {
            var sln = Directory.GetFiles(root, "*.sln", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (sln is not null) return sln;

            var csproj = Directory.GetFiles(root, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (csproj is not null) return csproj;

            // Shallow scan: a solution one level down.
            foreach (var dir in Directory.GetDirectories(root))
            {
                var s = Directory.GetFiles(dir, "*.sln", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (s is not null) return s;
            }

            return Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch { return null; }
    }

    public async Task<BuildResult> BuildAsync(CancellationToken ct)
    {
        if (_repo.Current is null)
            return new BuildResult(false, "No repository is open.");

        string fileName, arguments;
        var custom = _settings.Defaults.BuildCommand;

        if (!string.IsNullOrWhiteSpace(custom))
        {
            fileName = "cmd.exe";
            arguments = $"/c {custom}";
        }
        else
        {
            var target = FindTarget();
            if (target is null)
                return new BuildResult(false,
                    "No .sln or .csproj was found in the repository, and no BuildCommand is configured.");

            // Redirect output to a temp dir (forward slashes avoid arg-quote escaping) so the
            // repo's own bin is not overwritten and a running exe is not locked.
            var outDir = Path.Combine(Path.GetTempPath(), "lci-build", _repo.Current.RepoId).Replace('\\', '/');
            fileName = "dotnet";
            arguments = $"build \"{target}\" --nologo -clp:NoSummary -p:OutDir=\"{outDir}/\"";
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = _repo.Current.RootPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = new Process { StartInfo = psi };
            var sb = new StringBuilder();
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) sb.AppendLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) sb.AppendLine(e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { /* best effort */ }
                return new BuildResult(false, "Build timed out after 3 minutes.");
            }

            var output = sb.ToString();
            if (proc.ExitCode == 0)
                return new BuildResult(true, "Build succeeded (0 errors).");

            var errors = Regex.Matches(output, @"^.*: error .*$", RegexOptions.Multiline)
                .Select(m => m.Value.Trim())
                .Distinct()
                .Take(15)
                .ToList();

            var summary = errors.Count > 0
                ? $"Build FAILED with {errors.Count} error line(s):\n" + string.Join("\n", errors)
                : $"Build FAILED (exit code {proc.ExitCode}).\n" + Tail(output, 800);
            return new BuildResult(false, summary);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Build invocation failed.");
            return new BuildResult(false, $"Could not run the build: {ex.Message}");
        }
    }

    private static string Tail(string s, int max) => s.Length <= max ? s : s[^max..];
}
