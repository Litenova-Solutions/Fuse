using Fuse.Check.Enrichment;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Adds the unambiguous missing usings and removes the unused usings of the targeted C# documents.
/// </summary>
internal static class FixUsingsTransform
{
    private const string MissingTypeId = "CS0246";

    private const string MissingNameId = "CS0103";

    /// <summary>
    /// Fixes the usings of the targeted files: one using per missing type that resolves to a single namespace,
    /// and removal of the verified-unused usings.
    /// </summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns <paramref name="targetPaths"/>; paths outside it become conflicts.</param>
    /// <param name="targetPaths">C# files or directories to fix, as canonical repository paths.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The transformed solution with no file moves, no deletions, and one conflict per ambiguity.</returns>
    /// <remarks>
    /// Missing types come from the document's <c>CS0246</c> and <c>CS0103</c> errors through
    /// <c>UsingSuggestionLookup</c>: one candidate namespace is inserted through
    /// <c>UsingDirectiveManager</c> after a recompile proves it introduces no error, while two or more
    /// candidates become an ambiguous-using conflict that names every candidate. Unused usings are pruned
    /// afterwards with <c>UsingDirectiveManager</c>, which keeps global usings, referenced aliases, and
    /// preprocessor branches. Every edit in this step is gated by a recompile; the planner verifies the
    /// combined result across the modified files.
    /// </remarks>
    internal static async Task<TransformStepResult> ApplyAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targetPaths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(targetPaths);
        var conflicts = new List<RefactorConflict>();
        var working = solution;
        var documents = ResolveDocuments(working, root, targetPaths, conflicts);
        foreach (var id in documents)
            working = await AddMissingUsingsAsync(working, root, id, conflicts, cancellationToken).ConfigureAwait(false);
        foreach (var id in documents)
        {
            var document = working.GetDocument(id);
            if (document is null)
                continue;
            var pruned = await UsingDirectiveManager.RemoveUnusedUsingsAsync(document, null, cancellationToken).ConfigureAwait(false);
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

    /// <summary>The solution with the unambiguous missing usings of one document added.</summary>
    /// <param name="working">The solution being transformed.</param>
    /// <param name="root">The repository that owns the document, for conflict paths.</param>
    /// <param name="id">The document to fix.</param>
    /// <param name="conflicts">Collects one conflict per ambiguous type or rejected using.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static async Task<Solution> AddMissingUsingsAsync(Solution working, RepoRoot root, DocumentId id, List<RefactorConflict> conflicts, CancellationToken cancellationToken)
    {
        var document = working.GetDocument(id);
        if (document is null || document.FilePath is null)
            return working;
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var rootNode = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (model is null || rootNode is not CompilationUnitSyntax compilationUnit)
            return working;
        var path = root.PathOf(document.FilePath);
        var wanted = WantedNamespaces(working, model, rootNode, conflicts, path, cancellationToken);
        if (wanted.Count == 0)
            return working;
        var currentRoot = compilationUnit;
        var currentTree = model.SyntaxTree;
        var currentCompilation = model.Compilation;
        foreach (var name in wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var updated = UsingDirectiveManager.AddUsing(currentRoot, name);
            if (ReferenceEquals(updated, currentRoot))
                continue;
            if (await IsGloballyImportedAsync(currentCompilation, name, cancellationToken).ConfigureAwait(false))
                continue;
            var updatedTree = currentTree.WithRootAndOptions(updated, currentTree.Options);
            var updatedCompilation = currentCompilation.ReplaceSyntaxTree(currentTree, updatedTree);
            var introduced = IntroducedErrors(currentCompilation, currentTree, updatedCompilation, updatedTree, cancellationToken);
            if (introduced.Count != 0)
            {
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.AmbiguousUsing,
                    path,
                    "Adding 'using " + name + ";' introduces " + string.Join(", ", introduced) + ", so it was left out. Add the using for the intended namespace explicitly."));
                continue;
            }

            currentRoot = updated;
            currentTree = updatedTree;
            currentCompilation = updatedCompilation;
        }

