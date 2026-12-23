namespace Fuse.Protocol.Analysis;

/// <summary>
///     Result of <c>fuse impact &lt;paths...&gt;</c>: the projects, files, and test projects affected by modifying the
///     named paths, for orchestrator slicing before spawning workers.
/// </summary>
/// <param name="InputPaths">Repository-relative paths that were queried.</param>
/// <param name="OwningProjects">Projects that directly own the input paths.</param>
/// <param name="AffectedProjects">Owning and transitive dependent projects.</param>
/// <param name="AffectedFiles">Candidate source files in reach of the input paths.</param>
/// <param name="AffectedTestProjects">Test projects that depend on the affected projects.</param>
/// <param name="BroadReach">True when the paths affect build props, solutions, or exceed single-slice reach.</param>
/// <param name="Summary">One-line summary of the impact radius.</param>
/// <param name="FrontendRoots">Repository-relative directories of frontend packages the impact reaches.</param>
/// <param name="CrossStackEdges">Backend-to-frontend contract edges intersecting the impact, with provenance and confidence.</param>
/// <param name="ContractsComplete">True when every contract source was indexed without truncation.</param>
/// <param name="HasCommittedArtifact">True when at least one committed OpenAPI artifact exists.</param>
/// <param name="Symbol">Queried symbol name when invoked with <c>--symbol</c>, or null for path impact.</param>
/// <param name="AffectedSymbols">Transitively impacted symbol display names when invoked with <c>--symbol</c>, or null.</param>
/// <param name="AssetReferences">Non-C# repository assets referencing modified C# types or SQL tables (labeled <c>text-ref</c>), or null.</param>
internal sealed record ImpactReport(
    string[]? InputPaths = null,
    string[]? OwningProjects = null,
    string[]? AffectedProjects = null,
    string[]? AffectedFiles = null,
    string[]? AffectedTestProjects = null,
    bool BroadReach = false,
    string Summary = "",
    string[]? FrontendRoots = null,
    ImpactReport.CrossStackEdgeEntry[]? CrossStackEdges = null,
    bool ContractsComplete = true,
    bool HasCommittedArtifact = false,
    string? Symbol = null,
    string[]? AffectedSymbols = null,
    ImpactReport.AssetReferenceEntry[]? AssetReferences = null)
{
    /// <summary>Repository-relative paths that were queried.</summary>
    public string[] InputPaths { get; init; } = InputPaths ?? [];

    /// <summary>Projects that directly own the input paths.</summary>
    public string[] OwningProjects { get; init; } = OwningProjects ?? [];

    /// <summary>Owning and transitive dependent projects.</summary>
    public string[] AffectedProjects { get; init; } = AffectedProjects ?? [];

    /// <summary>Candidate source files in reach of the input paths.</summary>
    public string[] AffectedFiles { get; init; } = AffectedFiles ?? [];

    /// <summary>Test projects that depend on the affected projects.</summary>
    public string[] AffectedTestProjects { get; init; } = AffectedTestProjects ?? [];

    /// <summary>One-line summary of the impact radius.</summary>
    public string Summary { get; init; } = Summary ?? "";

    /// <summary>Repository-relative directories of frontend packages the impact reaches.</summary>
    public string[] FrontendRoots { get; init; } = FrontendRoots ?? [];

    /// <summary>Backend-to-frontend contract edges intersecting the impact.</summary>
    public CrossStackEdgeEntry[] CrossStackEdges { get; init; } = CrossStackEdges ?? [];

    /// <summary>One directed backend-to-frontend contract edge, with provenance and confidence.</summary>
    /// <param name="SourceKind">Source node category (<c>endpoint</c>, <c>dto</c>, <c>openapi</c>, <c>generated_client</c>, <c>frontend_caller</c>).</param>
    /// <param name="SourcePath">Repository-relative path of the source file.</param>
    /// <param name="TargetKind">Target node category.</param>
    /// <param name="TargetPath">Repository-relative path of the target file.</param>
    /// <param name="Relation">Edge relation label.</param>
    /// <param name="Provenance">How the edge was established: <c>Semantic</c>, <c>SchemaArtifact</c>, <c>Inferred</c> or <c>Absent</c>.</param>
    /// <param name="Confidence">Confidence score in <c>[0.0, 1.0]</c>.</param>
    public sealed record CrossStackEdgeEntry(
        string SourceKind,
        string SourcePath,
        string TargetKind,
        string TargetPath,
        string Relation,
        string Provenance,
        double Confidence)
    {
        /// <summary>Source node category.</summary>
        public string SourceKind { get; init; } = SourceKind ?? "";

        /// <summary>Repository-relative path of the source file.</summary>
        public string SourcePath { get; init; } = SourcePath ?? "";

        /// <summary>Target node category.</summary>
        public string TargetKind { get; init; } = TargetKind ?? "";

        /// <summary>Repository-relative path of the target file.</summary>
        public string TargetPath { get; init; } = TargetPath ?? "";

        /// <summary>Edge relation label.</summary>
        public string Relation { get; init; } = Relation ?? "";

        /// <summary>How the edge was established.</summary>
        public string Provenance { get; init; } = Provenance ?? "";
    }

    /// <summary>One non-C# asset referencing a modified C# type, symbol, or SQL table.</summary>
    /// <param name="Path">Repository-relative path of the referencing asset.</param>
    /// <param name="Line">1-based line number of the first mention.</param>
    /// <param name="AssetKind">Asset category (<c>ts/svelte</c>, <c>yaml</c>, <c>markdown</c>, <c>sql</c>).</param>
    /// <param name="MatchedSymbol">Exact identifier or table name matched in the asset.</param>
    /// <param name="ReferenceKind">Confidence label: <c>text-ref</c> (indexed text mention) or <c>semantic-ref</c>.</param>
    public sealed record AssetReferenceEntry(
        string Path,
        int Line,
        string AssetKind,
        string MatchedSymbol,
        string ReferenceKind);
}
