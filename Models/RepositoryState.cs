using System.Security.Cryptography;
using System.Text;

namespace LocalCodingIntelligence.Models;

/// <summary>
/// Represents an open repository and its identity.
/// </summary>
public class RepositoryState
{
    public string RootPath { get; set; } = string.Empty;
    public string RepoId { get; set; } = string.Empty;
    public DateTime? LastIndexedUtc { get; set; }
    public int FileCount { get; set; }

    public static string ComputeRepoId(string rootPath)
    {
        var normalized = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }
}
