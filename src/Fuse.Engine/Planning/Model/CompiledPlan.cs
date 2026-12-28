namespace Fuse.Planning.Model;

/// <summary>
///     Immutable compiled multi-agent execution plan persisted as <c>plan.json</c> under the shared repository state
///     directory. Slices partition owned files into dependency-ordered waves with explicit cut edges and unowned files.
/// </summary>
/// <param name="PlanId">Unique plan identifier (lowercase alphanumeric/hyphen slug).</param>
/// <param name="BaseHeadOid">Commit SHA-1/SHA-256 of HEAD when the plan was compiled.</param>
/// <param name="TreeHash">Canonical hash over the scoped repository tree (normalized across path case and EOL).</param>
/// <param name="AuthoredSpecHash">Optional SHA-256 hash of an authored plan spec file when compiled from one.</param>
/// <param name="Workers">Target concurrency (1 to 256).</param>
/// <param name="Slices">Compiled slices ordered deterministically by wave and stable key.</param>
/// <param name="CutEdges">Explicit dependency edges cut when breaking oversized strongly connected components.</param>
/// <param name="UnownedFiles">Scoped files not assigned to any slice.</param>
/// <param name="FormatVersion">On-disk schema version (currently 1).</param>
internal sealed record CompiledPlan(
    string PlanId,
    string BaseHeadOid,
    string TreeHash,
    string? AuthoredSpecHash,
    int Workers,
    IReadOnlyList<PlannedSlice> Slices,
    IReadOnlyList<CutEdge> CutEdges,
    IReadOnlyList<string> UnownedFiles,
    int FormatVersion = 1);
