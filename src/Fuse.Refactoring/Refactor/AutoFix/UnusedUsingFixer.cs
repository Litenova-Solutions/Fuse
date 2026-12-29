using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.AutoFix;

/// <summary>
/// Removes the verified-unused using directives of the targeted documents: the using rewriter prunes only the
/// usings the compiler reports as unnecessary, and each prune is kept only when a recompile of the project
/// reports no new error, so a used using keeps its directive.
/// </summary>
internal static class UnusedUsingFixer
{
    /// <summary>
    /// Removes the unused usings of the targeted documents from the in-memory solution.
    /// </summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns <paramref name="targetPaths"/>; paths outside it become conflicts.</param>
    /// <param name="targetPaths">C# files or directories to fix, as canonical repository paths.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The transformed solution with no file moves, no deletions, and one conflict per path outside the root.</returns>
    internal static async Task<TransformStepResult> ApplyAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targetPaths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(targetPaths);
        var conflicts = new List<RefactorConflict>();
        var working = solution;
        var documents = ResolveDocuments(working, root, targetPaths, conflicts);
        foreach (var id in documents)
        {
            var document = working.GetDocument(id);
            if (document is null)
                continue;
            var before = await ErrorCountsOfAsync(document, cancellationToken).ConfigureAwait(false);
            var pruned = await new UsingDirectiveRewriter().RemoveUnusedUsingsAsync(document, null, cancellationToken).ConfigureAwait(false);
            if (ReferenceEquals(pruned, document))
                continue;
            var after = await ErrorCountsOfAsync(pruned, cancellationToken).ConfigureAwait(false);
            if (IntroducesNewError(before, after))
                continue;
            working = pruned.Project.Solution;
        }

        return new TransformStepResult(working, [], [], conflicts, []);
    }

    /// <summary>The ids of the C# documents the targets address, recording a conflict for paths outside the root.</summary>
    /// <param name="solution">The solution whose documents to resolve.</param>
    /// <param name="root">The repository that owns the targets.</param>
    /// <param name="targets">C# files or directories, as canonical repository paths.</param>
    /// <param name="conflicts">Collects one conflict per path outside the repository root.</param>
    private static List<DocumentId> ResolveDocuments(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, List<RefactorConflict> conflicts)
    {
        var self = root.PathOf(root.Path);
        var ids = new List<DocumentId>();
        var seen = new HashSet<DocumentId>();
        foreach (var target in targets)
        {
            if (!target.Matches(self.Absolute) && !target.IsUnder(self))
            {
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.OutOfRepository,
                    target,
                    "Path '" + target.Relative + "' lies outside the repository root, so its usings were left unchanged."));
                continue;
            }

            if (target.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var id in solution.GetDocumentIdsWithFilePath(target.Absolute))
                {
                    if (seen.Add(id))
                        ids.Add(id);
                }
            }
            else if (Directory.Exists(target.Absolute))
            {
                foreach (var project in solution.Projects)
                {
                    foreach (var document in project.Documents)
                    {
                        if (document.FilePath is null || !target.Encloses(document.FilePath))
                            continue;
                        if (!document.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (seen.Add(document.Id))
                            ids.Add(document.Id);
                    }
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// The error counts relevant to pruning usings in <paramref name="document"/>, keyed by diagnostic id and message.
    /// Non-global using directives can only affect the declaring file, so single-tree diagnostics suffice unless the
    /// file contains a <c>global using</c> directive.
    /// </summary>
    /// <param name="document">The document whose diagnostics to count.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static async Task<Dictionary<string, int>> ErrorCountsOfAsync(Document document, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var hasGlobalUsing = false;
        if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
        {
            foreach (var u in cu.Usings)
            {
                if (!u.GlobalKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.None))
                {
                    hasGlobalUsing = true;
                    break;
                }
            }
        }

        if (!hasGlobalUsing)
        {
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (model is null)
                return counts;
            foreach (var diagnostic in model.GetDiagnostics(cancellationToken: cancellationToken))
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                    continue;
                var key = diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
                counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
            }

            return counts;
        }

        var compilation = await document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
            return counts;
        foreach (var diagnostic in compilation.GetDiagnostics(cancellationToken))
        {
            if (diagnostic.Severity != DiagnosticSeverity.Error)
                continue;
            var key = diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        return counts;
    }

    /// <summary>True when <paramref name="after"/> reports any error key more often than <paramref name="before"/>.</summary>
    /// <param name="before">The error counts before the prune.</param>
    /// <param name="after">The error counts after the prune.</param>
    private static bool IntroducesNewError(Dictionary<string, int> before, Dictionary<string, int> after)
    {
        foreach (var (key, count) in after)
        {
            if (count > (before.TryGetValue(key, out var already) ? already : 0))
                return true;
        }

        return false;
    }
}
