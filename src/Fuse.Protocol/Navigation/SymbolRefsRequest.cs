namespace Fuse.Protocol.Navigation;

/// <summary>Wire request for <c>fuse refs</c>.</summary>
/// <param name="Target">Symbol to inspect.</param>
/// <param name="IncludeImplementations">True to include interface implementations, overrides, and derived types.</param>
/// <param name="MaxReferences">Maximum references returned in the report.</param>
/// <param name="Depth">Transitive caller depth when <paramref name="CallersOnly"/> is true (default 1, max 8).</param>
/// <param name="CallersOnly">True when the caller asked for <c>--callers</c>.</param>
internal sealed record SymbolRefsRequest(
    SymbolTargetSpec Target,
    bool IncludeImplementations = true,
    int MaxReferences = 100,
    int Depth = 1,
    bool CallersOnly = false);
