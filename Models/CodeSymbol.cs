namespace LocalCodingIntelligence.Models;

/// <summary>Kind of a code symbol extracted from the tree-sitter parse.</summary>
public enum SymbolKind
{
    Function,
    Method,
    Class,
    Struct,
    Interface,
    Record,
    Enum,
    Union,
    Namespace,
    Field,
    Property,
    Constructor,
    Typedef,
    Unknown
}

/// <summary>Groups of kinds for filtering symbol searches.</summary>
[System.Flags]
public enum SymbolKindGroup
{
    None = 0,
    Callables = 1,   // Function, Method, Constructor
    Types = 2,       // Class, Struct, Interface, Record, Enum, Union, Typedef
    Members = 4,     // Field, Property
    Namespaces = 8,
    All = Callables | Types | Members | Namespaces
}

/// <summary>
/// A definition/declaration discovered by the tree-sitter code graph: a function,
/// method, class, struct, enum, namespace, field, etc., with its source span and container.
/// </summary>
public sealed class CodeSymbol
{
    public string Name { get; set; } = string.Empty;        // simple name, e.g. "Classify"
    public string Qualified { get; set; } = string.Empty;   // e.g. "WARP::SystemProcessClassifier::Classify"
    public string Container { get; set; } = string.Empty;   // enclosing type/namespace, e.g. "SystemProcessClassifier"
    public SymbolKind Kind { get; set; } = SymbolKind.Unknown;
    public string FilePath { get; set; } = string.Empty;    // absolute
    public int StartLine { get; set; }                      // 1-based
    public int EndLine { get; set; }
    public string Signature { get; set; } = string.Empty;   // first line of the definition, trimmed
    public bool IsDefinition { get; set; } = true;          // false for a bare declaration/prototype

    public static SymbolKindGroup GroupOf(SymbolKind k) => k switch
    {
        SymbolKind.Function or SymbolKind.Method or SymbolKind.Constructor => SymbolKindGroup.Callables,
        SymbolKind.Class or SymbolKind.Struct or SymbolKind.Interface or SymbolKind.Record
            or SymbolKind.Enum or SymbolKind.Union or SymbolKind.Typedef => SymbolKindGroup.Types,
        SymbolKind.Field or SymbolKind.Property => SymbolKindGroup.Members,
        SymbolKind.Namespace => SymbolKindGroup.Namespaces,
        _ => SymbolKindGroup.None
    };
}

/// <summary>A call/usage edge: <see cref="CalleeName"/> is invoked from <see cref="CallerQualified"/>.</summary>
public sealed class SymbolReference
{
    public string CalleeName { get; set; } = string.Empty;       // simple name of the called symbol
    public string CallerQualified { get; set; } = string.Empty;  // enclosing function/method (may be empty at file scope)
    public string FilePath { get; set; } = string.Empty;
    public int Line { get; set; }
}

/// <summary>A ranked symbol search result.</summary>
public sealed class SymbolHit
{
    public CodeSymbol Symbol { get; set; } = new();
    public double Score { get; set; }
}
