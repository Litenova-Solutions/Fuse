using System.Collections.Immutable;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Rewrites file namespaces that do not match their project folder layout and updates every caller.
/// </summary>
/// <remarks>
/// The scan covers named files, directories, and projects: a <c>.csproj</c> path selects every C# document
/// of that project. Files already declaring their expected namespace are skipped. The namespace rewrite
/// and caller-update pipeline is the same one <c>MoveTransform</c> uses, without moving files on disk.
/// </remarks>
internal static class AdjustNamespacesTransform
{
    /// <summary>
    /// Adjusts mismatched namespaces in place: rewrites declarations, preserves sibling references inside
    /// each adjusted file, and updates every referencing document across the scope in one batch.
    /// </summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns the paths; paths outside it become conflicts.</param>
    /// <param name="graph">The project graph used to compute expected namespaces and check references.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search for callers.</param>
    /// <param name="command">The files, directories, or projects to adjust.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The transformed solution with no file moves, no deletions, and one conflict per refusal.</returns>
    internal static async Task<TransformStepResult> ApplyAsync(
        Solution solution,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        RefactorCommand.AdjustNamespaces command,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);
        ArgumentNullException.ThrowIfNull(command);
        var conflicts = new List<RefactorConflict>();
        var working = solution;
        var inspector = new NamespaceDeclarationInspector();
        var usingRewriter = new UsingDirectiveRewriter();
        var renamer = new NamespaceRenamer(usingRewriter);
        var preserver = new SiblingReferencePreserver(usingRewriter);
        var callerUpdater = new MoveCallerUpdater(
            new CallerReferenceScanner(new MoveTypeResolver()),
            new CallerUpdateComputer(usingRewriter, inspector));
        var entries = new List<(string OldFullName, string NewFullName, string OldNamespace, string NewNamespace, RepoPath SourceFile, RepoPath TargetFile, ProjectNode? TargetProject)>();
        var preMaps = new Dictionary<RepoPath, IReadOnlyDictionary<string, HashSet<string>>>();
        var requiredNamespaces = new Dictionary<RepoPath, string>();
        foreach (var (file, ids) in ResolveTargetFiles(working, root, graph, command.Paths, conflicts))
        {
            var owners = graph.OwnersOf(file);
            var node = owners.Count != 0 ? owners[0] : graph.ContainingProject(file);
            if (node is null)
                continue;
            var expected = NamespaceResolver.ExpectedNamespace(node, file);
            var first = working.GetDocument(ids[0]);
            if (first is null)
                continue;
            var firstRoot = await first.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
            var firstModel = await first.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (firstRoot is null || firstModel is null)
                continue;
            if (DeclaresOnly(firstRoot, expected))
                continue;
            var declared = inspector.DeclaredTypes(firstModel, firstRoot, cancellationToken);
            preMaps[file] = inspector.BindingNamespaces(firstModel, firstRoot, cancellationToken);
            requiredNamespaces[file] = expected;
            foreach (var id in ids)
            {
                var document = working.GetDocument(id);
                if (document is null)
                    continue;
                var siblingRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
                if (siblingRoot is null)
                    continue;
                var renamed = renamer.WithRenamedNamespaces(siblingRoot, expected);
                if (!ReferenceEquals(renamed, siblingRoot))
                    working = working.WithDocumentSyntaxRoot(id, renamed);
            }

            foreach (var (_, fullName, ns) in declared)
            {
                var newFullName = ns.Length == 0
                    ? (expected.Length == 0 ? fullName : expected + "." + fullName)
                    : (expected.Length == 0 ? fullName[(ns.Length + 1)..] : expected + fullName[ns.Length..]);
                entries.Add((fullName, newFullName, ns, expected, file, file, node));
            }
        }

        foreach (var (file, preMap) in preMaps)
        {
            if (!requiredNamespaces.TryGetValue(file, out var required))
                continue;
            foreach (var id in working.GetDocumentIdsWithFilePath(file.Absolute))
            {
                var document = working.GetDocument(id);
                if (document is null)
                    continue;
                working = (await preserver.PreserveSiblingReferencesAsync(document, preMap, required, cancellationToken).ConfigureAwait(false)).Project.Solution;
            }
        }