        return ReferenceEquals(currentRoot, compilationUnit) ? working : working.WithDocumentSyntaxRoot(id, currentRoot);
    }

    /// <summary>The namespaces to add to the document, in first-seen order, with conflicts for ambiguous types.</summary>
    /// <param name="solution">The solution that holds the other projects to search.</param>
    /// <param name="model">The semantic model of the document.</param>
    /// <param name="rootNode">The syntax root of the document.</param>
    /// <param name="conflicts">Collects one conflict per type with two or more candidate namespaces.</param>
    /// <param name="path">Canonical repository path of the document, for conflicts.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static List<string> WantedNamespaces(Solution solution, SemanticModel model, SyntaxNode rootNode, List<RefactorConflict> conflicts, RepoPath path, CancellationToken cancellationToken)
    {
        var wanted = new List<string>();
        var wantedSet = new HashSet<string>(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var compilation = model.Compilation;
        foreach (var diagnostic in model.Compilation.GetDiagnostics(cancellationToken))
        {
            if (!IsMissingType(diagnostic) || diagnostic.Location.SourceTree != model.SyntaxTree)
                continue;
            var token = FindToken(rootNode, diagnostic.Location.SourceSpan.Start);
            var within = EnclosingSymbol(model, token, compilation, cancellationToken);
            var namespaces = UsingSuggestionLookup.MissingTypeUsings(diagnostic, model, compilation, within, token, solution, cancellationToken)
                .Select(ParseNamespace)
                .Where(name => name.Length != 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (namespaces.Count == 0)
                continue;
            if (namespaces.Count == 1)
            {
                if (wantedSet.Add(namespaces[0]))
                    wanted.Add(namespaces[0]);
                continue;
            }

            var key = token.ValueText + "|" + string.Join(",", namespaces);
            if (!reported.Add(key))
                continue;
            conflicts.Add(new RefactorConflict(
                RefactorConflictKind.AmbiguousUsing,
                path,
                "Type '" + token.ValueText + "' matches more than one namespace: " + string.Join(", ", namespaces) + ". Add the using for the intended namespace explicitly."));
        }

        return wanted;
    }

    /// <summary>True when the diagnostic is a missing type or name error that a using can fix.</summary>
    /// <param name="diagnostic">The compilation diagnostic to classify.</param>
    private static bool IsMissingType(Diagnostic diagnostic) =>
        diagnostic.Severity == DiagnosticSeverity.Error
        && (string.Equals(diagnostic.Id, MissingTypeId, StringComparison.Ordinal)
            || string.Equals(diagnostic.Id, MissingNameId, StringComparison.Ordinal));

    /// <summary>The namespace a <c>UsingSuggestionLookup</c> directive names, or empty when malformed.</summary>
    /// <param name="directive">A <c>using Namespace;</c> directive string.</param>
    private static string ParseNamespace(string directive)
    {
        const string Prefix = "using ";
        if (!directive.StartsWith(Prefix, StringComparison.Ordinal) || !directive.EndsWith(';'))
            return string.Empty;
        return directive.Substring(Prefix.Length, directive.Length - Prefix.Length - 1).Trim();
    }

    /// <summary>True when another file of the compilation already imports the namespace globally.</summary>
    /// <param name="compilation">The compilation that binds the file.</param>
    /// <param name="name">Dotted namespace to look for.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static async Task<bool> IsGloballyImportedAsync(Compilation compilation, string name, CancellationToken cancellationToken)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var unit = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
            if (unit is null)
                continue;
            foreach (var directive in unit.Usings)
            {
                if (directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)
                    && directive.Alias is null
                    && string.Equals(directive.Name?.ToString(), name, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    /// <summary>The error keys the updated tree reports beyond the errors the original tree reported.</summary>
    /// <param name="before">The compilation before the tentative edit.</param>
    /// <param name="beforeTree">The syntax tree before the tentative edit.</param>
    /// <param name="after">The compilation after the tentative edit.</param>
    /// <param name="afterTree">The syntax tree after the tentative edit.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static List<string> IntroducedErrors(Compilation before, SyntaxTree beforeTree, Compilation after, SyntaxTree afterTree, CancellationToken cancellationToken)
    {
        var baseline = ErrorCounts(before.GetDiagnostics(cancellationToken), beforeTree);
        var introduced = new List<string>();
        foreach (var (key, count) in ErrorCounts(after.GetDiagnostics(cancellationToken), afterTree))
        {
            if (count > (baseline.TryGetValue(key, out var already) ? already : 0))
                introduced.Add(key);
        }

        return introduced;
    }

    /// <summary>The error counts of <paramref name="tree"/>, keyed by diagnostic id and message.</summary>
    /// <param name="diagnostics">The compilation diagnostics to count.</param>
    /// <param name="tree">The syntax tree whose errors to count.</param>
    private static Dictionary<string, int> ErrorCounts(IReadOnlyList<Diagnostic> diagnostics, SyntaxTree tree)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity != DiagnosticSeverity.Error || diagnostic.Location.SourceTree != tree)
                continue;
            var key = diagnostic.Id + " " + diagnostic.GetMessage();
            counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        return counts;
    }

    /// <summary>The token at the diagnostic position, clamped inside the file.</summary>
    /// <param name="rootNode">The syntax root to search.</param>
    /// <param name="position">The diagnostic offset.</param>
    private static SyntaxToken FindToken(SyntaxNode rootNode, int position)
    {
        var start = rootNode.FullSpan.Start;
        return rootNode.FindToken(Math.Clamp(position, start, Math.Max(start, rootNode.FullSpan.End - 1)));
    }

    /// <summary>The type that declares the token, or the assembly when the token is in no type.</summary>
    /// <param name="model">The semantic model of the document.</param>
    /// <param name="token">The token of the missing type.</param>
    /// <param name="compilation">The compilation that binds the document.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static ISymbol EnclosingSymbol(SemanticModel model, SyntaxToken token, Compilation compilation, CancellationToken cancellationToken)
    {
        var declaration = token.Parent?.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
        if (declaration is not null && model.GetDeclaredSymbol(declaration, cancellationToken) is { } symbol)
            return symbol;
        return compilation.Assembly;
    }
}
