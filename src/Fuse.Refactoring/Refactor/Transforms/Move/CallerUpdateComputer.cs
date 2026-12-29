using System.Collections.Immutable;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>Computes the updated syntax root and conflicts for one referencing document of a moved type.</summary>
internal sealed class CallerUpdateComputer
{
    private readonly UsingDirectiveRewriter _usingRewriter;

    private readonly NamespaceDeclarationInspector _inspector;

    internal CallerUpdateComputer(UsingDirectiveRewriter usingRewriter, NamespaceDeclarationInspector inspector)
    {
        ArgumentNullException.ThrowIfNull(usingRewriter);
        ArgumentNullException.ThrowIfNull(inspector);
        _usingRewriter = usingRewriter;
        _inspector = inspector;
    }

    /// <summary>Computes the updated syntax root and conflicts for one referencing document without mutating the shared solution.</summary>
    internal async Task<(SyntaxNode? UpdatedRoot, List<RefactorConflict> Conflicts)> ComputeCallerUpdateAsync(
        Solution working,
        RepoRoot root,
        RepoGraph graph,
        (string OldFullName, string NewFullName, string OldNamespace, string NewNamespace, RepoPath SourceFile, RepoPath TargetFile, ProjectNode? TargetProject) entry,
        IReadOnlyDictionary<string, string> renames,
        IReadOnlySet<string> oldNamespaces,
        DocumentId id,
        bool hasSemanticHit,
        bool hasUnqualifiedHit,
        CancellationToken cancellationToken)
    {
        var conflicts = new List<RefactorConflict>();
        var document = working.GetDocument(id);
        if (document is null || document.FilePath is null)
            return (null, conflicts);
        var docRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
        if (docRoot is null)
            return (null, conflicts);
        var isIdentity = string.Equals(entry.OldFullName, entry.NewFullName, StringComparison.Ordinal);
        if (!isIdentity)
        {
            var preview = new NamespaceReferenceRewriter(renames);
            preview.Rewrite(docRoot);
            if (!preview.Changed && !hasSemanticHit)
                return (null, conflicts);
            if (entry.TargetProject is not null && (hasSemanticHit || preview.Changed) && !HasProjectAccess(graph, document.Project, entry.TargetProject, root))
            {
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.MissingProjectReference,
                    root.PathOf(document.FilePath),
                    "File '" + root.PathOf(document.FilePath).Relative + "' uses '" + entry.OldFullName
                        + "' from project '" + entry.TargetProject.Name + "', but project '" + document.Project.Name
                        + "' has no ProjectReference to '" + entry.TargetProject.Name
                        + "'. Add a ProjectReference from '" + document.Project.Name + "' to '" + entry.TargetProject.Name + "' so the moved type resolves."));
                return (null, conflicts);
            }

            var currentRoot = docRoot;
            if (hasUnqualifiedHit && !_inspector.IsInNamespaceScope(_inspector.DeclaredNamespace(currentRoot), entry.NewNamespace))
            {
                var withUsing = _usingRewriter.AddUsing(currentRoot, entry.NewNamespace);
                if (!ReferenceEquals(withUsing, currentRoot))
                {
                    var introduced = await IntroducedErrorKeysAsync(document, withUsing, cancellationToken).ConfigureAwait(false);
                    if (introduced.Count == 0)
                        currentRoot = withUsing;
                    else
                        conflicts.Add(AmbiguityConflict(root, document, entry));
                }
            }