        working = await callerUpdater.UpdateCallersAsync(
            solution,
            working,
            new Dictionary<DocumentId, DocumentId>(),
            root,
            graph,
            scopeProjectIds,
            entries.Distinct().ToList(),
            conflicts,
            cancellationToken,
            tokenIndex).ConfigureAwait(false);
        var advisory = entries.Select(e => e.OldFullName).Concat(entries.Select(e => e.OldNamespace))
            .Where(s => s.Length != 0).Distinct(StringComparer.Ordinal).ToList();
        return new TransformStepResult(working, [], [], conflicts, advisory);
    }

    /// <summary>True when every namespace declaration of the file already names the expected namespace.</summary>
    /// <param name="root">The compilation unit to inspect.</param>
    /// <param name="expected">The namespace the file should declare.</param>
    /// <returns>True when nothing needs rewriting, including global scope matching empty.</returns>
    private static bool DeclaresOnly(CompilationUnitSyntax root, string expected)
    {
        var declarations = root.Members.OfType<BaseNamespaceDeclarationSyntax>().ToList();
        if (declarations.Count == 0)
            return expected.Length == 0;
        foreach (var declaration in declarations)
        {
            if (!string.Equals(declaration.Name.ToString(), expected, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>The C# files addressed by the adjust paths, grouped by file with their document ids.</summary>
    /// <param name="solution">The solution whose documents resolve the paths.</param>
    /// <param name="root">The repository that owns the paths.</param>
    /// <param name="graph">The project graph used to expand project paths.</param>
    /// <param name="paths">The named files, directories, or projects.</param>
    /// <param name="conflicts">Collects one conflict per path outside the repository root.</param>
    /// <returns>One entry per addressed file that the solution compiles.</returns>
    private static List<(RepoPath File, ImmutableArray<DocumentId> Ids)> ResolveTargetFiles(
        Solution solution,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> paths,
        List<RefactorConflict> conflicts)
    {
        var files = new List<(RepoPath File, ImmutableArray<DocumentId> Ids)>();
        var seen = new HashSet<RepoPath>();
        foreach (var path in paths)
        {
            if (!path.Matches(root.Path) && !root.Contains(path.Absolute))
            {
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.OutOfRepository,
                    path,
                    "Path '" + path.Relative + "' lies outside the repository root, so its namespace was left unchanged."));
                continue;
            }

            if (path.Absolute.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var node = graph.Find(path);
                if (node is null)
                    node = graph.ContainingProject(path);
                if (node is not null)
                {
                    foreach (var project in solution.Projects)
                    {
                        if (project.FilePath is null || !root.PathOf(project.FilePath).Equals(node.Path))
                            continue;
                        foreach (var document in project.Documents)
                        {
                            if (document.FilePath is null || !document.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var file = root.PathOf(document.FilePath);
                            if (seen.Add(file))
                                files.Add((file, solution.GetDocumentIdsWithFilePath(document.FilePath)));
                        }
                    }
                }

                continue;
            }

            if (path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var ids = solution.GetDocumentIdsWithFilePath(path.Absolute);
                if (ids.Length != 0 && seen.Add(root.PathOf(path.Absolute)))
                    files.Add((root.PathOf(path.Absolute), ids));
                continue;
            }

            foreach (var project in solution.Projects)
            {
                if (project.Language != LanguageNames.CSharp)
                    continue;
                foreach (var document in project.Documents)
                {
                    if (document.FilePath is null || !document.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!path.Matches(document.FilePath) && !path.Encloses(document.FilePath))
                        continue;
                    var file = root.PathOf(document.FilePath);
                    if (seen.Add(file))
                        files.Add((file, solution.GetDocumentIdsWithFilePath(document.FilePath)));
                }
            }
        }

        return files;
    }
}
