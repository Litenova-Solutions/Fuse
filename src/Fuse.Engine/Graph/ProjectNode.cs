using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>One evaluated C# project: what it compiles, what it references, and whether it holds tests.</summary>
internal sealed class ProjectNode
{
    /// <summary>The project file.</summary>
    public required RepoPath Path { get; init; }

    public required string Name { get; init; }

    /// <summary>The MSBuild <c>RootNamespace</c> of the project, falling back to a sanitized project name when blank.</summary>
    public string RootNamespace { get; init; } = "";

    /// <summary>The directory that holds the project file.</summary>
    public required RepoPath Directory { get; init; }

    /// <summary>The project files it references, including any outside the repository, for which the graph has no node.</summary>
    public required IReadOnlyList<RepoPath> References { get; init; }

    /// <summary>The C# and Razor sources the project compiles.</summary>
    public required IReadOnlySet<RepoPath> Sources { get; init; }

    /// <summary>
    ///     The non-C# files MSBuild names for the project: every EmbeddedResource, Content and AdditionalFiles item, and every None item with a copy to output. A change to one belongs to this project, so test selection selects its tests as a change in the project does.
    /// </summary>
    public IReadOnlySet<RepoPath> NonSources { get; init; } = new HashSet<RepoPath>();

    /// <summary>
    ///     The files MSBuild passes to the project's analyzers and source generators as <c>AdditionalFiles</c> items, such
    ///     as <c>AnalyzerReleases.Unshipped.md</c>. An edit to one changes what the analyzers report, so the engine binds
    ///     the edited content and checks the project again.
    /// </summary>
    public IReadOnlySet<RepoPath> AdditionalFiles { get; init; } = new HashSet<RepoPath>();

    /// <summary>The packages the project references directly by name (its <c>PackageReference</c> items), compared ignoring case.</summary>
    public IReadOnlySet<string> PackageReferences { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     The project files it references with ReferenceOutputAssembly false: build this project first, with no assembly reference. A test project that starts an application as a child process declares the application this way, so the reference is its reach to the application.
    /// </summary>
    public IReadOnlyList<RepoPath> BuildOnlyReferences { get; init; } = [];

    /// <summary>
    ///     True when MSBuild adds the project's source files by default (<c>EnableDefaultCompileItems</c>). False means
    ///     only the <see cref="Sources"/> an evaluation names belong to the project; a file added later is not picked up.
    /// </summary>
    public bool EnableDefaultCompileItems { get; init; } = true;

    /// <summary>
    ///     The source files under <see cref="Directory"/> that an evaluation did not name as a Compile, Razor or
    ///     AdditionalFiles item, such as a file a <c>Compile Remove</c> takes out. An excluded source belongs to no
    ///     project through it, however close its directory is.
    /// </summary>
    public IReadOnlyList<RepoPath> ExcludedSources { get; init; } = [];

    /// <summary>The analyzer configuration files (<c>.editorconfig</c> and <c>.globalconfig</c>) that set options for this project's sources.</summary>
    public IReadOnlyList<RepoPath> AnalyzerConfigFiles { get; init; } = [];

    /// <summary>The target frameworks the project evaluates for, from each evaluation's <c>TargetFramework</c> property: one for a single-targeted project and one per inner evaluation for a multi-targeted project.</summary>
    public IReadOnlyList<string> TargetFrameworks { get; init; } = [];

    /// <summary>The files whose change requires re-evaluating this project (itself and its imports inside the repository).</summary>
    public required IReadOnlySet<RepoPath> EvaluationInputs { get; init; }

    /// <summary>The restore output; missing means the project must be restored before it can compile.</summary>
    public required RepoPath AssetsFile { get; init; }

    public required bool IsTest { get; init; }

    /// <summary>True for an application (console, web, worker) rather than a library: a framework, not source code, calls into it.</summary>
    public required bool IsExecutable { get; init; }

    /// <summary>
    ///     True when the project is a Microsoft.Testing.Platform test application rather than a VSTest project, from
    ///     what its packages set, whether or not the repository's <c>global.json</c> opts <c>dotnet test</c> into the
    ///     platform.
    /// </summary>
    public required bool UsesTestingPlatform { get; init; }

    /// <summary>The test framework its packages name, which spells a platform run's filter.</summary>
    public required TestFramework Framework { get; init; }

    /// <summary>True when the project's packages include Testcontainers, whose tests need a container runtime running.</summary>
    public required bool RequiresContainerRuntime { get; init; }

    /// <summary>
    ///     The absolute path of what a build of the project writes, one per target framework: the test application a
    ///     platform run without the <c>global.json</c> opt-in runs directly.
    /// </summary>
    public required IReadOnlyList<string> TargetPaths { get; init; }

    /// <summary>
    ///     The absolute path of the runsettings file the project names in <c>RunSettingsFilePath</c>, which
    ///     <c>dotnet test</c> on the project uses; null when it names none.
    /// </summary>
    public string? RunSettings { get; init; }

    public override string ToString() => Name;
}
