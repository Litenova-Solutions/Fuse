namespace Fuse.Navigation.Model;

/// <summary>Domain result of a semantic symbol reference lookup.</summary>
/// <param name="SymbolKind">Symbol kind such as class, interface, method, or property.</param>
/// <param name="DisplayName">Minimally qualified display signature.</param>
/// <param name="OwningProject">Name of the project declaring the symbol.</param>
/// <param name="DocSummary">Condensed XML doc summary, or null when absent.</param>
/// <param name="Definitions">All declaring source locations, including partials.</param>
/// <param name="Implementations">Implementations, overrides, and derived types.</param>
/// <param name="References">Semantic reference locations, capped by the requested limit.</param>
/// <param name="TotalReferenceCount">Total semantic references found before capping.</param>
/// <param name="ElapsedMs">Elapsed execution time in milliseconds.</param>
internal sealed record SymbolRefsResult(
    string SymbolKind,
    string DisplayName,
    string OwningProject,
    string? DocSummary,
    IReadOnlyList<SymbolLocationResult> Definitions,
    IReadOnlyList<SymbolLocationResult> Implementations,
    IReadOnlyList<SymbolLocationResult> References,
    int TotalReferenceCount,
    long ElapsedMs);
