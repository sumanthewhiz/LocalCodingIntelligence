using System.Text;
using System.Text.Json;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;
using TreeSitter;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Tree-sitter code graph. Parses C/C++/C# sources into ASTs and extracts a navigable graph of
/// definitions and call edges. Deterministic and fully local. See <see cref="ICodeGraphService"/>.
/// </summary>
public sealed class CodeGraphService : ICodeGraphService
{
    private readonly ILogger<CodeGraphService> _logger;
    private readonly object _lock = new();

    // Cached native grammars/parsers (created once, reused for the app lifetime).
    private readonly Dictionary<string, Language> _languages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Parser> _parsers = new(StringComparer.OrdinalIgnoreCase);
    private bool _nativeAvailable = true;

    // Graph data.
    private readonly List<CodeSymbol> _symbols = new();
    private readonly List<SymbolReference> _refs = new();
    private readonly Dictionary<string, List<CodeSymbol>> _byFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<SymbolReference>> _refsByFile = new(StringComparer.OrdinalIgnoreCase);

    public CodeGraphService(ILogger<CodeGraphService> logger) => _logger = logger;

    public bool HasGraph { get { lock (_lock) return _symbols.Count > 0; } }
    public int SymbolCount { get { lock (_lock) return _symbols.Count; } }
    public int ReferenceCount { get { lock (_lock) return _refs.Count; } }

    // ---- language mapping ----

