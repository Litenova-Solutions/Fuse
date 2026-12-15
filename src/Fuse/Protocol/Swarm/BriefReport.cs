namespace Fuse.Protocol.Swarm;

/// <summary>Compiler-distilled context pack returned by <c>fuse brief</c>.</summary>
/// <param name="BudgetBytes">Requested byte budget.</param>
/// <param name="UsedBytes">Approximate rendered byte size of this pack.</param>
/// <param name="Truncated">True when lower-priority symbols were omitted to stay within <paramref name="BudgetBytes"/>.</param>
/// <param name="OwnedFiles">Repository-relative C# files matched by the slice scope.</param>
/// <param name="OwningProjects">Projects owning the matched files.</param>
/// <param name="ProjectReferences">Direct project references available to the owning projects.</param>
/// <param name="ActiveGuards">Active frozen contract guard rules intersecting or referenced by this slice.</param>
/// <param name="ReferencedSymbols">Compact outlines of external types/interfaces referenced by the slice, ranked by reference frequency.</param>
/// <param name="TestFixtures">Public and internal test helpers and base classes found in owning test projects.</param>
/// <param name="TargetFrameworks">One entry per owning project naming its target frameworks, such as <c>Lib: net10.0</c>.</param>
/// <param name="AllowedDependencies">Projects a worker in this slice may reference: the owning projects' direct project references.</param>
/// <param name="DisallowedDependencies">Projects outside the slice that are neither owners nor allowed dependencies.</param>
/// <param name="ContractSurface">Cross-stack contract entries intersecting the slice, or null when the brief names none.</param>
/// <param name="FrontendRoots">Repository-relative directories of frontend packages intersecting the slice.</param>
internal sealed record BriefReport(
    int BudgetBytes,
    int UsedBytes,
    bool Truncated,
    string[]? OwnedFiles = null,
    string[]? OwningProjects = null,
    string[]? ProjectReferences = null,
    string[]? ActiveGuards = null,
    BriefReport.SymbolEntry[]? ReferencedSymbols = null,
    BriefReport.TestFixtureEntry[]? TestFixtures = null,
    string[]? TargetFrameworks = null,
    string[]? AllowedDependencies = null,
    string[]? DisallowedDependencies = null,
    string[]? ContractSurface = null,
    string[]? FrontendRoots = null)
{
    /// <summary>Matched C# source files.</summary>
    public string[] OwnedFiles { get; init; } = OwnedFiles ?? [];

    /// <summary>Owning project names.</summary>
    public string[] OwningProjects { get; init; } = OwningProjects ?? [];

    /// <summary>Direct project references.</summary>
    public string[] ProjectReferences { get; init; } = ProjectReferences ?? [];

    /// <summary>Active guard descriptions.</summary>
    public string[] ActiveGuards { get; init; } = ActiveGuards ?? [];

    /// <summary>Referenced external symbols ranked by frequency.</summary>
    public SymbolEntry[] ReferencedSymbols { get; init; } = ReferencedSymbols ?? [];

    /// <summary>Test fixtures and helpers in owning test projects.</summary>
    public TestFixtureEntry[] TestFixtures { get; init; } = TestFixtures ?? [];

    /// <summary>One entry per owning project naming its target frameworks.</summary>
    public string[] TargetFrameworks { get; init; } = TargetFrameworks ?? [];

    /// <summary>Projects a worker in this slice may reference.</summary>
    public string[] AllowedDependencies { get; init; } = AllowedDependencies ?? [];

    /// <summary>Projects outside the slice that are neither owners nor allowed dependencies.</summary>
    public string[] DisallowedDependencies { get; init; } = DisallowedDependencies ?? [];

    /// <summary>Cross-stack contract entries intersecting the slice, or null when the brief names none.</summary>
    public string[]? ContractSurface { get; init; } = ContractSurface;

    /// <summary>Repository-relative directories of frontend packages intersecting the slice.</summary>
    public string[] FrontendRoots { get; init; } = FrontendRoots ?? [];

    /// <summary>One external type or interface outline referenced by the slice.</summary>
    /// <param name="Symbol">Fully qualified type name.</param>
    /// <param name="Project">Owning project or assembly name.</param>
    /// <param name="File">Repository-relative declaring file path, or empty for metadata types.</param>
    /// <param name="ReferenceCount">How many times the slice references this symbol.</param>
    /// <param name="Members">Compact member signature lines.</param>
    public sealed record SymbolEntry(
        string Symbol,
        string Project,
        string File,
        int ReferenceCount,
        string[]? Members = null)
    {
        /// <summary>Fully qualified type name.</summary>
        public string Symbol { get; init; } = Symbol ?? "";

        /// <summary>Owning project or assembly name.</summary>
        public string Project { get; init; } = Project ?? "";

        /// <summary>Declaring file path.</summary>
        public string File { get; init; } = File ?? "";

        /// <summary>Compact member signatures.</summary>
        public string[] Members { get; init; } = Members ?? [];
    }

    /// <summary>One test helper or fixture class discovered in an owning test project.</summary>
    /// <param name="TypeName">Qualified helper or fixture type name.</param>
    /// <param name="Project">Owning test project name.</param>
    /// <param name="File">Repository-relative file path.</param>
    /// <param name="Members">Key helper method/property signatures.</param>
    public sealed record TestFixtureEntry(
        string TypeName,
        string Project,
        string File,
        string[]? Members = null)
    {
        /// <summary>Helper or fixture type name.</summary>
        public string TypeName { get; init; } = TypeName ?? "";

        /// <summary>Owning test project name.</summary>
        public string Project { get; init; } = Project ?? "";

        /// <summary>Repository-relative file path.</summary>
        public string File { get; init; } = File ?? "";

        /// <summary>Key helper signatures.</summary>
        public string[] Members { get; init; } = Members ?? [];
    }
}
