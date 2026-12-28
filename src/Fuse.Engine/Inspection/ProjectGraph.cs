namespace Fuse.Inspection;

/// <summary>The repository's project graph: its projects, the clusters they form, and which test projects cover them.</summary>
/// <param name="Tree">Tree stamp when the graph was read.</param>
/// <param name="Projects">Projects in the repository and their reference edges.</param>
/// <param name="Clusters">Coupled project groups.</param>
/// <param name="TestOwners">Test projects and the projects they cover.</param>
/// <param name="FrontendRoots">Frontend packages in the repository.</param>
/// <param name="CrossStackEdges">Backend-to-frontend contract edges with provenance and confidence.</param>
/// <param name="ContractsComplete">True when every contract source was indexed without truncation.</param>
/// <param name="HasCommittedArtifact">True when at least one committed OpenAPI artifact exists.</param>
internal sealed record ProjectGraph(
    string Tree,
    GraphProject[]? Projects = null,
    ProjectCluster[]? Clusters = null,
    TestCoverage[]? TestOwners = null,
    ProjectGraph.FrontendRoot[]? FrontendRoots = null,
    ProjectGraph.CrossStackEdge[]? CrossStackEdges = null,
    bool ContractsComplete = true,
    bool HasCommittedArtifact = false)
{
    /// <summary>Tree stamp when the graph was read.</summary>
    public string Tree { get; init; } = Tree ?? "";

    /// <summary>Projects in the repository and their reference edges.</summary>
    public GraphProject[] Projects { get; init; } = Projects ?? [];

    /// <summary>Coupled project groups.</summary>
    public ProjectCluster[] Clusters { get; init; } = Clusters ?? [];

    /// <summary>Test projects and the projects they cover.</summary>
    public TestCoverage[] TestOwners { get; init; } = TestOwners ?? [];

    /// <summary>Frontend packages in the repository.</summary>
    public FrontendRoot[] FrontendRoots { get; init; } = FrontendRoots ?? [];

    /// <summary>Backend-to-frontend contract edges with provenance and confidence.</summary>
    public CrossStackEdge[] CrossStackEdges { get; init; } = CrossStackEdges ?? [];

    /// <summary>One frontend package in the repository.</summary>
    /// <param name="Name">Package name from its manifest, or the directory name when it declares none.</param>
    /// <param name="RootDirectory">Repository-relative directory holding the manifest.</param>
    /// <param name="PackageJsonPath">Repository-relative path to the manifest.</param>
    /// <param name="PackageManager">Package manager the package uses: <c>pnpm</c>, <c>npm</c>, <c>yarn</c>, <c>bun</c> or <c>unknown</c>.</param>
    /// <param name="TsConfigPaths">Leaf TypeScript configurations that shard this package.</param>
    /// <param name="HasTypeScript">True when the package names TypeScript or holds a leaf configuration.</param>
    /// <param name="HasSvelte">True when the package holds Svelte content.</param>
    /// <param name="HasSvelteKit">True when the package uses SvelteKit.</param>
    /// <param name="TestRunner">Test runner the manifest names: <c>vitest</c>, <c>jest</c>, <c>playwright</c> or <c>none</c>.</param>
    /// <param name="OpenApiArtifacts">OpenAPI documents the package holds.</param>
    internal sealed record FrontendRoot(
        string Name,
        string RootDirectory,
        string PackageJsonPath,
        string PackageManager,
        string[]? TsConfigPaths = null,
        bool HasTypeScript = false,
        bool HasSvelte = false,
        bool HasSvelteKit = false,
        string TestRunner = "none",
        string[]? OpenApiArtifacts = null)
    {
        /// <summary>Package name.</summary>
        public string Name { get; init; } = Name ?? "";

        /// <summary>Repository-relative directory holding the manifest.</summary>
        public string RootDirectory { get; init; } = RootDirectory ?? "";

        /// <summary>Repository-relative path to the manifest.</summary>
        public string PackageJsonPath { get; init; } = PackageJsonPath ?? "";

        /// <summary>Package manager the package uses.</summary>
        public string PackageManager { get; init; } = PackageManager ?? "unknown";

        /// <summary>Leaf TypeScript configurations that shard this package.</summary>
        public string[] TsConfigPaths { get; init; } = TsConfigPaths ?? [];

        /// <summary>True when the package names TypeScript or holds a leaf configuration.</summary>
        public bool HasTypeScript { get; init; } = HasTypeScript;

        /// <summary>True when the package holds Svelte content.</summary>
        public bool HasSvelte { get; init; } = HasSvelte;

        /// <summary>True when the package uses SvelteKit.</summary>
        public bool HasSvelteKit { get; init; } = HasSvelteKit;

        /// <summary>Test runner the manifest names.</summary>
        public string TestRunner { get; init; } = TestRunner ?? "none";

        /// <summary>OpenAPI documents the package holds.</summary>
        public string[] OpenApiArtifacts { get; init; } = OpenApiArtifacts ?? [];
    }

    /// <summary>One directed backend-to-frontend contract edge, with provenance and confidence.</summary>
    /// <param name="SourceKind">Source node category (<c>endpoint</c>, <c>dto</c>, <c>openapi</c>, <c>generated_client</c>, <c>frontend_caller</c>).</param>
    /// <param name="SourcePath">Repository-relative path of the source file.</param>
    /// <param name="TargetKind">Target node category.</param>
    /// <param name="TargetPath">Repository-relative path of the target file.</param>
    /// <param name="Relation">Edge relation label.</param>
    /// <param name="Provenance">How the edge was established: <c>Semantic</c>, <c>SchemaArtifact</c>, <c>Inferred</c> or <c>Absent</c>.</param>
    /// <param name="Confidence">Confidence score in <c>[0.0, 1.0]</c>.</param>
    internal sealed record CrossStackEdge(
        string SourceKind,
        string SourcePath,
        string TargetKind,
        string TargetPath,
        string Relation,
        string Provenance,
        double Confidence);
}
