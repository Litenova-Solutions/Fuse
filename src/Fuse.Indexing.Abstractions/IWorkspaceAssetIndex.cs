namespace Fuse.Indexing.Abstractions;

/// <summary>Refreshes and searches the persistent inverted index over non-C# repository assets.</summary>
public interface IWorkspaceAssetIndex
{
    /// <summary>Refreshes the index against the repository's current files, skipping unchanged files.</summary>
    /// <param name="persistenceKey">Optional cache key naming the persisted binary file.</param>
    /// <param name="cancellationToken">Cancels enumeration and scanning.</param>
    Task RefreshAsync(string? persistenceKey, CancellationToken cancellationToken);

    /// <summary>Searches indexed assets for <paramref name="query"/>, optionally filtered to <paramref name="kinds"/>.</summary>
    /// <param name="query">Query text or wildcard pattern.</param>
    /// <param name="kinds">Optional set of allowed asset categories, or null for all.</param>
    /// <param name="max">Maximum results returned.</param>
    /// <returns>The total match count before capping and the ranked matches.</returns>
    (int TotalCount, IReadOnlyList<AssetMatch> Matches) Search(string query, IReadOnlySet<AssetKind>? kinds, int max);

    /// <summary>Returns every asset reference that mentions any exact identifier in <paramref name="identifiers"/>.</summary>
    /// <param name="identifiers">Exact type names, symbol names, or SQL table names to look up.</param>
    /// <param name="excludedPaths">Repository-relative paths already in the input set to exclude.</param>
    /// <returns>Distinct asset references ordered by path and line number.</returns>
    IReadOnlyList<AssetReference> FindReferencingAssets(
        IEnumerable<string> identifiers,
        IReadOnlySet<string>? excludedPaths = null);
}
