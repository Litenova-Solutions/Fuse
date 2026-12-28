using Fuse.Paths;
namespace Fuse.Indexing.Abstractions;

/// <summary>A directed semantic call or dependency edge stored in the persistent symbol graph.</summary>
public sealed class SymbolCallEdge
{
    /// <summary>Canonical identifier of the source symbol.</summary>
    public required string FromSymbolId { get; init; }

    /// <summary>Canonical identifier of the target symbol.</summary>
    public required string ToSymbolId { get; init; }

    /// <summary>Human-readable display name of the related symbol.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Symbol kind (method, property, class, interface).</summary>
    public required string Kind { get; init; }

    /// <summary>Repository-relative path of the call or declaration site.</summary>
    public required RepoPath FilePath { get; init; }

    /// <summary>1-based line number.</summary>
    public required int Line { get; init; }

    /// <summary>1-based column number.</summary>
    public required int Column { get; init; }
}
