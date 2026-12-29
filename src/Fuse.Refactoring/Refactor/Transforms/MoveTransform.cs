using Fuse.Graph;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Moves C# files across the in-memory solution, rewrites their namespaces, and updates every caller.
/// </summary>
/// <remarks>
/// File moves are planned from solution documents, so only compiled files are rewritten; a source with no
/// document and no file on disk is ignored. The shared namespace and caller helpers are reused by
/// <c>AdjustNamespacesTransform</c>, so both operations apply the same pipeline in one in-memory batch.
/// </remarks>
internal sealed class MoveTransform
{
    private readonly NamespaceDeclarationInspector _inspector = new();

    private readonly NamespaceRenamer _renamer;

    private readonly SiblingReferencePreserver _preserver;

    private readonly MovePairResolver _pairResolver = new();

    private readonly DocumentRelocator _relocator = new();

    private readonly MoveCallerUpdater _callerUpdater;

    internal MoveTransform()
    {
        var usingRewriter = new UsingDirectiveRewriter();
        _renamer = new NamespaceRenamer(usingRewriter);
        _preserver = new SiblingReferencePreserver(usingRewriter);
        _callerUpdater = new MoveCallerUpdater(
            new CallerReferenceScanner(new MoveTypeResolver()),
            new CallerUpdateComputer(usingRewriter, _inspector));
    }

    /// <summary>
    /// Plans the move: resolves file pairs, rewrites namespaces, relocates documents, preserves sibling
    /// references inside moved files, and updates every referencing document across the scope.
    /// </summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns the sources; paths outside it become conflicts.</param>
    /// <param name="graph">The project graph used to find target projects and check references.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search for callers.</param>
    /// <param name="command">The sources, destination, and namespace flag of the move.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <param name="tokenIndex">The syntax token index that narrows the caller search, or null to scan every scoped document.</param>
    /// <param name="innerParallelism">The degree of parallelism the caller scans and updates run at, read at every loop, or null for one loop per logical core. The engine passes its scheduler's inner parallelism here.</param>
    /// <returns>The transformed solution with file moves, no deletions, and one conflict per refusal.</returns>
    internal async Task<TransformStepResult> ApplyMoveAsync(
        Solution solution,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        RefactorCommand.Move command,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null,
        Func<int>? innerParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);
        ArgumentNullException.ThrowIfNull(command);
        var conflicts = new List<RefactorConflict>();
        var working = solution;
        var pairs = _pairResolver.ResolveMovePairs(solution, root, command, conflicts);
        var entries = new List<(string OldFullName, string NewFullName, string OldNamespace, string NewNamespace, RepoPath SourceFile, RepoPath TargetFile, ProjectNode? TargetProject)>();
        var relocatedIds = new Dictionary<DocumentId, DocumentId>();
        var preMaps = new Dictionary<RepoPath, IReadOnlyDictionary<string, HashSet<string>>>();
        var newNamespaces = new Dictionary<RepoPath, string>();
        foreach (var (source, target) in pairs)
        {
            var ids = working.GetDocumentIdsWithFilePath(source.Absolute);
            if (ids.Length == 0)
                continue;
            var targetNode = graph.ContainingProject(target);
            string? newNamespace = null;
            if (command.UpdateNamespace && targetNode is not null)
                newNamespace = NamespaceResolver.ExpectedNamespace(targetNode, target);
            var first = working.GetDocument(ids[0]);
            if (first is null)
                continue;
            var firstRoot = await first.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
            var firstModel = await first.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (firstRoot is null || firstModel is null)
                continue;
            var declared = _inspector.DeclaredTypes(firstModel, firstRoot, cancellationToken);
            preMaps[target] = _inspector.BindingNamespaces(firstModel, firstRoot, cancellationToken);
            foreach (var id in ids)
            {
                var document = working.GetDocument(id);
                if (document is null)
                    continue;
                var siblingRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
                if (siblingRoot is null)
                    continue;
                var renamed = newNamespace is null ? siblingRoot : _renamer.WithRenamedNamespaces(siblingRoot, newNamespace);
                (working, var relocatedId) = _relocator.Relocate(working, document, id, renamed, target, root, targetNode, ids.IndexOf(id));
                relocatedIds[id] = relocatedId;
            }

            if (newNamespace is null)
            {
                if (targetNode is not null)
                {
                    foreach (var (_, fullName, ns) in declared)
                        entries.Add((fullName, fullName, ns, ns, source, target, targetNode));
                }
            }
            else
            {
                newNamespaces[target] = newNamespace;
                foreach (var (_, fullName, ns) in declared)
                {
                    var newFullName = ns.Length == 0
                        ? (newNamespace.Length == 0 ? fullName : newNamespace + "." + fullName)
                        : (newNamespace.Length == 0 ? fullName[(ns.Length + 1)..] : newNamespace + fullName[ns.Length..]);
                    entries.Add((fullName, newFullName, ns, newNamespace, source, target, targetNode));
                }
            }
        }

        foreach (var (target, preMap) in preMaps)
        {
            if (!newNamespaces.TryGetValue(target, out var required))
                continue;
            foreach (var id in working.GetDocumentIdsWithFilePath(target.Absolute))
            {
                var document = working.GetDocument(id);
                if (document is null)
                    continue;
                working = (await _preserver.PreserveSiblingReferencesAsync(document, preMap, required, cancellationToken).ConfigureAwait(false)).Project.Solution;
            }
        }

        working = await _callerUpdater.UpdateCallersAsync(solution, working, relocatedIds, root, graph, scopeProjectIds, entries.Distinct().ToList(), conflicts, cancellationToken, tokenIndex, innerParallelism).ConfigureAwait(false);
        var moves = pairs.Where(p => !p.Source.Equals(p.Target)).ToList();
        var advisory = entries.Select(e => e.OldFullName).Concat(entries.Select(e => e.OldNamespace))
            .Where(s => s.Length != 0).Distinct(StringComparer.Ordinal).ToList();
        return new TransformStepResult(working, moves, [], conflicts, advisory);
    }

    /// <summary>Compatibility delegator for the instance <see cref="ApplyMoveAsync"/> entry point.</summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns the sources; paths outside it become conflicts.</param>
    /// <param name="graph">The project graph used to find target projects and check references.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search for callers.</param>
    /// <param name="command">The sources, destination, and namespace flag of the move.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <param name="tokenIndex">The syntax token index that narrows the caller search, or null to scan every scoped document.</param>
    /// <param name="innerParallelism">The degree of parallelism the caller scans and updates run at, or null for one loop per logical core.</param>
    /// <returns>The transformed solution with file moves, no deletions, and one conflict per refusal.</returns>
    internal static Task<TransformStepResult> ApplyAsync(
        Solution solution,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        RefactorCommand.Move command,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null,
        Func<int>? innerParallelism = null) =>
        new MoveTransform().ApplyMoveAsync(solution, root, graph, scopeProjectIds, command, cancellationToken, tokenIndex, innerParallelism);
}
