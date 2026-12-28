using System.Collections.Concurrent;
using System.Collections.Immutable;
using Fuse.Graph;
using ReferenceHit = Fuse.Navigation.WorkingReferenceFinder.ReferenceHit;
using Fuse.Navigation;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Moves C# files across the in-memory solution, rewrites their namespaces, and updates every caller.
/// </summary>
/// <remarks>
/// File moves are planned from solution documents, so only compiled files are rewritten; a source with no
/// document and no file on disk is ignored. The shared namespace and caller helpers below are reused by
/// <c>AdjustNamespacesTransform</c>, so both operations apply the same pipeline in one in-memory batch.
/// </remarks>
internal static class MoveTransform
{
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
    internal static async Task<TransformStepResult> ApplyAsync(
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
        var pairs = ResolveMovePairs(solution, root, command, conflicts);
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
            var declared = DeclaredTypes(firstModel, firstRoot, cancellationToken);
            preMaps[target] = BindingNamespaces(firstModel, firstRoot, cancellationToken);
            foreach (var id in ids)
            {
                var document = working.GetDocument(id);
                if (document is null)
                    continue;
                var siblingRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
                if (siblingRoot is null)
                    continue;
                var renamed = newNamespace is null ? siblingRoot : WithRenamedNamespaces(siblingRoot, newNamespace);
                (working, var relocatedId) = Relocate(working, document, id, renamed, target, root, targetNode, ids.IndexOf(id));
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
                working = (await PreserveSiblingReferencesAsync(document, preMap, required, cancellationToken).ConfigureAwait(false)).Project.Solution;
            }
        }

