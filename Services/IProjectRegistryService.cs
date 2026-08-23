using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Persistent registry of opened projects (projects.json). Records each project's semantic
/// indexing status and open/close history so the app can decide whether a full build is needed.
/// </summary>
public interface IProjectRegistryService
{
    /// <summary>Returns the record for a repo, or null if it has never been opened.</summary>
    ProjectRecord? Get(string repoId);

    /// <summary>Gets the existing record or creates one, marking it opened now.</summary>
    ProjectRecord OpenProject(string repoId, string path);

    /// <summary>Updates a record and persists the registry.</summary>
    void Update(ProjectRecord record);

    /// <summary>Marks a project closed (records LastClosedUtc) and persists.</summary>
    void CloseProject(string repoId);
}
