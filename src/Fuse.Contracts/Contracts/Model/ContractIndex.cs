using Fuse.Paths;
namespace Fuse.Contracts.Model;

/// <summary>
///     Per-generation cached snapshot of cross-stack HTTP operations, contract changes, and backend-to-frontend edges,
///     plus stale-contract conflict detection for mixed full-stack judging.
/// </summary>
/// <param name="Operations">Discovered HTTP operations across ASP.NET Core and OpenAPI artifacts.</param>
/// <param name="Changes">Contract changes between HEAD and the current working tree.</param>
/// <param name="Edges">Directed cross-stack edges with provenance and confidence.</param>
/// <param name="HasCommittedArtifact">True when at least one committed OpenAPI/Swagger artifact exists.</param>
/// <param name="IsComplete">True when all contract sources (Roslyn semantic + artifacts + generated clients) were indexed without truncation.</param>
/// <param name="ContractDtoPaths">Repository-relative paths of C# files declaring endpoint-referenced DTOs.</param>
/// <param name="ArtifactPaths">Repository-relative paths of discovered OpenAPI/Swagger artifact files.</param>
/// <param name="GeneratedClientPaths">Repository-relative paths of detected generated TypeScript client files.</param>
/// <param name="EndpointLocations">Declaring location of each semantic endpoint, with the DTO files it uses.</param>
internal sealed record ContractIndex(
    IReadOnlyList<ContractOperationKey> Operations,
    IReadOnlyList<ContractChange> Changes,
    IReadOnlyList<CrossStackEdge> Edges,
    bool HasCommittedArtifact,
    bool IsComplete,
    IReadOnlyList<string>? ContractDtoPaths = null,
    IReadOnlyList<string>? ArtifactPaths = null,
    IReadOnlyList<string>? GeneratedClientPaths = null,
    IReadOnlyList<EndpointLocation>? EndpointLocations = null)
{
    /// <summary>Empty contract index for repositories with no cross-stack contract surface.</summary>
    public static ContractIndex Empty { get; } = new([], [], [], false, true, [], [], []);

    /// <summary>Repository-relative paths of C# files declaring endpoint-referenced DTOs.</summary>
    public IReadOnlyList<string> ContractDtoPaths { get; init; } = ContractDtoPaths ?? [];

    /// <summary>Repository-relative paths of discovered OpenAPI/Swagger artifact files.</summary>
    public IReadOnlyList<string> ArtifactPaths { get; init; } = ArtifactPaths ?? [];

    /// <summary>Repository-relative paths of detected generated TypeScript client files.</summary>
    public IReadOnlyList<string> GeneratedClientPaths { get; init; } = GeneratedClientPaths ?? [];

    /// <summary>Declaring location of each semantic endpoint, with the DTO files it uses.</summary>
    public IReadOnlyList<EndpointLocation> EndpointLocations { get; init; } = EndpointLocations ?? [];

    /// <summary>
    ///     Returns named stale-contract conflict messages when <paramref name="touchedPaths"/> modifies an
    ///     endpoint-referenced DTO (or OpenAPI artifact) without updating the downstream OpenAPI artifact and/or
    ///     generated TypeScript client that this repository tracks.
    /// </summary>
    public IReadOnlyList<string> StaleContractConflicts(IReadOnlyCollection<RepoPath> touchedPaths)
    {
        if (touchedPaths.Count == 0 || (ArtifactPaths.Count == 0 && GeneratedClientPaths.Count == 0))
            return [];

        var touched = new HashSet<string>(touchedPaths.Select(p => p.Relative), StringComparer.OrdinalIgnoreCase);
        var touchedDtos = ContractDtoPaths.Where(touched.Contains).ToList();
        var touchedArtifacts = ArtifactPaths.Where(touched.Contains).ToList();
        var touchedClients = GeneratedClientPaths.Where(touched.Contains).ToList();
        var conflicts = new List<string>();

        if (touchedDtos.Count > 0 && HasCommittedArtifact && ArtifactPaths.Count > 0 && touchedArtifacts.Count == 0)
        {
            conflicts.Add(
                $"stale contract artifact: modified contract DTO ({string.Join(", ", touchedDtos)}) without updating OpenAPI artifact ({string.Join(", ", ArtifactPaths)})");
        }

        if ((touchedDtos.Count > 0 || touchedArtifacts.Count > 0) && GeneratedClientPaths.Count > 0 && touchedClients.Count == 0)
        {
            var sourceLabel = touchedDtos.Count > 0
                ? $"contract DTO ({string.Join(", ", touchedDtos)})"
                : $"OpenAPI artifact ({string.Join(", ", touchedArtifacts)})";
            conflicts.Add(
                $"stale generated client: modified {sourceLabel} without regenerating TypeScript client ({string.Join(", ", GeneratedClientPaths)})");
        }

        return conflicts;
    }
}
