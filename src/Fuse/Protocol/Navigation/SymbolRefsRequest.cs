namespace Fuse.Protocol.Navigation;

/// <summary>Wire request for <c>fuse refs</c>.</summary>
/// <param name="Target">Symbol to inspect.</param>
/// <param name="IncludeImplementations">True to include interface implementations, overrides, and derived types.</param>
/// <param name="MaxReferences">Maximum references returned in the report.</param>
internal sealed record SymbolRefsRequest(
    SymbolTargetSpec Target,
    bool IncludeImplementations = true,
    int MaxReferences = 100);
