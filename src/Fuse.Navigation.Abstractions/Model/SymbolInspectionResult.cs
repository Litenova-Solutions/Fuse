namespace Fuse.Navigation.Abstractions.Model;

/// <summary>The inspected definitions, implementations, and references of one resolved symbol.</summary>
public sealed class SymbolInspectionResult
{
    /// <summary>Symbol kind, such as class, interface, method, or property.</summary>
    public required string SymbolKind { get; init; }

    /// <summary>Minimally qualified display name of the inspected symbol.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Name of the project declaring the symbol.</summary>
    public required string OwningProject { get; init; }

    /// <summary>Condensed XML doc summary, or null when absent.</summary>
    public string? DocSummary { get; init; }

    /// <summary>All declaring source locations, including partial parts.</summary>
    public required IReadOnlyList<NavigationSymbolLocation> Definitions { get; init; }

    /// <summary>Implementations, overrides, and derived types.</summary>
    public required IReadOnlyList<NavigationSymbolLocation> Implementations { get; init; }

    /// <summary>Semantic reference locations, capped by the requested limit.</summary>
    public required IReadOnlyList<NavigationSymbolLocation> References { get; init; }

    /// <summary>Total semantic references found before capping.</summary>
    public required int TotalReferenceCount { get; init; }
}