            var final = new NamespaceReferenceRewriter(renames);
            var rewritten = final.Rewrite(currentRoot);
            var updated = ReferenceEquals(rewritten, docRoot) ? document : document.WithSyntaxRoot(rewritten);
            updated = await _usingRewriter.RemoveUnusedUsingsAsync(updated, oldNamespaces, cancellationToken).ConfigureAwait(false);
            if (ReferenceEquals(updated, document))
                return (null, conflicts);
            var finalRoot = await updated.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            return (finalRoot, conflicts);
        }

        if (hasSemanticHit && entry.TargetProject is not null && !HasProjectAccess(graph, document.Project, entry.TargetProject, root))
        {
            conflicts.Add(new RefactorConflict(
                RefactorConflictKind.MissingProjectReference,
                root.PathOf(document.FilePath),
                "File '" + root.PathOf(document.FilePath).Relative + "' uses '" + entry.OldFullName
                    + "' from project '" + entry.TargetProject.Name + "', but project '" + document.Project.Name
                    + "' has no ProjectReference to '" + entry.TargetProject.Name
                    + "'. Add a ProjectReference from '" + document.Project.Name + "' to '" + entry.TargetProject.Name + "' so the moved type resolves."));
        }

        return (null, conflicts);
    }

    /// <summary>One ambiguity conflict for a caller the new using would break.</summary>
    /// <param name="root">The repository owning the file.</param>
    /// <param name="document">The referencing document left with the new using.</param>
    /// <param name="entry">Old and new names of the moved type.</param>
    /// <returns>The conflict naming the using and the file to fix by hand.</returns>
    private RefactorConflict AmbiguityConflict(
        RepoRoot root,
        Document document,
        (string OldFullName, string NewFullName, string OldNamespace, string NewNamespace, RepoPath SourceFile, RepoPath TargetFile, ProjectNode? TargetProject) entry) =>
        new(
            RefactorConflictKind.AmbiguousUsing,
            root.PathOf(document.FilePath ?? string.Empty),
            "Adding 'using " + entry.NewNamespace + ";' to '" + (document.FilePath is null ? entry.TargetFile.Relative : root.PathOf(document.FilePath).Relative)
                + "' introduces an ambiguous reference. Qualify the ambiguous references with their namespace or add the using for the intended namespace explicitly.");

    /// <summary>True when the referencing project reaches the target project for the moved type.</summary>
    /// <param name="graph">The project graph holding direct project references.</param>
    /// <param name="caller">The Roslyn project holding the referencing document.</param>
    /// <param name="target">The project node compiling the moved file now.</param>
    /// <param name="root">The repository owning the project paths.</param>
    /// <returns>True for the target project itself, a direct reference, or an unknown project.</returns>
    private bool HasProjectAccess(RepoGraph graph, Project caller, ProjectNode target, RepoRoot root)
    {
        if (caller.FilePath is null)
            return true;
        var consumer = graph.Find(root.PathOf(caller.FilePath));
        if (consumer is null)
            return true;
        if (consumer.Path.Equals(target.Path))
            return true;
        if (consumer.References.Contains(target.Path))
            return true;
        foreach (var dependent in graph.DependentsOf(target))
        {
            if (dependent.Path.Equals(consumer.Path))
                return true;
        }

        return false;
    }

    /// <summary>The error keys the updated root reports beyond the errors the document already had.</summary>
    /// <param name="document">The document before the tentative edit, for its compilation.</param>
    /// <param name="updatedRoot">The tentative compilation unit.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>One key per new error, or an empty list when the edit is clean.</returns>
    private async Task<IReadOnlyList<string>> IntroducedErrorKeysAsync(
        Document document,
        CompilationUnitSyntax updatedRoot,
        CancellationToken cancellationToken)
    {
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (model is null)
            return [];
        var baseline = ErrorKeys(model.GetDiagnostics(cancellationToken: cancellationToken));
        var updatedTree = model.SyntaxTree.WithRootAndOptions(updatedRoot, model.SyntaxTree.Options);
        var updated = model.Compilation.ReplaceSyntaxTree(model.SyntaxTree, updatedTree);
        var introduced = new List<string>();
        foreach (var (key, count) in ErrorKeys(updated.GetSemanticModel(updatedTree).GetDiagnostics(cancellationToken: cancellationToken)))
        {
            if (count > (baseline.TryGetValue(key, out var before) ? before : 0))
                introduced.Add(key);
        }

        return introduced;
    }

    /// <summary>The error counts of one syntax tree's diagnostics, keyed by diagnostic id and message.</summary>
    private Dictionary<string, int> ErrorKeys(ImmutableArray<Diagnostic> diagnostics)
    {
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity != DiagnosticSeverity.Error)
                continue;
            var key = diagnostic.Id + "|" + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            keys[key] = keys.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        return keys;
    }
}
