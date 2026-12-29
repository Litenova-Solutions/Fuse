using System.Collections.Concurrent;
using Fuse.Graph;
using ReferenceHit = Fuse.Navigation.WorkingReferenceFinder.ReferenceHit;
using Fuse.Navigation;
using Fuse.Paths;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Refactor.Transforms;

/// <summary>Finds the documents referencing moved types, semantically and by textual mention of the old dotted name.</summary>
internal sealed class CallerReferenceScanner
{
    private readonly MoveTypeResolver _typeResolver;

    internal CallerReferenceScanner(MoveTypeResolver typeResolver)
    {
        ArgumentNullException.ThrowIfNull(typeResolver);
        _typeResolver = typeResolver;
    }

    /// <summary>The documents that reference one moved type, with semantic and unqualified hit flags per document.</summary>
    /// <param name="originalSolution">The solution before moves, used to find semantic callers.</param>
    /// <param name="relocatedIds">Original document ids to their relocated ids when files moved.</param>
    /// <param name="entry">Old and new names, source and target files, and target projects of the moved type.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="textualByName">Documents mentioning the old dotted name textually, by name.</param>
    /// <param name="tokenIndex">The syntax token index narrowing the caller search, or null to scan every scoped document.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>Current document ids mapped to their semantic-hit and unqualified-hit flags.</returns>
    internal async Task<Dictionary<DocumentId, (bool HasSemanticHit, bool HasUnqualifiedHit)>> CollectCallerDocumentsAsync(
        Solution originalSolution,
        IReadOnlyDictionary<DocumentId, DocumentId> relocatedIds,
        (string OldFullName, string NewFullName, string OldNamespace, string NewNamespace, RepoPath SourceFile, RepoPath TargetFile, ProjectNode? TargetProject) entry,
        IReadOnlySet<ProjectId> scopeProjectIds,
        IReadOnlyDictionary<string, List<DocumentId>> textualByName,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(originalSolution);
        ArgumentNullException.ThrowIfNull(relocatedIds);
        ArgumentNullException.ThrowIfNull(textualByName);
        var byDocument = new Dictionary<DocumentId, (bool HasSemanticHit, bool HasUnqualifiedHit)>();
        var symbol = await _typeResolver.ResolveTypeAsync(originalSolution, entry.SourceFile, entry.OldFullName, cancellationToken).ConfigureAwait(false);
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

        return byDocument;
    }

    /// <summary>Scans candidate C# documents in scope once in parallel for mentions of any moved old dotted type name.</summary>
    /// <param name="solution">The solution holding the candidate documents.</param>
    /// <param name="scopeProjectIds">The projects to scan, or every project when empty.</param>
    /// <param name="oldFullNames">The old dotted type names to scan for.</param>
    /// <param name="tokenIndex">The syntax token index that narrows the scan, or null to scan every scoped document.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <param name="innerParallelism">The degree of parallelism the scan runs at, or null for one loop per logical core.</param>
    internal async Task<Dictionary<string, List<DocumentId>>> TextualReferencingDocumentsByNameAsync(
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

    /// <summary>True when the reference at the span uses the type without qualification.</summary>
    /// <param name="root">The compilation unit holding the reference.</param>
    /// <param name="model">The semantic model binding the compilation unit, or null.</param>
    /// <param name="span">The source span of the reference hit.</param>
    /// <returns>False for qualified names, namespace member access, and using directives.</returns>
    private bool IsUnqualifiedSite(CompilationUnitSyntax root, SemanticModel? model, TextSpan span)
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
}
