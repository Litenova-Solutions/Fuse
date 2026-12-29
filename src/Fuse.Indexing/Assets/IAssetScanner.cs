namespace Fuse.Workspace.Indexing.Assets;

/// <summary>
///     Extracts searchable declarations, headings, identifiers, and outbound symbol or file references from one
///     non-C# repository file without spawning external processes.
/// </summary>
internal interface IAssetScanner
{
    /// <summary>Returns true when this scanner handles <paramref name="relativePath"/>.</summary>
    /// <param name="relativePath">Repository-relative file path with forward slashes.</param>
    /// <returns>True when this scanner should parse the file.</returns>
    bool CanScan(string relativePath);

    /// <summary>Scans <paramref name="text"/> for searchable entries and outbound identifier references.</summary>
    /// <param name="relativePath">Repository-relative file path with forward slashes.</param>
    /// <param name="text">UTF-8 contents of the file.</param>
    /// <returns>The indexed declarations and outbound references discovered in the file.</returns>
    ScanResult Scan(string relativePath, string text);

    /// <summary>One indexed symbol, heading, table, component, or spec identifier inside a non-C# asset.</summary>
    /// <param name="Symbol">The declared identifier, heading, table name, or spec id.</param>
    /// <param name="Kind">Sub-kind label such as <c>yaml-id</c>, <c>heading</c>, <c>sql-table</c>, <c>ts-export</c>, or <c>svelte-component</c>.</param>
    /// <param name="AssetKind">The asset category of the file.</param>
    /// <param name="Path">Repository-relative file path.</param>
    /// <param name="Line">1-based line number of the declaration.</param>
    sealed record AssetEntry(string Symbol, string Kind, AssetKind AssetKind, string Path, int Line);

    /// <summary>One outbound text mention of a C# type, SQL table, or relative file path inside a non-C# asset.</summary>
    /// <param name="Target">Exact identifier, qualified name, or <c>schema.table</c> mentioned in the asset.</param>
    /// <param name="AssetKind">The asset category of the referencing file.</param>
    /// <param name="Path">Repository-relative path of the referencing file.</param>
    /// <param name="Line">1-based line number of the first occurrence in the file.</param>
    sealed record AssetReference(string Target, AssetKind AssetKind, string Path, int Line);

    /// <summary>Combined output of scanning one non-C# file.</summary>
    /// <param name="AssetKind">Asset category assigned to the file.</param>
    /// <param name="Entries">Searchable declarations and headings in the file.</param>
    /// <param name="References">Outbound identifier mentions for cross-asset impact lookup.</param>
    sealed record ScanResult(AssetKind AssetKind, AssetEntry[] Entries, AssetReference[] References);
}
