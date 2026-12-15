using Fuse.Harnesses.Adapters;
using Fuse.Paths;
using Fuse.Repo.Tracking;
namespace Fuse.Harnesses.Setup;

/// <summary>
///     What <c>fuse init</c> decides before it writes any settings file: whether the repository holds a C# project, a
///     frontend package, or either, which harnesses the repository already shows, and whether VS Code is present.
///     A frontend-only repository (a <c>package.json</c> and no <c>.csproj</c>) is a repository Fuse serves, so the
///     probe behind <see cref="Probe"/> accepts either project kind and refuses only a repository with neither.
/// </summary>
internal static class InitOperation
{
    /// <summary>Whether a repository holds C# projects, frontend packages, or both.</summary>
    /// <param name="HasCSharpProjects">True when git knows a kept <c>.csproj</c> in the repository.</param>
    /// <param name="HasFrontendProjects">True when git knows a kept <c>package.json</c> in the repository.</param>
    internal sealed record Probe(bool HasCSharpProjects, bool HasFrontendProjects)
    {
        /// <summary>True when either project kind is present, which is all <c>fuse init</c> requires.</summary>
        internal bool HasAnyProjects => HasCSharpProjects || HasFrontendProjects;
    }

    /// <summary>The <see cref="Probe"/> of <paramref name="root"/>, from two git listings and no engine start.</summary>
    internal static async Task<Probe> ProbeAsync(RepoRoot root, CancellationToken cancellationToken) =>
        new(
            await RepoProbe.HasCSharpProjectsAsync(root, cancellationToken).ConfigureAwait(false),
            await RepoProbe.HasFrontendProjectsAsync(root, cancellationToken).ConfigureAwait(false));

    /// <summary>Whether the repository holds a <c>.vscode</c> entry, file or folder, for the MCP server registration.</summary>
    internal static bool HasVsCode(RepoRoot root) => Path.Exists(Path.Combine(root.Path, ".vscode"));

    /// <summary>
    ///     The harnesses <paramref name="root"/> already uses, in registration order. A repository showing no harness
    ///     and no VS Code gets Claude Code's hooks, as it always has.
    /// </summary>
    internal static IReadOnlyList<Harness> HarnessesFor(RepoRoot root)
    {
        var found = SupportedHarnesses.All.Where(h => h.IsUsedIn(root)).ToList();
        if (found.Count == 0 && !HasVsCode(root))
            found.Add(new ClaudeCode());
        return found;
    }
}
