namespace Fuse.Inspection.Brief;

/// <summary>
///     The compiler-distilled context pack for one worker slice: the files it owns, the projects that own them and
///     their target frameworks and direct references, the dependencies a worker may and may not use, the active
///     guard boundaries it must not cross, and the referenced surface outlines and test fixtures it should match,
///     filled in that order until the byte budget is spent.
/// </summary>
/// <param name="BudgetBytes">Requested byte budget.</param>
/// <param name="UsedBytes">Approximate rendered byte size of this pack.</param>
/// <param name="Truncated">True when lower-priority entries were omitted to stay within <paramref name="BudgetBytes"/>.</param>
/// <param name="OwnedFiles">Repository-relative C# files matched by the slice scope and owned by a project.</param>
/// <param name="OwningProjects">Projects owning the matched files.</param>
/// <param name="TargetFrameworks">One entry per owning project naming its target frameworks, such as <c>Lib: net10.0</c>.</param>
/// <param name="ProjectReferences">Direct project references available to the owning projects.</param>
/// <param name="AllowedDependencies">Projects a worker in this slice may reference: the owning projects' direct project references.</param>
/// <param name="DisallowedDependencies">Projects outside the slice that are neither owners nor allowed dependencies.</param>
/// <param name="ActiveGuards">Active frozen guard patterns intersecting the slice or a type it references.</param>
/// <param name="ReferencedSymbols">Compact outlines of external types referenced by the slice, ranked by reference frequency.</param>
/// <param name="TestFixtures">Public and internal test helpers and base classes in the owning test projects.</param>
/// <param name="ContractSurface">Ranked cross-stack contract entries intersecting the slice, or null when the brief names none.</param>
/// <param name="FrontendRoots">Repository-relative directories of frontend packages intersecting the slice.</param>
internal sealed record SliceContextBrief(
    int BudgetBytes,
    int UsedBytes,
    bool Truncated,
    IReadOnlyList<string>? OwnedFiles = null,
    IReadOnlyList<string>? OwningProjects = null,
    IReadOnlyList<string>? TargetFrameworks = null,
    IReadOnlyList<string>? ProjectReferences = null,
    IReadOnlyList<string>? AllowedDependencies = null,
    IReadOnlyList<string>? DisallowedDependencies = null,
    IReadOnlyList<string>? ActiveGuards = null,
    IReadOnlyList<BriefSymbolEntry>? ReferencedSymbols = null,
    IReadOnlyList<BriefTestFixture>? TestFixtures = null,
    IReadOnlyList<string>? ContractSurface = null,
    IReadOnlyList<string>? FrontendRoots = null)
{
    /// <summary>Repository-relative C# files matched by the slice scope.</summary>
    public IReadOnlyList<string> OwnedFiles { get; init; } = OwnedFiles ?? [];

    /// <summary>Projects owning the matched files.</summary>
    public IReadOnlyList<string> OwningProjects { get; init; } = OwningProjects ?? [];

    /// <summary>One entry per owning project naming its target frameworks.</summary>
    public IReadOnlyList<string> TargetFrameworks { get; init; } = TargetFrameworks ?? [];

    /// <summary>Direct project references available to the owning projects.</summary>
    public IReadOnlyList<string> ProjectReferences { get; init; } = ProjectReferences ?? [];

    /// <summary>Projects a worker in this slice may reference.</summary>
    public IReadOnlyList<string> AllowedDependencies { get; init; } = AllowedDependencies ?? [];

    /// <summary>Projects outside the slice that are neither owners nor allowed dependencies.</summary>
    public IReadOnlyList<string> DisallowedDependencies { get; init; } = DisallowedDependencies ?? [];

    /// <summary>Active frozen guard patterns intersecting the slice.</summary>
    public IReadOnlyList<string> ActiveGuards { get; init; } = ActiveGuards ?? [];

    /// <summary>Compact outlines of external types referenced by the slice, ranked by frequency.</summary>
    public IReadOnlyList<BriefSymbolEntry> ReferencedSymbols { get; init; } = ReferencedSymbols ?? [];

    /// <summary>Public and internal test helpers and base classes in the owning test projects.</summary>
    public IReadOnlyList<BriefTestFixture> TestFixtures { get; init; } = TestFixtures ?? [];

    /// <summary>Ranked cross-stack contract entries intersecting the slice, or null when the brief names none.</summary>
    public IReadOnlyList<string>? ContractSurface { get; init; } = ContractSurface;

    /// <summary>Repository-relative directories of frontend packages intersecting the slice.</summary>
    public IReadOnlyList<string> FrontendRoots { get; init; } = FrontendRoots ?? [];
}
