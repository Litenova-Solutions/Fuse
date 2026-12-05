namespace Fuse.Protocol.Navigation;

/// <summary>Wire answer for <c>fuse refs</c>.</summary>
/// <param name="SymbolKind">Resolved symbol kind such as class, interface, method, or property.</param>
/// <param name="DisplayName">Minimally qualified display signature of the symbol.</param>
/// <param name="OwningProject">Project declaring the symbol.</param>
/// <param name="DocSummary">Condensed XML doc summary, or null when absent.</param>
/// <param name="Definitions">All declaring source locations, including partial parts.</param>
/// <param name="Implementations">Implementations, overrides, and derived types.</param>
/// <param name="References">Semantic references capped by the request limit.</param>
/// <param name="TotalReferenceCount">Total semantic references found before truncation.</param>
/// <param name="ElapsedMs">Server execution time in milliseconds.</param>
internal sealed record SymbolRefsReport(
    string SymbolKind,
    string DisplayName,
    string OwningProject,
    string? DocSummary,
    ReportedSymbolLocation[] Definitions,
    ReportedSymbolLocation[] Implementations,
    ReportedSymbolLocation[] References,
    int TotalReferenceCount,
    long ElapsedMs)
{
    /// <summary>All declaring locations, never null after deserialization.</summary>
    public ReportedSymbolLocation[] Definitions { get; init; } = Definitions ?? [];

    /// <summary>Implementations, overrides, and derived types, never null after deserialization.</summary>
    public ReportedSymbolLocation[] Implementations { get; init; } = Implementations ?? [];

    /// <summary>Semantic references, never null after deserialization.</summary>
    public ReportedSymbolLocation[] References { get; init; } = References ?? [];
}
