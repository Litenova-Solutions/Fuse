namespace Fuse.Protocol.Navigation;

/// <summary>Wire request for <c>fuse find</c>.</summary>
/// <param name="Query">Case-insensitive substring or <c>*</c> wildcard matching declared symbol names, or null when only <paramref name="Derived"/> is given.</param>
/// <param name="Derived">Optional base type simple name or wildcard naming the declared types to return.</param>
/// <param name="Project">Optional project name or project file path restricting the search.</param>
/// <param name="TypesOnly">True to return only declared types, without member occurrences.</param>
/// <param name="Max">Maximum matches returned, from 1 to 500.</param>
/// <param name="IncludeAll">True to search both C# and non-C# repository assets (<c>--all</c>).</param>
/// <param name="AssetKinds">Optional non-C# asset categories to search (<c>ts</c>, <c>svelte</c>, <c>frontend</c>, <c>yaml</c>, <c>markdown</c>, <c>sql</c>).</param>
internal sealed record FindRequest(
    string? Query = null,
    string? Derived = null,
    string? Project = null,
    bool TypesOnly = false,
    int Max = 50,
    bool IncludeAll = false,
    string[]? AssetKinds = null);