        working = await UpdateCallersAsync(solution, working, relocatedIds, root, graph, scopeProjectIds, entries.Distinct().ToList(), conflicts, cancellationToken, tokenIndex, innerParallelism).ConfigureAwait(false);
        var moves = pairs.Where(p => !p.Source.Equals(p.Target)).ToList();
        var advisory = entries.Select(e => e.OldFullName).Concat(entries.Select(e => e.OldNamespace))
            .Where(s => s.Length != 0).Distinct(StringComparer.Ordinal).ToList();
        return new TransformStepResult(working, moves, [], conflicts, advisory);
    }

    /// <summary>The declared namespace of the file: the first declaration name, or empty for global scope.</summary>
    /// <param name="root">The compilation unit to read.</param>
    /// <returns>The declared namespace, or empty when the file declares none.</returns>
    internal static string DeclaredNamespace(CompilationUnitSyntax root)
    {
        ArgumentNullException.ThrowIfNull(root);
        foreach (var member in root.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax declaration)
                return declaration.Name.ToString();
        }

        return string.Empty;
    }

    /// <summary>True when code in the document namespace reaches the target namespace without a using.</summary>
    /// <param name="documentNamespace">The namespace declaring the reference, or empty for global scope.</param>
    /// <param name="targetNamespace">The namespace of the referenced type, or empty for global scope.</param>
    /// <returns>True for the same namespace, a parent prefix, or a global target.</returns>
    internal static bool IsInNamespaceScope(string documentNamespace, string targetNamespace)
    {
        ArgumentNullException.ThrowIfNull(documentNamespace);
        ArgumentNullException.ThrowIfNull(targetNamespace);
        if (targetNamespace.Length == 0)
            return true;
        return string.Equals(documentNamespace, targetNamespace, StringComparison.Ordinal)
            || documentNamespace.StartsWith(targetNamespace + ".", StringComparison.Ordinal);
    }

    /// <summary>The dotted full name of a named type: its namespace plus each nesting type name.</summary>
    /// <param name="type">The named type to spell.</param>
    /// <returns>The dotted name as code spells it, without generic arity.</returns>
    internal static string DottedFullName(INamedTypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var nesting = new Stack<string>();
        var current = type;
        while (current is not null)
        {
            nesting.Push(current.Name);
            current = current.ContainingType;
        }

        var ns = type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString();
        return ns.Length == 0 ? string.Join('.', nesting) : ns + "." + string.Join('.', nesting);
    }

    /// <summary>The compilation unit with every namespace declaration renamed, preserving file-scoped style.</summary>
    /// <param name="root">The compilation unit to rewrite.</param>
    /// <param name="newNamespace">The namespace every declaration takes, or empty to unwrap to global scope.</param>
    /// <returns>The rewritten root, or the same instance when nothing changed.</returns>
    internal static CompilationUnitSyntax WithRenamedNamespaces(CompilationUnitSyntax root, string newNamespace)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(newNamespace);
        var declarations = root.Members.OfType<BaseNamespaceDeclarationSyntax>().ToList();
        if (declarations.Count == 0)
            return newNamespace.Length == 0 || HasGlobalStatements(root) ? root : WrapInNamespace(root, newNamespace);
        if (newNamespace.Length == 0)
            return UnwrapNamespaces(root, declarations);
        var updated = root;
        foreach (var declaration in declarations)
        {
            var renamed = declaration.WithName(SyntaxFactory.ParseName(newNamespace).WithTriviaFrom(declaration.Name));
            updated = (CompilationUnitSyntax)updated.ReplaceNode(declaration, renamed);
        }

        return updated;
    }

    /// <summary>Every named type the file declares: top-level and nested, with dotted names and namespaces.</summary>
    /// <param name="model">The semantic model binding the file.</param>
    /// <param name="root">The compilation unit to scan.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>One entry per declared named type, deduplicated across partial parts.</returns>
    internal static IReadOnlyList<(INamedTypeSymbol Symbol, string FullName, string Namespace)> DeclaredTypes(
        SemanticModel model,
        CompilationUnitSyntax root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(root);
        var declared = new List<(INamedTypeSymbol Symbol, string FullName, string Namespace)>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var node in root.DescendantNodes())
        {
            if (node is not BaseTypeDeclarationSyntax && node is not DelegateDeclarationSyntax)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (model.GetDeclaredSymbol(node, cancellationToken) is not INamedTypeSymbol type || !seen.Add(type))
                continue;
            var ns = type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString();
            declared.Add((type, DottedFullName(type), ns));
        }

        return declared;
    }

    /// <summary>Each simple name bound in the file with the namespaces its symbols live in.</summary>
    /// <param name="model">The semantic model binding the file before the namespace change.</param>
    /// <param name="root">The compilation unit to scan.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>Simple names to the namespaces they resolved to, for breakage detection.</returns>
    internal static IReadOnlyDictionary<string, HashSet<string>> BindingNamespaces(
        SemanticModel model,
        CompilationUnitSyntax root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(root);
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes())
        {
            if (node is not IdentifierNameSyntax && node is not GenericNameSyntax)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Ancestors().OfType<UsingDirectiveSyntax>().Any())
                continue;
            var text = node is IdentifierNameSyntax identifier ? identifier.Identifier.ValueText : ((GenericNameSyntax)node).Identifier.ValueText;
            if (text.Length == 0)
                continue;
            var ns = BoundNamespace(model, node, cancellationToken);
            if (ns is null)
                continue;
            if (!map.TryGetValue(text, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                map[text] = set;
            }

            set.Add(ns);
        }

        return map;
    }

    /// <summary>The moved file with sibling usings added for references the namespace change broke.</summary>
    /// <param name="document">The moved file after its namespace was rewritten.</param>
    /// <param name="preMove">Simple names to the namespaces they resolved to before the move.</param>
    /// <param name="newNamespace">The namespace the file declares now.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The file with a using per broken reference, or the same document when nothing broke.</returns>
    internal static async Task<Document> PreserveSiblingReferencesAsync(
        Document document,
        IReadOnlyDictionary<string, HashSet<string>> preMove,
        string newNamespace,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(preMove);
        ArgumentNullException.ThrowIfNull(newNamespace);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var syntax = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (model is null || syntax is not CompilationUnitSyntax root)
            return document;
        var failing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var diagnostic in model.GetDiagnostics(cancellationToken: cancellationToken))
        {
            if (!string.Equals(diagnostic.Id, "CS0246", StringComparison.Ordinal)
                && !string.Equals(diagnostic.Id, "CS0103", StringComparison.Ordinal)
                && !string.Equals(diagnostic.Id, "CS0234", StringComparison.Ordinal)
                && !string.Equals(diagnostic.Id, "CS1061", StringComparison.Ordinal))
                continue;
            var text = syntax.FindToken(diagnostic.Location.SourceSpan.Start).ValueText;
            if (text.Length != 0)
                failing.Add(text);
        }

        if (failing.Count == 0)
            return document;
        var updated = root;
        foreach (var name in failing.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!preMove.TryGetValue(name, out var namespaces))
                continue;
            var qualified = IsQualifiedLeft(root, name);
            foreach (var ns in namespaces.OrderBy(n => n, StringComparer.Ordinal))
            {
                var required = qualified && ns.Contains('.') ? ns[..ns.LastIndexOf('.')] : ns;
                if (required.Length == 0
                    || string.Equals(required, newNamespace, StringComparison.Ordinal)
                    || newNamespace.StartsWith(required + ".", StringComparison.Ordinal))
                    continue;
                updated = UsingDirectiveManager.AddUsing(updated, required);
            }
        }

        return ReferenceEquals(updated, root) ? document : document.WithSyntaxRoot(updated);
    }

    /// <summary>The named type at its new dotted name in the project compiling the file, or null.</summary>
    /// <param name="solution">The solution holding the relocated file.</param>
    /// <param name="file">The current repository path of the file.</param>
    /// <param name="newFullName">The dotted name after the namespace change.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The resolved top-level type, or null when it cannot be found.</returns>
    internal static async Task<INamedTypeSymbol?> ResolveTypeAsync(
        Solution solution,
        RepoPath file,
        string newFullName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(newFullName);
        var ids = solution.GetDocumentIdsWithFilePath(file.Absolute);
        var document = ids.Length == 0 ? null : solution.GetDocument(ids[0]);
        if (document is null)
            return null;
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (model is null)
            return null;
        var direct = model.Compilation.Assembly.GetTypeByMetadataName(newFullName)
            ?? model.Compilation.GetTypeByMetadataName(newFullName);
        if (direct is not null)
            return direct;
        var dot = newFullName.LastIndexOf('.');
        var ns = dot < 0 ? string.Empty : newFullName[..dot];
        var name = dot < 0 ? newFullName : newFullName[(dot + 1)..];
        foreach (var candidate in model.Compilation.GetSymbolsWithName(name, SymbolFilter.Type, cancellationToken).OfType<INamedTypeSymbol>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate.ContainingType is not null)
                continue;
            var candidateNs = candidate.ContainingNamespace.IsGlobalNamespace ? string.Empty : candidate.ContainingNamespace.ToDisplayString();
            if (string.Equals(candidateNs, ns, StringComparison.Ordinal))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// Updates every caller of the moved types: qualified rewrites, new usings with ambiguity handling,
    /// and pruning of old usings that nothing binds to anymore.
    /// </summary>
    /// <param name="originalSolution">The solution before moves or namespace rewrites, used to find semantic callers.</param>
    /// <param name="solution">The solution with relocated files and rewritten namespaces.</param>
    /// <param name="relocatedIds">Original document ids to their relocated ids when files moved.</param>
    /// <param name="root">The repository owning the files, for conflict paths.</param>
    /// <param name="graph">The project graph used to check consumer project references.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="moved">Old and new names, source and target files, and target projects of the moved types.</param>
    /// <param name="conflicts">Collects one conflict per missing reference or ambiguity.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <param name="tokenIndex">The syntax token index that narrows the caller search, or null to scan every scoped document.</param>
    /// <param name="innerParallelism">The degree of parallelism the caller scans and updates run at, or null for one loop per logical core.</param>
    /// <returns>The solution with every caller updated.</returns>
    internal static async Task<Solution> UpdateCallersAsync(
        Solution originalSolution,
        Solution solution,
        IReadOnlyDictionary<DocumentId, DocumentId> relocatedIds,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        IReadOnlyList<(string OldFullName, string NewFullName, string OldNamespace, string NewNamespace, RepoPath SourceFile, RepoPath TargetFile, ProjectNode? TargetProject)> moved,
        List<RefactorConflict> conflicts,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null,
        Func<int>? innerParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(originalSolution);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(relocatedIds);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);
        ArgumentNullException.ThrowIfNull(moved);
        ArgumentNullException.ThrowIfNull(conflicts);
        if (moved.Count == 0)
            return solution;
        if (tokenIndex is not null)
        {
            var scopedProjects = originalSolution.Projects.Where(p => p.Language == LanguageNames.CSharp && (scopeProjectIds.Count == 0 || scopeProjectIds.Contains(p.Id)));
            await tokenIndex.EnsureIndexedAsync(originalSolution, scopedProjects, cancellationToken).ConfigureAwait(false);
        }

        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in moved)
        {
            if (!string.Equals(entry.OldFullName, entry.NewFullName, StringComparison.Ordinal))
                renames.TryAdd(entry.OldFullName, entry.NewFullName);
        }

        var oldNamespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in moved)
        {
            if (entry.OldNamespace.Length != 0)
                oldNamespaces.Add(entry.OldNamespace);
        }

        var textualByName = renames.Count > 0
            ? await TextualReferencingDocumentsByNameAsync(solution, scopeProjectIds, renames.Keys, tokenIndex, cancellationToken, innerParallelism).ConfigureAwait(false)
            : new Dictionary<string, List<DocumentId>>(StringComparer.Ordinal);

        var working = solution;
        foreach (var entry in moved)
        {
            var symbol = await ResolveTypeAsync(originalSolution, entry.SourceFile, entry.OldFullName, cancellationToken).ConfigureAwait(false);
            var byDocument = new Dictionary<DocumentId, (bool HasSemanticHit, bool HasUnqualifiedHit)>();
            if (symbol is not null)
            {
                var targets = new List<ISymbol> { symbol };
                targets.AddRange(symbol.GetMembers().OfType<IMethodSymbol>().Where(m => m.IsExtensionMethod));
                var originalByDoc = new Dictionary<DocumentId, List<ReferenceHit>>();
                foreach (var target in targets)
                {
                    var hits = await WorkingReferenceFinder.FindReferencesAsync(originalSolution, target, scopeProjectIds, tokenIndex, cancellationToken).ConfigureAwait(false);
                    foreach (var hit in hits)
                    {
                        if (!originalByDoc.TryGetValue(hit.Document.Id, out var grouped))
                        {
                            grouped = [];
                            originalByDoc[hit.Document.Id] = grouped;
                        }

                        grouped.Add(hit);
                    }
                }

                foreach (var (origId, hits) in originalByDoc)
                {
                    var origDoc = originalSolution.GetDocument(origId);
                    var origRoot = origDoc is null ? null : await origDoc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) as CompilationUnitSyntax;
                    var origModel = origDoc is null ? null : await origDoc.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                    var hasUnqualified = false;
                    if (origRoot is not null)
                    {
                        foreach (var hit in hits)
                        {
                            if (IsUnqualifiedSite(origRoot, origModel, hit.Span))
                            {
                                hasUnqualified = true;
                                break;
                            }
                        }
                    }

                    var currentId = relocatedIds.TryGetValue(origId, out var movedId) ? movedId : origId;
                    if (byDocument.TryGetValue(currentId, out var existing))
                        byDocument[currentId] = (true, existing.HasUnqualifiedHit || hasUnqualified);
                    else
                        byDocument[currentId] = (true, hasUnqualified);
                }
            }

            if (textualByName.TryGetValue(entry.OldFullName, out var textualIds))
            {
                foreach (var id in textualIds)
                {
                    if (!byDocument.ContainsKey(id))
                        byDocument[id] = (false, false);
                }
            }

            // Compute caller updates per project against a single compilation snapshot, then apply in one batch
            // so editing caller N does not invalidate the compilation for caller N+1 in the same project.
            var callers = byDocument.ToList();
            if (callers.Count == 1)
            {
                var (id, info) = callers[0];
                var (updatedRoot, callerConflicts) = await ComputeCallerUpdateAsync(working, root, graph, entry, renames, oldNamespaces, id, info.HasSemanticHit, info.HasUnqualifiedHit, cancellationToken).ConfigureAwait(false);
                conflicts.AddRange(callerConflicts);
                if (updatedRoot is not null)
                    working = working.WithDocumentSyntaxRoot(id, updatedRoot);
            }
            else if (callers.Count > 1)
            {
                var snapshot = working;
                var results = new (DocumentId Id, SyntaxNode? UpdatedRoot, List<RefactorConflict> Conflicts)[callers.Count];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, callers.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount)), CancellationToken = cancellationToken },
                    async (i, ct) =>
                    {
                        var (id, info) = callers[i];
                        var (updatedRoot, callerConflicts) = await ComputeCallerUpdateAsync(snapshot, root, graph, entry, renames, oldNamespaces, id, info.HasSemanticHit, info.HasUnqualifiedHit, ct).ConfigureAwait(false);
                        results[i] = (id, updatedRoot, callerConflicts);
                    }).ConfigureAwait(false);

                foreach (var (id, updatedRoot, callerConflicts) in results)
                {
                    conflicts.AddRange(callerConflicts);
                    if (updatedRoot is not null)
                        working = working.WithDocumentSyntaxRoot(id, updatedRoot);
                }
            }
        }

        return working;
    }

    /// <summary>The relocated solution with the document moved to its target file and project.</summary>
    /// <param name="working">The solution being transformed.</param>
    /// <param name="document">The document before relocation, for its folders.</param>
    /// <param name="id">The id of the document to relocate.</param>
    /// <param name="renamed">The rewritten syntax root to store under the target path.</param>
    /// <param name="target">The repository path the file moves to.</param>
    /// <param name="root">The repository owning the paths.</param>
    /// <param name="targetNode">The project compiling the destination, or null when unknown.</param>
    /// <param name="siblingIndex">The position of the document among its same-file siblings.</param>
    /// <returns>The updated solution and the relocated document id.</returns>
    private static (Solution Solution, DocumentId RelocatedId) Relocate(
        Solution working,
        Document document,
        DocumentId id,
        CompilationUnitSyntax renamed,
        RepoPath target,
        RepoRoot root,
        ProjectNode? targetNode,
        int siblingIndex)
    {
        var removed = working.RemoveDocument(id);
        var candidates = new List<Project>();
        if (targetNode is not null)
        {
            foreach (var candidate in removed.Projects)
            {
                if (candidate.FilePath is not null && root.PathOf(candidate.FilePath).Equals(targetNode.Path))
                    candidates.Add(candidate);
            }
        }

        var destination = candidates.Count == 0
            ? removed.GetProject(document.Project.Id) ?? document.Project
            : candidates[Math.Min(siblingIndex, candidates.Count - 1)];
        var added = destination.AddDocument(target.FileName, renamed.ToFullString(), folders: document.Folders, filePath: target.Absolute);
        return (added.Project.Solution, added.Id);
    }

    /// <summary>The planned file moves with refusals recorded and duplicates dropped.</summary>
    /// <param name="solution">The solution whose documents enumerate folder moves.</param>
    /// <param name="root">The repository that owns the sources and destinations.</param>
    /// <param name="command">The sources, destination, and namespace flag of the move.</param>
    /// <param name="conflicts">Collects one conflict per refusal.</param>
    /// <returns>The source to target file pairs in request order.</returns>
    private static List<(RepoPath Source, RepoPath Target)> ResolveMovePairs(
        Solution solution,
        RepoRoot root,
        RefactorCommand.Move command,
        List<RefactorConflict> conflicts)
    {
        var pairs = new List<(RepoPath Source, RepoPath Target)>();
        var seen = new HashSet<(RepoPath Source, RepoPath Target)>();
        var singleFile = command.Sources.Count == 1 && IsFileSource(solution, command.Sources[0]);
        var fileDestination = singleFile
            && command.Destination.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            && !Directory.Exists(command.Destination.Absolute);
        foreach (var source in command.Sources)
        {
            if (!IsUnderRoot(root, source))
            {
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.OutOfRepository,
                    source,
                    "Path '" + source.Relative + "' lies outside the repository root, so it was not moved."));
                continue;
            }

            if (IsFileSource(solution, source))
            {
                var fileTarget = fileDestination
                    ? command.Destination
                    : root.PathOf(Path.Combine(command.Destination.Absolute, source.FileName));
                if (solution.GetDocumentIdsWithFilePath(source.Absolute).Length == 0 && !File.Exists(source.Absolute))
                    continue;
                AddMovePair(solution, root, source, fileTarget, pairs, seen, conflicts);
                continue;
            }

            var documented = solution.Projects
                .SelectMany(p => p.Documents)
                .Where(d => d.FilePath is not null
                    && d.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    && (source.Matches(d.FilePath) || source.Encloses(d.FilePath)))
                .Select(d => root.PathOf(d.FilePath ?? string.Empty))
                .Distinct()
                .ToList();
            if (documented.Count == 0 && !Directory.Exists(source.Absolute))
                continue;
            foreach (var file in documented)
            {
                var relative = Path.GetRelativePath(source.Absolute, file.Absolute);
                AddMovePair(solution, root, file, root.PathOf(Path.Combine(command.Destination.Absolute, relative)), pairs, seen, conflicts);
            }
        }

        return pairs;
    }

    /// <summary>True when the source names a single file rather than a directory of files.</summary>
    /// <param name="solution">The solution whose documents disambiguate missing paths.</param>
    /// <param name="source">The move source to classify.</param>
    /// <returns>True for a <c>.cs</c> file or an existing file on disk.</returns>
    private static bool IsFileSource(Solution solution, RepoPath source)
    {
        if (File.Exists(source.Absolute))
            return true;
        if (Directory.Exists(source.Absolute))
            return false;
        if (source.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return true;
        return !solution.Projects
            .SelectMany(p => p.Documents)
            .Any(d => d.FilePath is not null && source.Encloses(d.FilePath));
    }

    /// <summary>True when the path is the root or a path under it in the root spelling.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="path">The path to test.</param>
    /// <returns>True for contained paths, which the transform may plan.</returns>
    private static bool IsUnderRoot(RepoRoot root, RepoPath path) =>
        path.Matches(root.Path) || root.Contains(path.Absolute);

    /// <summary>Adds one planned move unless the destination is outside the root or already taken.</summary>
    /// <param name="solution">The solution whose documents detect an in-memory collision.</param>
    /// <param name="root">The repository owning the destination.</param>
    /// <param name="source">The file moving.</param>
    /// <param name="target">The file moving to.</param>
    /// <param name="pairs">Collects the planned pairs.</param>
    /// <param name="seen">Deduplicates repeated pairs.</param>
    /// <param name="conflicts">Collects one conflict per refused pair.</param>
    private static void AddMovePair(
        Solution solution,
        RepoRoot root,
        RepoPath source,
        RepoPath target,
        List<(RepoPath Source, RepoPath Target)> pairs,
        HashSet<(RepoPath Source, RepoPath Target)> seen,
        List<RefactorConflict> conflicts)
    {
        if (!IsUnderRoot(root, target))
        {
            conflicts.Add(new RefactorConflict(
                RefactorConflictKind.OutOfRepository,
                target,
                "Destination '" + target.Relative + "' lies outside the repository root, so '" + source.Relative + "' was not moved there."));
            return;
        }

        if (!string.Equals(target.Absolute, source.Absolute, StringComparison.Ordinal)
            && (RenameTransform.DestinationExistsOnDisk(source, target)
                || HasDistinctDocumentAtPath(solution, source, target)))
        {
            conflicts.Add(new RefactorConflict(
                RefactorConflictKind.DestinationExists,
                target,
                "Destination '" + target.Relative + "' already exists, so '" + source.Relative + "' was not moved onto it."));
            return;
        }

        if (seen.Add((source, target)))
            pairs.Add((source, target));
    }

    /// <summary>True when <paramref name="solution"/> already holds a document at <paramref name="target"/> other than <paramref name="source"/>.</summary>
    private static bool HasDistinctDocumentAtPath(Solution solution, RepoPath source, RepoPath target)
    {
        var docs = solution.GetDocumentIdsWithFilePath(target.Absolute);
        if (docs.Length == 0)
            return false;
        if (!string.Equals(source.Absolute, target.Absolute, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var id in docs)
        {
            if (string.Equals(solution.GetDocument(id)?.FilePath, target.Absolute, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>Scans candidate C# documents in scope once in parallel for mentions of any moved old dotted type name.</summary>
    /// <param name="solution">The solution holding the candidate documents.</param>
    /// <param name="scopeProjectIds">The projects to scan, or every project when empty.</param>
    /// <param name="oldFullNames">The old dotted type names to scan for.</param>
    /// <param name="tokenIndex">The syntax token index that narrows the scan, or null to scan every scoped document.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <param name="innerParallelism">The degree of parallelism the scan runs at, or null for one loop per logical core.</param>
    private static async Task<Dictionary<string, List<DocumentId>>> TextualReferencingDocumentsByNameAsync(
        Solution solution,
        IReadOnlySet<ProjectId> scopeProjectIds,
        IEnumerable<string> oldFullNames,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken,
        Func<int>? innerParallelism = null)
    {
        var names = oldFullNames.Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var result = new Dictionary<string, List<DocumentId>>(StringComparer.Ordinal);
        if (names.Length == 0)
            return result;

        var documents = new List<Document>();
        if (tokenIndex is not null)
        {
            var simpleNames = names
                .Select(n =>
                {
                    var dot = n.LastIndexOf('.');
                    return dot >= 0 ? n[(dot + 1)..] : n;
                })
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var candidates = tokenIndex.CandidateDocumentsSnapshot(
                solution,
                simpleNames,
                [],
                scopeProjectIds.Count == 0 ? null : scopeProjectIds);
            foreach (var document in candidates)
            {
                if (document.FilePath is not null && document.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    documents.Add(document);
            }
        }
        else
        {
            foreach (var project in solution.Projects)
            {
                if (project.Language != LanguageNames.CSharp)
                    continue;
                if (scopeProjectIds.Count != 0 && !scopeProjectIds.Contains(project.Id))
                    continue;
                foreach (var document in project.Documents)
                {
                    if (document.FilePath is not null && document.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        documents.Add(document);
                }
            }
        }

        var hits = new ConcurrentBag<(string Name, DocumentId Id)>();
        await Parallel.ForEachAsync(
            documents,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount)), CancellationToken = cancellationToken },
            async (document, ct) =>
            {
                var text = (await document.GetTextAsync(ct).ConfigureAwait(false)).ToString();
                foreach (var name in names)
                {
                    if (text.Contains(name, StringComparison.Ordinal))
                        hits.Add((name, document.Id));
                }
            }).ConfigureAwait(false);

        foreach (var (name, id) in hits)
        {
            if (!result.TryGetValue(name, out var list))
            {
                list = [];
                result[name] = list;
            }

            list.Add(id);
        }

        return result;
    }

    /// <summary>Computes the updated syntax root and conflicts for one referencing document without mutating the shared solution.</summary>
    private static async Task<(SyntaxNode? UpdatedRoot, List<RefactorConflict> Conflicts)> ComputeCallerUpdateAsync(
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
            if (hasUnqualifiedHit && !IsInNamespaceScope(DeclaredNamespace(currentRoot), entry.NewNamespace))
            {
                var withUsing = UsingDirectiveManager.AddUsing(currentRoot, entry.NewNamespace);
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
            updated = await UsingDirectiveManager.RemoveUnusedUsingsAsync(updated, oldNamespaces, cancellationToken).ConfigureAwait(false);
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
    private static RefactorConflict AmbiguityConflict(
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
    private static bool HasProjectAccess(RepoGraph graph, Project caller, ProjectNode target, RepoRoot root)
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

    /// <summary>True when the reference at the span uses the type without qualification.</summary>
    /// <param name="root">The compilation unit holding the reference.</param>
    /// <param name="model">The semantic model binding the compilation unit, or null.</param>
    /// <param name="span">The source span of the reference hit.</param>
    /// <returns>False for qualified names, namespace member access, and using directives.</returns>
    private static bool IsUnqualifiedSite(CompilationUnitSyntax root, SemanticModel? model, TextSpan span)
    {
        var name = root.FindNode(span, getInnermostNodeForTie: true).AncestorsAndSelf()
            .OfType<SimpleNameSyntax>().FirstOrDefault(n => n.Span.IntersectsWith(span));
        if (name is null || name.Ancestors().OfType<UsingDirectiveSyntax>().Any())
            return false;
        if (model?.GetAliasInfo(name) is not null)
            return false;
        if (name.Parent is QualifiedNameSyntax qualified && qualified.Right == name)
            return false;
        if (name.Ancestors().OfType<QualifiedCrefSyntax>().Any())
            return false;
        if (name.Ancestors().OfType<CrefSyntax>().Any())
            return true;
        if (name.Parent is MemberAccessExpressionSyntax access && access.Name == name && access.Expression is NameSyntax expression)
        {
            var bound = model?.GetSymbolInfo(expression).Symbol;
            return bound is not INamespaceSymbol && bound is not INamedTypeSymbol;
        }

        return true;
    }

    /// <summary>The error keys the updated root reports beyond the errors the document already had.</summary>
    /// <param name="document">The document before the tentative edit, for its compilation.</param>
    /// <param name="updatedRoot">The tentative compilation unit.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>One key per new error, or an empty list when the edit is clean.</returns>
    private static async Task<IReadOnlyList<string>> IntroducedErrorKeysAsync(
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
    private static Dictionary<string, int> ErrorKeys(ImmutableArray<Diagnostic> diagnostics)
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

    /// <summary>The namespace a bound name lives in: its type, extension container, or namespace itself.</summary>
    /// <param name="model">The semantic model binding the file.</param>
    /// <param name="node">The bound name node.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The dotted namespace, or null when the name binds to nothing namespaced.</returns>
    private static string? BoundNamespace(SemanticModel model, SyntaxNode node, CancellationToken cancellationToken)
    {
        var symbol = model.GetSymbolInfo(node, cancellationToken).Symbol;
        string? ns = symbol switch
        {
            INamedTypeSymbol named => named.ContainingNamespace.IsGlobalNamespace ? null : named.ContainingNamespace.ToDisplayString(),
            IMethodSymbol method when method.IsExtensionMethod && method.ContainingType is not null
                => method.ContainingType.ContainingNamespace.IsGlobalNamespace ? null : method.ContainingType.ContainingNamespace.ToDisplayString(),
            INamespaceSymbol space => space.IsGlobalNamespace ? null : space.ToDisplayString(),
            _ => null,
        };
        return ns;
    }

    /// <summary>True when the identifier is the left part of a qualified name in the updated file.</summary>
    /// <param name="root">The compilation unit holding the identifier.</param>
    /// <param name="name">The failing identifier text.</param>
    /// <returns>True when a qualified name starts with the identifier.</returns>
    private static bool IsQualifiedLeft(CompilationUnitSyntax root, string name)
    {
        foreach (var identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!string.Equals(identifier.Identifier.ValueText, name, StringComparison.Ordinal))
                continue;
            if (identifier.Parent is QualifiedNameSyntax qualified && qualified.Left == identifier)
                return true;
        }

        return false;
    }

    /// <summary>The compilation unit wrapped in a new file-scoped namespace declaration.</summary>
    /// <param name="root">The compilation unit in global scope.</param>
    /// <param name="newNamespace">The namespace wrapping the members.</param>
    /// <returns>The root with the namespace declaration prepended.</returns>
    private static CompilationUnitSyntax WrapInNamespace(CompilationUnitSyntax root, string newNamespace)
    {
        if (root.Members.Count == 0)
            return root;
        var first = root.Members[0];
        var parsed = CSharpSyntaxTree.ParseText("namespace " + newNamespace + ";" + Environment.NewLine).GetCompilationUnitRoot();
        BaseNamespaceDeclarationSyntax? declaration = null;
        foreach (var member in parsed.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax namespaceDeclaration)
                declaration = namespaceDeclaration;
        }

        if (declaration is null)
            return root;
        declaration = declaration.WithLeadingTrivia(first.GetLeadingTrivia());
        var members = new List<MemberDeclarationSyntax> { declaration };
        if (first.WithoutLeadingTrivia() is MemberDeclarationSyntax bare)
            members.Add(bare);
        else
            members.Add(first);
        foreach (var member in root.Members.Skip(1))
            members.Add(member);
        return root.WithMembers(new SyntaxList<MemberDeclarationSyntax>(members));
    }

    /// <summary>The compilation unit with namespace declarations unwrapped to global scope.</summary>
    /// <param name="root">The compilation unit holding the declarations.</param>
    /// <param name="declarations">The namespace declarations to unwrap.</param>
    /// <returns>The root with declaration members spliced to the top level.</returns>
    private static CompilationUnitSyntax UnwrapNamespaces(CompilationUnitSyntax root, List<BaseNamespaceDeclarationSyntax> declarations)
    {
        var updated = root;
        foreach (var usingDirective in declarations.SelectMany(d => d.Usings))
        {
            var name = usingDirective.Name?.ToString();
            if (name is not null && usingDirective.Alias is null
                && !usingDirective.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                && !usingDirective.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                updated = UsingDirectiveManager.AddUsing(updated, name);
        }

        var members = new List<MemberDeclarationSyntax>();
        foreach (var member in root.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax declaration && declarations.Contains(declaration))
            {
                foreach (var inner in declaration.Members)
                    members.Add(inner);
            }
            else
            {
                members.Add(member);
            }
        }

        return updated.WithMembers(new SyntaxList<MemberDeclarationSyntax>(members));
    }

    /// <summary>True when the file holds top-level statements, which a namespace cannot wrap.</summary>
    /// <param name="root">The compilation unit to inspect.</param>
    /// <returns>True for global statements, which stay in global scope.</returns>
    private static bool HasGlobalStatements(CompilationUnitSyntax root) =>
        root.Members.OfType<GlobalStatementSyntax>().Any();
}
