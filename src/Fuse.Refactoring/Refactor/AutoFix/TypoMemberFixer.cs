using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.AutoFix;

/// <summary>
/// Rewrites a missing member identifier when exactly one accessible member of the receiver type is a
/// Levenshtein-distance-1 or case-only match for the written name, verified by a recompile of the tree.
/// </summary>
internal static class TypoMemberFixer
{
    private const string MissingInstanceMemberId = "CS1061";

    private const string MissingStaticMemberId = "CS0117";

    /// <summary>
    /// Rewrites every unambiguous distance-1 or case-only member typo of the targeted documents.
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
        var documents = AutoFixPlanner.ResolveDocuments(working, root, targetPaths, conflicts, "members");
        foreach (var id in documents)
            working = await RewriteTyposAsync(working, id, cancellationToken).ConfigureAwait(false);
        return new TransformStepResult(working, [], [], conflicts, []);
    }

    /// <summary>The solution with every verified member typo of one document rewritten.</summary>
    /// <param name="working">The solution being transformed.</param>
    /// <param name="id">The document to fix.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static async Task<Solution> RewriteTyposAsync(Solution working, DocumentId id, CancellationToken cancellationToken)
    {
        var document = working.GetDocument(id);
        if (document is null || document.FilePath is null)
            return working;
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var rootNode = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (model is null || rootNode is not CompilationUnitSyntax compilationUnit)
            return working;
        var currentRoot = compilationUnit;
        var currentTree = model.SyntaxTree;
        var currentCompilation = model.Compilation;
        // Diagnostics are fetched once per compilation state and batched: every missing member of that state is
        // rewritten as one verified batch, and the verification's diagnostics carry into the next state.
        IReadOnlyList<Diagnostic>? carried = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentModel = currentCompilation.GetSemanticModel(currentTree);
            var diagnostics = carried ?? currentModel.GetDiagnostics(cancellationToken: cancellationToken);
            carried = null;
            var baseline = ErrorCounts(diagnostics);
            var missing = diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error && IsMissingMember(d))
                .OrderBy(d => d.Location.SourceSpan.Start)
                .ToList();
            if (missing.Count == 0)
                break;
            if (ApplyBatch(currentRoot, currentModel, missing, cancellationToken) is { } batchRoot
                && !ReferenceEquals(batchRoot, currentRoot))
            {
                var batchTree = currentTree.WithRootAndOptions(batchRoot, currentTree.Options);
                var batchCompilation = currentCompilation.ReplaceSyntaxTree(currentTree, batchTree);
                var batchDiagnostics = batchCompilation.GetSemanticModel(batchTree).GetDiagnostics(cancellationToken: cancellationToken);
                if (IsVerifiedReduction(baseline, batchDiagnostics))
                {
                    currentTree = batchTree;
                    currentRoot = batchRoot;
                    currentCompilation = batchCompilation;
                    carried = batchDiagnostics;
                    continue;
                }
            }

            var progressed = false;
            foreach (var diagnostic in missing)
            {
                var candidate = RewriteCandidate(currentRoot, currentModel, diagnostic, cancellationToken);
                if (candidate is null)
                    continue;
                var updatedTree = currentTree.WithRootAndOptions(candidate, currentTree.Options);
                var updatedCompilation = currentCompilation.ReplaceSyntaxTree(currentTree, updatedTree);
                var afterDiagnostics = updatedCompilation.GetSemanticModel(updatedTree).GetDiagnostics(cancellationToken: cancellationToken);
                if (!IsVerifiedReduction(baseline, afterDiagnostics))
                    continue;
                currentTree = updatedTree;
                currentRoot = (CompilationUnitSyntax)updatedTree.GetRoot(cancellationToken);
                currentCompilation = updatedCompilation;
                carried = afterDiagnostics;
                progressed = true;
                break;
            }

            if (!progressed)
                break;
        }

        return ReferenceEquals(currentRoot, compilationUnit) ? working : working.WithDocumentSyntaxRoot(id, currentRoot);
    }

    /// <summary>Applies every unambiguous rewrite of one diagnostics snapshot as one root, right to left so the spans of the rewrites still ahead stay valid, or null when no rewrite applies.</summary>
    /// <param name="root">The compilation unit holding the typos, which every candidate is resolved against.</param>
    /// <param name="model">The semantic model of the unit.</param>
    /// <param name="missing">The missing-member diagnostics of the snapshot, in document order.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static CompilationUnitSyntax? ApplyBatch(CompilationUnitSyntax root, SemanticModel model, IReadOnlyList<Diagnostic> missing, CancellationToken cancellationToken)
    {
        var current = root;
        foreach (var diagnostic in missing.OrderByDescending(d => d.Location.SourceSpan.Start))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryGetReplacement(root, model, diagnostic, cancellationToken) is not { } replacement)
                continue;
            var token = FindToken(current, replacement.NameToken.Span.Start);
            if (token.Parent is null || !string.Equals(token.ValueText, replacement.NameToken.ValueText, StringComparison.Ordinal))
                continue;
            current = ApplyReplacement(current, token, replacement.Replacement);
        }

        return ReferenceEquals(current, root) ? null : current;
    }

    /// <summary>The compilation unit with one diagnostic's identifier rewritten, or null when no single candidate matches.</summary>
    /// <param name="root">The compilation unit holding the typo.</param>
    /// <param name="model">The semantic model of the unit.</param>
    /// <param name="diagnostic">The missing-member diagnostic to fix.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static CompilationUnitSyntax? RewriteCandidate(CompilationUnitSyntax root, SemanticModel model, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (TryGetReplacement(root, model, diagnostic, cancellationToken) is not { } replacement)
            return null;
        return ApplyReplacement(root, replacement.NameToken, replacement.Replacement);
    }

    /// <summary>The name token and its one high-confidence replacement for one diagnostic, or null when no single candidate matches.</summary>
    /// <param name="root">The compilation unit holding the typo.</param>
    /// <param name="model">The semantic model of the unit.</param>
    /// <param name="diagnostic">The missing-member diagnostic to fix.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static (SyntaxToken NameToken, string Replacement)? TryGetReplacement(CompilationUnitSyntax root, SemanticModel model, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var resolved = ResolveReceiver(model, root, diagnostic, cancellationToken);
        if (resolved is null)
            return null;
        var (targetType, missingName, nameToken, spanStart) = resolved.Value;
        var compilation = model.Compilation;
        var within = EnclosingSymbol(model, nameToken, compilation, cancellationToken);
        var isStaticLookup = string.Equals(diagnostic.Id, MissingStaticMemberId, StringComparison.Ordinal);
        IEnumerable<ISymbol> members = isStaticLookup
            ? model.LookupStaticMembers(spanStart, targetType, null)
            : model.LookupSymbols(spanStart, UnwrapNullable(targetType), null, includeReducedExtensionMethods: true)
                .Where(m => !m.IsStatic || m is IMethodSymbol { IsExtensionMethod: true });
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (!IsSuggestibleMember(member, compilation, within))
                continue;
            if (IsHighConfidenceMatch(missingName, member.Name))
                names.Add(member.Name);
        }

        if (names.Count != 1)
            return null;
        return (nameToken, names.Single());
    }

    /// <summary>The compilation unit with <paramref name="nameToken"/> replaced by <paramref name="replacement"/>, escaped when it is a keyword.</summary>
    /// <param name="root">The compilation unit holding the token.</param>
    /// <param name="nameToken">The written identifier token.</param>
    /// <param name="replacement">The existing member name to write.</param>
    private static CompilationUnitSyntax ApplyReplacement(CompilationUnitSyntax root, SyntaxToken nameToken, string replacement)
    {
        var escaped = SyntaxFacts.GetKeywordKind(replacement) != SyntaxKind.None ? "@" + replacement : replacement;
        var newToken = SyntaxFactory.Identifier(nameToken.LeadingTrivia, escaped, nameToken.TrailingTrivia);
        return (CompilationUnitSyntax)root.ReplaceToken(nameToken, newToken);
    }

    /// <summary>The receiver type, written member name, and name token of one missing-member diagnostic, or null.</summary>
    /// <param name="model">The semantic model of the document.</param>
    /// <param name="root">The compilation unit holding the diagnostic.</param>
    /// <param name="diagnostic">The missing-member diagnostic to resolve.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static (ITypeSymbol TargetType, string MissingName, SyntaxToken NameToken, int SpanStart)? ResolveReceiver(
        SemanticModel model,
        CompilationUnitSyntax root,
        Diagnostic diagnostic,
        CancellationToken cancellationToken)
    {
        var span = diagnostic.Location.SourceSpan;
        var token = FindToken(root, span.Start);
        for (SyntaxNode? node = token.Parent; node is not null; node = node.Parent)
        {
            switch (node)
            {
                case MemberAccessExpressionSyntax access when access.Span.IntersectsWith(span):
                    {
                        var exprType = model.GetTypeInfo(access.Expression, cancellationToken).Type;
                        var exprSymbol = model.GetSymbolInfo(access.Expression, cancellationToken).Symbol as ITypeSymbol;
                        var target = string.Equals(diagnostic.Id, MissingStaticMemberId, StringComparison.Ordinal)
                            ? exprSymbol ?? exprType
                            : exprType;
                        ITypeSymbol? usable = target is null or IErrorTypeSymbol ? null : target;
                        return usable is null ? null : (usable, access.Name.Identifier.ValueText, access.Name.Identifier, span.Start);
                    }

                case MemberBindingExpressionSyntax binding when binding.Span.IntersectsWith(span):
                    {
                        var conditional = binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault();
                        var condType = conditional is null ? null : model.GetTypeInfo(conditional.Expression, cancellationToken).Type;
                        ITypeSymbol? usable = condType is null or IErrorTypeSymbol ? null : condType;
                        return usable is null ? null : (usable, binding.Name.Identifier.ValueText, binding.Name.Identifier, span.Start);
                    }

                case AssignmentExpressionSyntax assign when assign.Parent is InitializerExpressionSyntax init
                    && init.Parent is BaseObjectCreationExpressionSyntax create
                    && assign.Left is IdentifierNameSyntax leftName
                    && assign.Span.IntersectsWith(span):
                    {
                        var created = model.GetTypeInfo(create, cancellationToken).Type;
                        ITypeSymbol? usable = created is null or IErrorTypeSymbol ? null : created;
                        return usable is null ? null : (usable, leftName.Identifier.ValueText, leftName.Identifier, span.Start);
                    }

                case StatementSyntax or MemberDeclarationSyntax:
                    return null;
            }
        }

        return null;
    }

    /// <summary>True when the diagnostic is a missing instance or static member error.</summary>
    /// <param name="diagnostic">The compilation diagnostic to classify.</param>
    private static bool IsMissingMember(Diagnostic diagnostic) =>
        string.Equals(diagnostic.Id, MissingInstanceMemberId, StringComparison.Ordinal)
        || string.Equals(diagnostic.Id, MissingStaticMemberId, StringComparison.Ordinal);

    /// <summary>True when <paramref name="candidate"/> is a case-only or distance-1 match for <paramref name="missing"/>.</summary>
    /// <param name="missing">The written member name that does not exist.</param>
    /// <param name="candidate">The existing member name to compare.</param>
    private static bool IsHighConfidenceMatch(string missing, string candidate)
    {
        if (string.Equals(missing, candidate, StringComparison.Ordinal))
            return false;
        if (string.Equals(missing, candidate, StringComparison.OrdinalIgnoreCase))
            return true;
        return LevenshteinDistance(missing, candidate) == 1;
    }

    /// <summary>The Levenshtein edit distance between two member names, compared ordinally.</summary>
    /// <param name="source">The written member name.</param>
    /// <param name="target">The existing member name.</param>
    private static int LevenshteinDistance(string source, string target)
    {
        if (source.Length == 0)
            return target.Length;
        if (target.Length == 0)
            return source.Length;
        var costs = new int[target.Length + 1];
        for (var j = 0; j <= target.Length; j++)
            costs[j] = j;
        for (var i = 1; i <= source.Length; i++)
        {
            var previous = costs[0];
            costs[0] = i;
            for (var j = 1; j <= target.Length; j++)
            {
                var current = costs[j];
                var cost = source[i - 1] == target[j - 1] ? 0 : 1;
                costs[j] = Math.Min(Math.Min(costs[j] + 1, costs[j - 1] + 1), previous + cost);
                previous = current;
            }
        }

        return costs[target.Length];
    }

    /// <summary>True when the member may be named as a correction: declared, ordinary, and accessible.</summary>
    /// <param name="member">The candidate member of the receiver type.</param>
    /// <param name="compilation">The compilation that binds the document.</param>
    /// <param name="within">The symbol the correction must be accessible from.</param>
    private static bool IsSuggestibleMember(ISymbol member, Compilation compilation, ISymbol within)
    {
        if (member.IsImplicitlyDeclared)
            return false;
        if (member is IFieldSymbol { AssociatedSymbol: not null })
            return false;
        if (member is IMethodSymbol method && method.MethodKind is not (MethodKind.Ordinary or MethodKind.ReducedExtension))
            return false;
        return compilation.IsSymbolAccessibleWithin(member, within);
    }

    /// <summary>True when <paramref name="afterDiagnostics"/> introduces no new error and holds fewer errors than <paramref name="baseline"/>.</summary>
    /// <param name="baseline">The error counts before the trial rewrite.</param>
    /// <param name="afterDiagnostics">The tree diagnostics after the trial rewrite.</param>
    private static bool IsVerifiedReduction(Dictionary<string, int> baseline, IReadOnlyList<Diagnostic> afterDiagnostics)
    {
        var after = ErrorCounts(afterDiagnostics);
        var afterTotal = 0;
        foreach (var (key, count) in after)
        {
            afterTotal += count;
            if (count > (baseline.TryGetValue(key, out var already) ? already : 0))
                return false;
        }

        return afterTotal < baseline.Values.Sum();
    }

    /// <summary>The error counts of one tree's diagnostics, keyed by diagnostic id and message.</summary>
    /// <param name="diagnostics">The tree diagnostics to count.</param>
    private static Dictionary<string, int> ErrorCounts(IReadOnlyList<Diagnostic> diagnostics)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity != DiagnosticSeverity.Error)
                continue;
            var key = diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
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
    /// <param name="token">The token of the missing member.</param>
    /// <param name="compilation">The compilation that binds the document.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static ISymbol EnclosingSymbol(SemanticModel model, SyntaxToken token, Compilation compilation, CancellationToken cancellationToken)
    {
        var declaration = token.Parent?.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
        if (declaration is not null && model.GetDeclaredSymbol(declaration, cancellationToken) is { } symbol)
            return symbol;
        return compilation.Assembly;
    }

    /// <summary>The type without a nullable annotation wrapper, or the type itself.</summary>
    /// <param name="type">The receiver type to unwrap.</param>
    private static ITypeSymbol UnwrapNullable(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable)
            return nullable.TypeArguments[0];
        return type;
    }
}