    private static string? GrammarId(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".cpp" or ".cc" or ".cxx" or ".c++" or ".hpp" or ".hh" or ".hxx" or ".h" or ".ipp" or ".inl" => "cpp",
            ".c" => "c",
            ".cs" => "c-sharp",
            _ => null
        };
    }

    public bool IsSupportedFile(string path) => GrammarId(path) is not null;

    private Parser? GetParser(string grammarId)
    {
        if (!_nativeAvailable) return null;
        if (_parsers.TryGetValue(grammarId, out var p)) return p;
        try
        {
            var lang = new Language(grammarId);
            var parser = new Parser(lang);
            _languages[grammarId] = lang;
            _parsers[grammarId] = parser;
            return parser;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tree-sitter grammar '{Id}' unavailable; code graph disabled for it.", grammarId);
            // If even the first grammar can't load, the native runtime is missing entirely.
            if (_parsers.Count == 0) _nativeAvailable = false;
            return null;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _symbols.Clear();
            _refs.Clear();
            _byFile.Clear();
            _refsByFile.Clear();
        }
    }

    // ---- indexing ----

    public void IndexFile(string path, string content)
    {
        var grammar = GrammarId(path);
        if (grammar is null) return;

        lock (_lock)
        {
            var parser = GetParser(grammar);
            if (parser is null) return;

            RemoveInternal(path);

            var fileSymbols = new List<CodeSymbol>();
            var fileRefs = new List<SymbolReference>();
            bool cSharp = grammar == "c-sharp";

            Tree? tree = null;
            try
            {
                tree = parser.Parse(content);
                var root = tree?.RootNode;
                if (Has(root))
                    Walk(root!, containerQualified: "", enclosingFunction: "",
                         path, cSharp, fileSymbols, fileRefs, depth: 0);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Tree-sitter parse failed for {Path}", path);
            }
            finally
            {
                try { tree?.Dispose(); } catch { }
            }

            if (fileSymbols.Count > 0) { _byFile[path] = fileSymbols; _symbols.AddRange(fileSymbols); }
            if (fileRefs.Count > 0) { _refsByFile[path] = fileRefs; _refs.AddRange(fileRefs); }
        }
    }

    public void RemoveFile(string path)
    {
        lock (_lock) RemoveInternal(path);
    }

    private void RemoveInternal(string path)
    {
        if (_byFile.Remove(path))
            _symbols.RemoveAll(s => string.Equals(s.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (_refsByFile.Remove(path))
            _refs.RemoveAll(r => string.Equals(r.FilePath, path, StringComparison.OrdinalIgnoreCase));
    }

    // ---- tree walk / extraction ----

    private void Walk(Node node, string containerQualified, string enclosingFunction,
        string path, bool cSharp, List<CodeSymbol> outSymbols, List<SymbolReference> outRefs, int depth)
    {
        if (depth > 200) return; // safety
        string childContainer = containerQualified;
        string childFunction = enclosingFunction;

        var type = node.Type ?? string.Empty;

        // ---- call / usage edges ----
        if ((cSharp && type == "invocation_expression") || (!cSharp && type == "call_expression"))
        {
            var callee = CalleeName(node, cSharp);
            if (!string.IsNullOrEmpty(callee))
                outRefs.Add(new SymbolReference
                {
                    CalleeName = callee!,
                    CallerQualified = enclosingFunction,
                    FilePath = path,
                    Line = node.StartPosition.Row + 1
                });
        }

        // ---- definitions ----
        var made = cSharp
            ? ExtractCSharp(node, type, containerQualified, path)
            : ExtractCFamily(node, type, containerQualified, path);

        if (made is not null)
        {
            outSymbols.Add(made);
            var g = CodeSymbol.GroupOf(made.Kind);
            if (g is SymbolKindGroup.Types or SymbolKindGroup.Namespaces)
                childContainer = string.IsNullOrEmpty(containerQualified)
                    ? made.Name
                    : containerQualified + "::" + made.Name;
            if (g == SymbolKindGroup.Callables)
                childFunction = made.Qualified;
        }

        foreach (var c in node.NamedChildren)
            Walk(c, childContainer, childFunction, path, cSharp, outSymbols, outRefs, depth + 1);
    }

    private CodeSymbol? ExtractCFamily(Node node, string type, string container, string path)
    {
        switch (type)
        {
            case "namespace_definition":
                return MakeType(node, SymbolKind.Namespace, container, path, "name");
            case "class_specifier":
                return MakeType(node, SymbolKind.Class, container, path, "name");
            case "struct_specifier":
                return MakeType(node, SymbolKind.Struct, container, path, "name");
            case "union_specifier":
                return MakeType(node, SymbolKind.Union, container, path, "name");
            case "enum_specifier":
                return MakeType(node, SymbolKind.Enum, container, path, "name");

            case "function_definition":
            {
                var name = InnermostName(Field(node, "declarator"));
                if (!Has(name)) return null;
                var full = name!.Text ?? "";
                return MakeCallable(node, full, container, path, isDefinition: true);
            }

            case "declaration":
            {
                // Only interested in function prototypes at file/namespace scope.
                var decl = Field(node, "declarator");
                var fdecl = FindFunctionDeclarator(decl);
                if (!Has(fdecl)) return null;
                var name = InnermostName(fdecl);
                if (!Has(name)) return null;
                return MakeCallable(node, name!.Text ?? "", container, path, isDefinition: false);
            }

            case "field_declaration":
            {
                var decl = Field(node, "declarator");
                var fdecl = FindFunctionDeclarator(decl);
                if (Has(fdecl))
                {
                    // Member function declaration inside a class body.
                    var name = InnermostName(fdecl);
                    if (Has(name))
                        return MakeCallable(node, name!.Text ?? "", container, path, isDefinition: false);
                    return null;
                }
                // A data member.
                var d = decl ?? node.NamedChildren.FirstOrDefault(n => n.Type is "field_identifier" or "identifier");
                var nm = InnermostName(d);
                if (!Has(nm)) return null;
                return new CodeSymbol
                {
                    Name = SimpleName(nm!.Text ?? ""),
                    Qualified = Combine(container, SimpleName(nm.Text ?? "")),
                    Container = container,
                    Kind = SymbolKind.Field,
                    FilePath = path,
                    StartLine = node.StartPosition.Row + 1,
                    EndLine = node.EndPosition.Row + 1,
                    Signature = FirstLine(node.Text),
                    IsDefinition = true
                };
            }
        }
        return null;
    }

    private CodeSymbol? ExtractCSharp(Node node, string type, string container, string path)
    {
        switch (type)
        {
            case "namespace_declaration":
            case "file_scoped_namespace_declaration":
                return MakeType(node, SymbolKind.Namespace, container, path, "name");
            case "class_declaration":
                return MakeType(node, SymbolKind.Class, container, path, "name");
            case "struct_declaration":
                return MakeType(node, SymbolKind.Struct, container, path, "name");
            case "interface_declaration":
                return MakeType(node, SymbolKind.Interface, container, path, "name");
            case "record_declaration":
                return MakeType(node, SymbolKind.Record, container, path, "name");
            case "enum_declaration":
                return MakeType(node, SymbolKind.Enum, container, path, "name");

            case "method_declaration":
            case "local_function_statement":
            {
                var nm = Field(node, "name");
                if (!Has(nm)) return null;
                return MakeCallableNamed(node, nm!.Text ?? "", container, path,
                    type == "method_declaration" ? SymbolKind.Method : SymbolKind.Function, true);
            }
            case "constructor_declaration":
            {
                var nm = Field(node, "name");
                return MakeCallableNamed(node, Has(nm) ? nm!.Text ?? "" : SimpleName(container),
                    container, path, SymbolKind.Constructor, true);
            }
            case "property_declaration":
            {
                var nm = Field(node, "name");
                if (!Has(nm)) return null;
                return new CodeSymbol
                {
                    Name = nm!.Text ?? "", Qualified = Combine(container, nm.Text ?? ""),
                    Container = container, Kind = SymbolKind.Property, FilePath = path,
                    StartLine = node.StartPosition.Row + 1, EndLine = node.EndPosition.Row + 1,
                    Signature = FirstLine(node.Text), IsDefinition = true
                };
            }
        }
        return null;
    }

    // ---- symbol factories ----

    private CodeSymbol? MakeType(Node node, SymbolKind kind, string container, string path, string nameField)
    {
        var nm = Field(node, nameField);
        var name = Has(nm) ? (nm!.Text ?? "") : "";
        if (string.IsNullOrEmpty(name)) return null; // anonymous type/namespace
        return new CodeSymbol
        {
            Name = SimpleName(name),
            Qualified = Combine(container, name),
            Container = container,
            Kind = kind,
            FilePath = path,
            StartLine = node.StartPosition.Row + 1,
            EndLine = node.EndPosition.Row + 1,
            Signature = FirstLine(node.Text),
            IsDefinition = true
        };
    }

    /// <summary>Callable from a C-family declarator name that may be qualified (A::B).</summary>
    private CodeSymbol MakeCallable(Node node, string rawName, string container, string path, bool isDefinition)
    {
        rawName = StripCallable(rawName);
        string simple = SimpleName(rawName);
        string qualifier = QualifierOf(rawName);
        // Container is the explicit qualifier if present, else the lexical container.
        string cont = !string.IsNullOrEmpty(qualifier)
            ? (string.IsNullOrEmpty(container) ? qualifier : container + "::" + qualifier)
            : container;
        var kind = (!string.IsNullOrEmpty(qualifier) || !string.IsNullOrEmpty(container))
            ? SymbolKind.Method : SymbolKind.Function;
        return new CodeSymbol
        {
            Name = simple,
            Qualified = string.IsNullOrEmpty(cont) ? simple : cont + "::" + simple,
            Container = cont,
            Kind = kind,
            FilePath = path,
            StartLine = node.StartPosition.Row + 1,
            EndLine = node.EndPosition.Row + 1,
            Signature = FirstLine(node.Text),
            IsDefinition = isDefinition
        };
    }

    private CodeSymbol MakeCallableNamed(Node node, string simple, string container, string path,
        SymbolKind kind, bool isDefinition) => new()
    {
        Name = SimpleName(simple),
        Qualified = Combine(container, SimpleName(simple)),
        Container = container,
        Kind = kind,
        FilePath = path,
        StartLine = node.StartPosition.Row + 1,
        EndLine = node.EndPosition.Row + 1,
        Signature = FirstLine(node.Text),
        IsDefinition = isDefinition
    };

    // ---- node helpers ----

    private static bool Has(Node? n) => n is not null && n.Id != IntPtr.Zero;

    private static Node? Field(Node n, string field)
    {
        try { var c = n.GetChildForField(field); return Has(c) ? c : null; }
        catch { return null; }
    }

    /// <summary>Descend a (possibly wrapped) declarator to its innermost name node.</summary>
    private static Node? InnermostName(Node? declarator)
    {
        var n = declarator;
        int guard = 0;
        while (Has(n) && guard++ < 24)
        {
            switch (n!.Type)
            {
                case "identifier":
                case "field_identifier":
                case "type_identifier":
                case "qualified_identifier":
                case "destructor_name":
                case "operator_name":
                case "scoped_identifier":
                    return n;
                case "function_declarator":
                case "pointer_declarator":
                case "reference_declarator":
                case "parenthesized_declarator":
                case "array_declarator":
                case "init_declarator":
                {
                    var d = Field(n, "declarator");
                    if (d is null) return n;
                    n = d; break;
                }
                default:
                {
                    var d = Field(n, "declarator");
                    if (d is null) return n;
                    n = d; break;
                }
            }
        }
        return n;
    }

    /// <summary>Find a function_declarator within a declarator subtree (for prototypes / member fns).</summary>
    private static Node? FindFunctionDeclarator(Node? decl)
    {
        if (!Has(decl)) return null;
        if (decl!.Type == "function_declarator") return decl;
        var n = decl;
        int guard = 0;
        while (Has(n) && guard++ < 24)
        {
            if (n!.Type == "function_declarator") return n;
            var d = Field(n, "declarator");
            if (d is null) break;
            n = d;
        }
        return null;
    }

    private static string? CalleeName(Node callNode, bool cSharp)
    {
        var fn = Field(callNode, cSharp ? "function" : "function");
        if (!Has(fn)) return null;
        // Drill to the rightmost identifier: obj.method / obj->method / A::B::c / plain id.
        var n = fn;
        int guard = 0;
        while (Has(n) && guard++ < 12)
        {
            switch (n!.Type)
            {
                case "identifier":
                case "field_identifier":
                    return n.Text;
                case "qualified_identifier":
                case "scoped_identifier":
                {
                    var name = Field(n, "name");
                    return Has(name) ? SimpleName(name!.Text ?? "") : SimpleName(n.Text ?? "");
                }
                case "field_expression":            // C++  a.b / a->b
                {
                    var f = Field(n, "field");
                    return Has(f) ? (f!.Text ?? "") : null;
                }
                case "member_access_expression":    // C#  a.b
                {
                    var nm = Field(n, "name");
                    return Has(nm) ? (nm!.Text ?? "") : null;
                }
                default:
                {
                    var inner = Field(n, "function") ?? Field(n, "name");
                    if (inner is null) return SimpleName(n.Text ?? "");
                    n = inner; break;
                }
            }
        }
        return null;
    }

    // ---- string helpers ----

    private static string SimpleName(string qualified)
    {
        if (string.IsNullOrEmpty(qualified)) return qualified;
        int i = qualified.LastIndexOf("::", StringComparison.Ordinal);
        if (i >= 0) return qualified[(i + 2)..].Trim();
        int j = qualified.LastIndexOf('.');
        return j >= 0 ? qualified[(j + 1)..].Trim() : qualified.Trim();
    }

    /// <summary>Strip reference/pointer sigils and any parameter list from a raw callable name.</summary>
    private static string StripCallable(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        var s = raw.Trim();
        int paren = s.IndexOf('(');
        if (paren >= 0) s = s[..paren];                 // drop "(params)"
        s = s.TrimStart('&', '*', ' ', '\t');           // drop leading & / *
        return s.Trim();
    }

    private static string QualifierOf(string qualified)
    {
        int i = qualified.LastIndexOf("::", StringComparison.Ordinal);
        return i >= 0 ? qualified[..i].Trim() : string.Empty;
    }

    private static string Combine(string container, string name)
    {
        var simple = SimpleName(name);
        return string.IsNullOrEmpty(container) ? simple : container + "::" + simple;
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var s = text!.Replace("\r", "");
        int nl = s.IndexOf('\n');
        var line = (nl >= 0 ? s[..nl] : s).Trim();
        return line.Length > 200 ? line[..200] : line;
    }

    // ---- search / navigation ----

    public IReadOnlyList<SymbolHit> SearchSymbols(string query, SymbolKindGroup kinds, int max)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<SymbolHit>();
        var qTokens = Tokenize(query);
        if (qTokens.Count == 0) return Array.Empty<SymbolHit>();
        var hits = new List<SymbolHit>();
        lock (_lock)
        {
            foreach (var s in _symbols)
            {
                if ((CodeSymbol.GroupOf(s.Kind) & kinds) == 0) continue;
                double score = ScoreTokens(s, qTokens);
                if (score <= 0) continue;
                if (s.IsDefinition) score += 1.0;   // prefer real definitions over bare declarations
                // Small kind prior: an organizing type (class/struct) that matches the concept is a
                // stronger lead than a same-scoring helper function - it's where the logic lives.
                score += CodeSymbol.GroupOf(s.Kind) switch
                {
                    SymbolKindGroup.Types => 0.75,
                    SymbolKindGroup.Callables => 0.25,
                    _ => 0
                };
                hits.Add(new SymbolHit { Symbol = s, Score = score });
            }
        }
        return hits.OrderByDescending(h => h.Score)
                   .ThenBy(h => h.Symbol.Qualified, StringComparer.OrdinalIgnoreCase)
                   .Take(max).ToList();
    }

    /// <summary>
    /// Score a symbol against query tokens. Bridges natural-language concepts to code vocabulary:
    /// e.g. the query "user-initiated OR system-initiated" tokenizes to {user, initiated, system},
    /// which matches symbols like IsUserProcess, IsSystemProcess and the class SystemProcessClassifier
    /// even though none is literally named "user-initiated".
    /// </summary>
    private static double ScoreTokens(CodeSymbol s, IReadOnlyList<string> qTokens)
    {
        var nameTokens = Tokenize(s.Name);
        var nameLower = s.Name.ToLowerInvariant();
        var qualLower = s.Qualified.ToLowerInvariant();
        double score = 0;
        int matched = 0;
        foreach (var qt in qTokens)
        {
            if (nameLower == qt) { score += 12; matched++; continue; }         // whole simple name
            if (nameTokens.Contains(qt)) { score += 6; matched++; continue; }  // sub-word (camel/underscore)
            if (nameLower.Contains(qt)) { score += 3; matched++; continue; }   // substring of name
            if (qualLower.Contains(qt)) { score += 1.5; matched++; continue; } // container/namespace
        }
        if (matched == 0) return 0;
        score += (matched - 1) * 2;   // reward matching more of the concept
        return score;
    }

    private static readonly HashSet<string> StopTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","or","and","not","is","are","was","were","be","a","an","of","to","in","on","for","with",
        "how","does","do","this","that","these","those","it","its","as","at","by","from","whether",
        "check","checks","where","which","what","when","who","why","method","function","func","class",
        "code","file","find","get","set","use","used","using","initiate" // keep "initiated"; drop the verb stem noise
    };

    /// <summary>Break text into lowercase identifier tokens (splits on non-alphanumerics and camelCase).</summary>
    private static List<string> Tokenize(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        foreach (var raw in System.Text.RegularExpressions.Regex.Split(text, "[^A-Za-z0-9]+"))
        {
            if (raw.Length == 0) continue;
            var whole = raw.ToLowerInvariant();
            if (whole.Length >= 2 && !StopTokens.Contains(whole)) result.Add(whole);
            foreach (var part in SplitCamel(raw))
            {
                var t = part.ToLowerInvariant();
                if (t.Length >= 2 && !StopTokens.Contains(t) && t != whole) result.Add(t);
            }
        }
        return result.Distinct().ToList();
    }

    private static IEnumerable<string> SplitCamel(string s)
    {
        // Insert boundaries at lower->Upper and letter<->digit transitions.
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (i > 0)
            {
                char p = s[i - 1];
                bool boundary = (char.IsLower(p) && char.IsUpper(c))
                    || (char.IsLetter(p) && char.IsDigit(c))
                    || (char.IsDigit(p) && char.IsLetter(c))
                    || (char.IsUpper(p) && char.IsUpper(c) && i + 1 < s.Length && char.IsLower(s[i + 1]));
                if (boundary) { if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); } }
            }
            sb.Append(c);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    public IReadOnlyList<CodeSymbol> DefinitionsOf(string name)
    {
        var simple = SimpleName(name);
        lock (_lock)
        {
            return _symbols
                .Where(s => s.Name.Equals(simple, StringComparison.OrdinalIgnoreCase)
                            || s.Qualified.Equals(name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.IsDefinition)
                .ThenByDescending(s => CodeSymbol.GroupOf(s.Kind) == SymbolKindGroup.Callables)
                .ToList();
        }
    }

    public IReadOnlyList<SymbolReference> ReferencesTo(string name, int max)
    {
        var simple = SimpleName(name);
        lock (_lock)
        {
            return _refs
                .Where(r => r.CalleeName.Equals(simple, StringComparison.OrdinalIgnoreCase))
                .Take(max).ToList();
        }
    }

    public IReadOnlyList<string> ReferencingFiles(string name)
    {
        var simple = SimpleName(name);
        lock (_lock)
        {
            return _refs
                .Where(r => r.CalleeName.Equals(simple, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.FilePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public IReadOnlyList<CodeSymbol> MembersOf(string container)
    {
        var c = container.Trim();
        lock (_lock)
        {
            return _symbols
                .Where(s => s.Container.Equals(c, StringComparison.OrdinalIgnoreCase)
                            || s.Container.EndsWith("::" + c, StringComparison.OrdinalIgnoreCase)
                            || SimpleName(s.Container).Equals(c, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.StartLine).ToList();
        }
    }

    public IReadOnlyList<CodeSymbol> SymbolsInFile(string path)
    {
        lock (_lock)
            return _byFile.TryGetValue(path, out var list)
                ? list.OrderBy(s => s.StartLine).ToList()
                : Array.Empty<CodeSymbol>();
    }

    // ---- persistence ----

    private sealed record GraphSnapshot(List<CodeSymbol> Symbols, List<SymbolReference> References);

    public Task SaveAsync(string dir)
    {
        GraphSnapshot snap;
        lock (_lock) snap = new GraphSnapshot(_symbols.ToList(), _refs.ToList());
        var path = Path.Combine(dir, "codegraph.json");
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(dir);
            using (var fs = File.Create(tmp))
                JsonSerializer.Serialize(fs, snap);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save code graph.");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task LoadAsync(string dir)
    {
        var path = Path.Combine(dir, "codegraph.json");
        if (!File.Exists(path)) { Clear(); return Task.CompletedTask; }
        try
        {
            using var fs = File.OpenRead(path);
            var snap = JsonSerializer.Deserialize<GraphSnapshot>(fs);
            lock (_lock)
            {
                Clear();
                if (snap is null) return Task.CompletedTask;
                _symbols.AddRange(snap.Symbols);
                _refs.AddRange(snap.References);
                foreach (var g in snap.Symbols.GroupBy(s => s.FilePath, StringComparer.OrdinalIgnoreCase))
                    _byFile[g.Key] = g.ToList();
                foreach (var g in snap.References.GroupBy(r => r.FilePath, StringComparer.OrdinalIgnoreCase))
                    _refsByFile[g.Key] = g.ToList();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load code graph; will rebuild.");
            Clear();
        }
        return Task.CompletedTask;
    }
}
