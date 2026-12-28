using Fuse.Paths;
namespace Fuse.Indexing.Abstractions;

/// <summary>One matched asset declaration returned by <see cref="IWorkspaceAssetIndex.Search"/>.</summary>
public sealed class AssetMatch
{
    /// <summary>The matched symbol, heading, table, or spec identifier.</summary>
    public required string Symbol { get; init; }

    /// <summary>Sub-kind label such as <c>yaml-id</c>, <c>heading</c>, <c>sql-table</c>, or <c>ts-export</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Asset category of the matched file.</summary>
    public required AssetKind AssetKind { get; init; }

    /// <summary>Repository path of the matched file.</summary>
    public required RepoPath Path { get; init; }

    /// <summary>1-based line number of the match.</summary>
    public required int Line { get; init; }

    /// <summary>Lower is a stronger match (0 = exact, 1 = prefix, 2 = substring or wildcard, 3 = outbound reference).</summary>
    public required int Rank { get; init; }
}
