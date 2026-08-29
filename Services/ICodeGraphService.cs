using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Tree-sitter-backed code graph. Complements the raw trigram (substring) index with a
/// symbol-aware layer: it parses each supported source file into an AST and extracts a graph of
/// definitions (functions, methods, classes, structs, enums, namespaces, fields) plus call/usage
/// edges. This makes the index navigable (find definition, find references, list members) and
/// makes "which method does X" questions answerable structurally rather than by substring luck.
/// Fully local and deterministic - no models, no network.
/// </summary>
public interface ICodeGraphService
{
    /// <summary>True if the file's extension maps to a supported tree-sitter grammar.</summary>
    bool IsSupportedFile(string path);

    /// <summary>True once at least one file has been parsed into the graph.</summary>
    bool HasGraph { get; }

    int SymbolCount { get; }
    int ReferenceCount { get; }

    /// <summary>Parse a file and (re)index its symbols and references. Safe to call repeatedly.</summary>
    void IndexFile(string path, string content);

    /// <summary>Drop all symbols/references for a file.</summary>
    void RemoveFile(string path);

    void Clear();

    /// <summary>Rank symbols whose (qualified) name matches the query, optionally filtered by kind group.</summary>
    IReadOnlyList<SymbolHit> SearchSymbols(string query, SymbolKindGroup kinds, int max);

    /// <summary>All definitions whose simple or qualified name equals <paramref name="name"/>.</summary>
    IReadOnlyList<CodeSymbol> DefinitionsOf(string name);

    /// <summary>Callers/usages of a symbol name (call edges), most-cross-cutting first.</summary>
    IReadOnlyList<SymbolReference> ReferencesTo(string name, int max);

    /// <summary>Members (methods/fields) whose container matches <paramref name="container"/>.</summary>
    IReadOnlyList<CodeSymbol> MembersOf(string container);

    /// <summary>Outline of a single file: its top-level and nested symbols in source order.</summary>
    IReadOnlyList<CodeSymbol> SymbolsInFile(string path);

    /// <summary>Distinct files that reference (call) the given symbol name.</summary>
    IReadOnlyList<string> ReferencingFiles(string name);

    Task LoadAsync(string dir);
    Task SaveAsync(string dir);
}
