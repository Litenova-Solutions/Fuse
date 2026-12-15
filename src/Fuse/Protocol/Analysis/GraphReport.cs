namespace Fuse.Protocol.Analysis;

/// <summary>
///     Result of <c>fuse graph</c>: the repository's project DAG, coupling clusters, and test ownership map for
///     disjoint orchestrator slicing.
/// </summary>
/// <param name="Tree">Tree stamp when the graph was read.</param>
/// <param name="Projects">Projects in the repository and their reference edges.</param>
/// <param name="Clusters">Coupled project groups that share references or tight dependencies.</param>
/// <param name="TestOwners">Mapping from each test project to the source projects it covers.</param>
/// <param name="FrontendRoots">Frontend packages in the repository.</param>
/// <param name="CrossStackEdges">Backend-to-frontend contract edges with provenance and confidence.</param>
/// <param name="ContractsComplete">True when every contract source was indexed without truncation.</param>
/// <param name="HasCommittedArtifact">True when at least one committed OpenAPI artifact exists.</param>
internal sealed record GraphReport(
    string Tree,
    GraphReport.ProjectNode[]? Projects = null,
    GraphReport.CouplingCluster[]? Clusters = null,
    GraphReport.TestOwnership[]? TestOwners = null,
    GraphReport.FrontendRoot[]? FrontendRoots = null,
    GraphReport.CrossStackEdgeEntry[]? CrossStackEdges = null,
    bool ContractsComplete = true,
    bool HasCommittedArtifact = false)
{
    /// <summary>Tree stamp when the graph was read.</summary>
    public string Tree { get; init; } = Tree ?? "";

    /// <summary>Projects in the repository and their reference edges.</summary>
    public ProjectNode[] Projects { get; init; } = Projects ?? [];

    /// <summary>Coupled project groups.</summary>
    public CouplingCluster[] Clusters { get; init; } = Clusters ?? [];

    /// <summary>Test projects and the projects they cover.</summary>
    public TestOwnership[] TestOwners { get; init; } = TestOwners ?? [];

    /// <summary>Frontend packages in the repository.</summary>
    public FrontendRoot[] FrontendRoots { get; init; } = FrontendRoots ?? [];

    /// <summary>Backend-to-frontend contract edges with provenance and confidence.</summary>
    public CrossStackEdgeEntry[] CrossStackEdges { get; init; } = CrossStackEdges ?? [];

    /// <summary>One project in the repository DAG.</summary>
    /// <param name="Name">Project name without extension.</param>
    /// <param name="Path">Repository-relative path to the project file.</param>
    /// <param name="References">Names of projects this project references.</param>
    /// <param name="ReferencedBy">Names of projects that reference this project.</param>
    /// <param name="IsTestProject">True when the project is a test project.</param>
    /// <param name="TargetFramework">Primary target framework, or null.</param>
    /// <param name="Files">Repository-relative paths of C# files compiled by this project.</param>
    public sealed record ProjectNode(
        string Name,
        string Path,
        string[]? References = null,
        string[]? ReferencedBy = null,
        bool IsTestProject = false,
        string? TargetFramework = null,
        string[]? Files = null)
    {
        /// <summary>Names of projects this project references.</summary>
        public string[] References { get; init; } = References ?? [];

        /// <summary>Names of projects that reference this project.</summary>
        public string[] ReferencedBy { get; init; } = ReferencedBy ?? [];

        /// <summary>Repository-relative paths of C# files compiled by this project.</summary>
        public string[] Files { get; init; } = Files ?? [];
    }

    /// <summary>Projects coupled through shared dependencies or direct references.</summary>
    /// <param name="Name">Cluster name.</param>
    /// <param name="Projects">Projects belonging to this cluster.</param>
    /// <param name="SharedDependencies">Shared upstream dependencies.</param>
    public sealed record CouplingCluster(
        string Name,
        string[]? Projects = null,
        string[]? SharedDependencies = null)
    {
        /// <summary>Projects belonging to this cluster.</summary>
        public string[] Projects { get; init; } = Projects ?? [];

        /// <summary>Shared upstream dependencies.</summary>
        public string[] SharedDependencies { get; init; } = SharedDependencies ?? [];
    }

    /// <summary>One test project and the projects whose tests it runs.</summary>
    /// <param name="TestProject">Name of the test project.</param>
    /// <param name="CoveredProjects">Names of production projects covered by this test project.</param>
    public sealed record TestOwnership(string TestProject, string[]? CoveredProjects = null)
    {
        /// <summary>Names of production projects covered by this test project.</summary>
        public string[] CoveredProjects { get; init; } = CoveredProjects ?? [];
    }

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
    public sealed record FrontendRoot(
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

    /// <summary>One directed edge connecting a backend endpoint or DTO, an OpenAPI artifact, a generated client, or a frontend caller.</summary>
    /// <param name="SourceKind">Source node category (<c>endpoint</c>, <c>dto</c>, <c>openapi</c>, <c>generated_client</c>, <c>frontend_caller</c>).</param>
    /// <param name="SourcePath">Repository-relative path of the source file.</param>
    /// <param name="TargetKind">Target node category.</param>
    /// <param name="TargetPath">Repository-relative path of the target file.</param>
    /// <param name="Relation">Edge relation label (for example, <c>returns_dto</c>, <c>emits_schema</c>, <c>generates_client</c>, <c>imports_client</c>).</param>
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
}
