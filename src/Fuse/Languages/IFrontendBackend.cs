using Fuse.Graph;
using Fuse.Languages.Model;
using Fuse.Paths;
namespace Fuse.Languages;

/// <summary>
///     Engine-side abstraction over frontend language services (TypeScript, JavaScript, Svelte 5, ESLint, and Vitest).
///     Lives below features and <c>Fuse.Languages.Frontend</c> so features stay decoupled from Node sidecar transport
///     and Roslyn-only repositories incur zero Node process overhead when no frontend backend is active.
/// </summary>
internal interface IFrontendBackend : IDisposable
{
    /// <summary>Type-checks and compiles the given frontend files (optionally with in-memory candidate overlays).</summary>
    Task<FrontendCheckResult> CheckFilesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        IReadOnlyDictionary<RepoPath, string?>? overlays,
        CancellationToken ct);

    /// <summary>Runs ESLint over the given frontend files, returning severity-2 diagnostics mapped to <c>CompilerError</c>.</summary>
    Task<FrontendCheckResult> LintFilesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        bool applyFix,
        CancellationToken ct);

    /// <summary>Produces syntax- and re-lint-verified in-memory auto-fix proposals for the given frontend files.</summary>
    Task<IReadOnlyList<FrontendAutoFixResult>> PlanAutoFixAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        CancellationToken ct);

    /// <summary>Runs affected (or all) frontend tests for <paramref name="changedFiles"/>.</summary>
    Task<FrontendTestResult> RunAffectedTestsAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> changedFiles,
        bool runAll,
        int maxFailures,
        CancellationToken ct);

    /// <summary>Scans frontend source files for imports, exports, contract declarations, and generated-client markers.</summary>
    Task<IReadOnlyList<FrontendFileScan>> ScanFilesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        CancellationToken ct);

    /// <summary>Performs a UTF-16 AST range-splice three-way merge with semantic verification for one frontend file.</summary>
    Task<FrontendMergeResult> MergeThreeWayAsync(
        RepoRoot root,
        RepoPath path,
        string baseText,
        string leftText,
        string rightText,
        CancellationToken ct);

    /// <summary>Produces a syntax-level declaration outline for frontend files.</summary>
    Task<string?> OutlineAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        bool typesOnly,
        CancellationToken ct);

    /// <summary>Finds symbol definitions, implementations, and references in frontend files.</summary>
    Task<IReadOnlyList<(string Path, int Line, int Column, string LineText, string Kind)>> FindRefsAsync(
        RepoRoot root,
        RepoGraph graph,
        RepoPath file,
        int line,
        int column,
        int maxRefs,
        CancellationToken ct);

    /// <summary>Returns current combined RSS of resident frontend sidecar processes in bytes.</summary>
    long GetMemoryUsageBytes();

    /// <summary>Sheds idle or cached frontend sidecar workers in response to engine memory pressure.</summary>
    Task ShedAsync(CancellationToken ct);
}
