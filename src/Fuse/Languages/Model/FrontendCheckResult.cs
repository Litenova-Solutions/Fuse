using Fuse.Check.Model;
namespace Fuse.Languages.Model;

/// <summary>Result of checking or linting frontend source files through <c>IFrontendBackend</c>.</summary>
/// <param name="Errors">Introduced diagnostics mapped to Fuse's canonical <see cref="CompilerError"/> shape.</param>
/// <param name="FilesChecked">Number of frontend source files checked.</param>
/// <param name="PrerequisiteAdvisory">Optional actionable prerequisite advisory (for example, missing <c>node_modules</c>, Node &lt; 20, or stale <c>svelte-kit sync</c>).</param>
/// <param name="Warnings">Non-fatal backend warnings (for example, skipped untrusted tsconfig plugins).</param>
internal sealed record FrontendCheckResult(
    IReadOnlyList<CompilerError> Errors,
    int FilesChecked,
    string? PrerequisiteAdvisory = null,
    IReadOnlyList<string>? Warnings = null)
{
    /// <summary>An empty clean check result.</summary>
    public static FrontendCheckResult Empty { get; } = new([], 0, null, []);

    /// <summary>Non-fatal backend warnings.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? [];
}
