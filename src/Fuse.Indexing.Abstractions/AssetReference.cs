using Fuse.Paths;
namespace Fuse.Indexing.Abstractions;

/// <summary>One outbound text mention of a C# type, SQL table, or relative file path inside a non-C# asset.</summary>
public sealed class AssetReference
{
    /// <summary>Exact identifier, qualified name, or <c>schema.table</c> mentioned in the asset.</summary>
    public required string Target { get; init; }

    /// <summary>Asset category of the referencing file.</summary>
    public required AssetKind AssetKind { get; init; }

    /// <summary>Repository path of the referencing file.</summary>
    public required RepoPath Path { get; init; }

    /// <summary>1-based line number of the first occurrence in the file.</summary>
    public required int Line { get; init; }
}
