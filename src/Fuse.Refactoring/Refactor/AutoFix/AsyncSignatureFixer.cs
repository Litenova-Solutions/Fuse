using System.Collections.Immutable;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.AutoFix;

/// <summary>
/// Adds the <c>async</c> modifier to a non-async method that awaits, wrapping a <c>void</c> or plain return
/// type into <c>Task</c> or <c>Task&lt;T&gt;</c>, only for ordinary non-virtual members that implement no
/// interface member, verified by a compilation-wide recompile.
/// </summary>
internal static class AsyncSignatureFixer
{
    private const string AwaitInNonAsyncId = "CS4032";

    private const string AwaitInNonAsyncAltId = "CS4033";

    /// <summary>
    /// Makes every safe await-bearing method of the targeted documents async in the in-memory solution.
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
            working = await AddAsyncModifiersAsync(working, id, cancellationToken).ConfigureAwait(false);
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
                    "Path '" + target.Relative + "' lies outside the repository root, so its methods were left unchanged."));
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

    /// <summary>The solution with every verified async signature of one document corrected.</summary>
    /// <param name="working">The solution being transformed.</param>
    /// <param name="id">The document to fix.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static async Task<Solution> AddAsyncModifiersAsync(Solution working, DocumentId id, CancellationToken cancellationToken)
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
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentModel = currentCompilation.GetSemanticModel(currentTree);
            var diagnostics = currentModel.GetDiagnostics(cancellationToken: cancellationToken);
            var baseline = ErrorCounts(currentCompilation.GetDiagnostics(cancellationToken));
            var progressed = false;
            foreach (var diagnostic in diagnostics
                         .Where(d => d.Severity == DiagnosticSeverity.Error && IsAwaitInNonAsync(d))
                         .OrderBy(d => d.Location.SourceSpan.Start))
            {
                var candidate = AsyncCandidate(currentRoot, currentModel, diagnostic, cancellationToken);
                if (candidate is null)
                    continue;
                var updatedTree = currentTree.WithRootAndOptions(candidate, currentTree.Options);
                var updatedCompilation = currentCompilation.ReplaceSyntaxTree(currentTree, updatedTree);
                var afterDiagnostics = updatedCompilation.GetDiagnostics(cancellationToken);
                if (!IsVerifiedReduction(baseline, ErrorCounts(afterDiagnostics)))
                    continue;
                currentTree = updatedTree;
                currentRoot = (CompilationUnitSyntax)updatedTree.GetRoot(cancellationToken);
                currentCompilation = updatedCompilation;
                progressed = true;
                break;
            }

            if (!progressed)
                break;
        }

        return ReferenceEquals(currentRoot, compilationUnit) ? working : working.WithDocumentSyntaxRoot(id, currentRoot);
    }

    /// <summary>The compilation unit with one await-bearing method made async, or null when the change is not safe.</summary>
    /// <param name="root">The compilation unit holding the method.</param>
    /// <param name="model">The semantic model of the unit.</param>
    /// <param name="diagnostic">The await-in-non-async diagnostic to fix.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static CompilationUnitSyntax? AsyncCandidate(CompilationUnitSyntax root, SemanticModel model, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var token = FindToken(root, diagnostic.Location.SourceSpan.Start);
        var method = EnclosingMethod(token);
        if (method is null)
            return null;
        return method switch
        {
            MethodDeclarationSyntax declaration => MethodCandidate(root, model, declaration, cancellationToken),
            LocalFunctionStatementSyntax local => LocalCandidate(root, model, local, cancellationToken),
            _ => null,
        };
    }

    /// <summary>The compilation unit with one method made async, or null when the method is not a safe candidate.</summary>
    /// <param name="root">The compilation unit holding the method.</param>
    /// <param name="model">The semantic model of the unit.</param>
    /// <param name="declaration">The method declaration to correct.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static CompilationUnitSyntax? MethodCandidate(
        CompilationUnitSyntax root,
        SemanticModel model,
        MethodDeclarationSyntax declaration,
        CancellationToken cancellationToken)
    {
        if (declaration.ExplicitInterfaceSpecifier is not null)
            return null;
        if (model.GetDeclaredSymbol(declaration, cancellationToken) is not IMethodSymbol symbol)
            return null;
        if (!IsSafeToChange(symbol, declaration))
            return null;
        var (modifiers, returnType) = FixedSignature(model, declaration.Modifiers, declaration.ReturnType, declaration.SpanStart, cancellationToken);
        if (modifiers is not { } fixedModifiers)
            return null;
        var updated = declaration.WithModifiers(fixedModifiers).WithReturnType(returnType);
        return (CompilationUnitSyntax)root.ReplaceNode(declaration, updated);
    }

    /// <summary>The compilation unit with one local function made async, or null when the function is not a safe candidate.</summary>
    /// <param name="root">The compilation unit holding the local function.</param>
    /// <param name="model">The semantic model of the unit.</param>
    /// <param name="local">The local function statement to correct.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static CompilationUnitSyntax? LocalCandidate(
        CompilationUnitSyntax root,
        SemanticModel model,
        LocalFunctionStatementSyntax local,
        CancellationToken cancellationToken)
    {
        if (local.DescendantNodes().OfType<YieldStatementSyntax>().Any())
            return null;
        if (model.GetDeclaredSymbol(local, cancellationToken) is not IMethodSymbol symbol)
            return null;
        if (!IsSafeToChange(symbol, null))
            return null;
        var (modifiers, returnType) = FixedSignature(model, local.Modifiers, local.ReturnType, local.SpanStart, cancellationToken);
        if (modifiers is not { } fixedModifiers)
            return null;
        var updated = local.WithModifiers(fixedModifiers).WithReturnType(returnType);
        return (CompilationUnitSyntax)root.ReplaceNode(local, updated);
    }

    /// <summary>The method or local function directly holding the token, skipping a lambda or anonymous method in between.</summary>
    /// <param name="token">A token of the await expression.</param>
    private static SyntaxNode? EnclosingMethod(SyntaxToken token)
    {
        for (SyntaxNode? node = token.Parent; node is not null; node = node.Parent)
        {
            switch (node)
            {
                case MethodDeclarationSyntax or LocalFunctionStatementSyntax:
                    return node;
                case AnonymousMethodExpressionSyntax or SimpleLambdaExpressionSyntax or ParenthesizedLambdaExpressionSyntax:
                    return null;
                case AccessorDeclarationSyntax or ConstructorDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or PropertyDeclarationSyntax or EventDeclarationSyntax or IndexerDeclarationSyntax:
                    return null;
            }
        }

        return null;
    }

    /// <summary>True when changing the symbol's signature cannot break an interface, override, or event contract.</summary>
    /// <param name="symbol">The method symbol to change.</param>
    /// <param name="declaration">The method syntax, or null for a local function.</param>
    private static bool IsSafeToChange(IMethodSymbol symbol, MethodDeclarationSyntax? declaration)
    {
        if (symbol.MethodKind is not (MethodKind.Ordinary or MethodKind.LocalFunction))
            return false;
        if (symbol.IsAbstract || symbol.IsOverride || symbol.IsVirtual)
            return false;
        if (symbol.ContainingType is null || symbol.ContainingType.TypeKind == TypeKind.Interface)
            return false;
        if (declaration is not null
            && declaration.Modifiers.Any(SyntaxKind.AsyncKeyword))
            return false;
        if (ImplementsInterfaceMember(symbol))
            return false;
        if (ContainsYield(declaration))
            return false;
        return true;
    }

    /// <summary>True when the method body or expression yields a value, so it is an iterator and not an async candidate.</summary>
    /// <param name="declaration">The method declaration to inspect, or null for a local function.</param>
    private static bool ContainsYield(MethodDeclarationSyntax? declaration) =>
        declaration is not null && declaration.DescendantNodes().OfType<YieldStatementSyntax>().Any();

    /// <summary>True when the containing type implements an interface member with this symbol.</summary>
    /// <param name="symbol">The method symbol to look up.</param>
    private static bool ImplementsInterfaceMember(IMethodSymbol symbol)
    {
        var containing = symbol.ContainingType;
        if (containing is null)
            return false;
        foreach (var iface in containing.AllInterfaces)
        {
            foreach (var member in iface.GetMembers(symbol.Name))
            {
                var implementation = containing.FindImplementationForInterfaceMember(member);
                if (implementation is not null && SymbolEqualityComparer.Default.Equals(implementation, symbol))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The modifiers with <c>async</c> first and the return type with <c>void</c> or plain <c>T</c> wrapped into
    /// <c>Task</c> or <c>Task&lt;T&gt;</c>, or null modifiers when the return type already cannot take <c>async</c>.
    /// </summary>
    /// <param name="model">The semantic model of the declaration.</param>
    /// <param name="modifiers">The declaration's existing modifiers.</param>
    /// <param name="returnType">The declaration's written return type.</param>
    /// <param name="position">The declaration offset, for type lookups.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static (SyntaxTokenList? Modifiers, TypeSyntax ReturnType) FixedSignature(
        SemanticModel model,
        SyntaxTokenList modifiers,
        TypeSyntax returnType,
        int position,
        CancellationToken cancellationToken)
    {
        var returnSymbol = model.GetTypeInfo(returnType, cancellationToken).Type;
        if (returnSymbol is INamedTypeSymbol { Name: "IAsyncEnumerable" or "IAsyncEnumerator" })
            return (null, returnType);
        var isTaskLike = returnSymbol is INamedTypeSymbol named
            && (string.Equals(named.Name, "Task", StringComparison.Ordinal)
                || string.Equals(named.Name, "ValueTask", StringComparison.Ordinal))
            && named.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks";
        TypeSyntax fixedReturn;
        if (isTaskLike)
        {
            fixedReturn = returnType;
        }
        else
        {
            var taskName = TaskNameAt(model, position);
            var originalText = returnType.ToString().Trim();
            var wrappedText = returnSymbol is { SpecialType: SpecialType.System_Void }
                ? taskName
                : taskName + "<" + originalText + ">";
            fixedReturn = SyntaxFactory.ParseTypeName(wrappedText)
                .WithLeadingTrivia(returnType.GetLeadingTrivia())
                .WithTrailingTrivia(returnType.GetTrailingTrivia());
        }

        var insertIndex = 0;
        while (insertIndex < modifiers.Count && IsAccessibilityToken(modifiers[insertIndex]))
            insertIndex++;
        while (insertIndex < modifiers.Count && modifiers[insertIndex].IsKind(SyntaxKind.StaticKeyword))
            insertIndex++;
        SyntaxTokenList newModifiers;
        if (insertIndex == 0)
        {
            var firstToken = modifiers.Count > 0 ? modifiers[0] : returnType.GetFirstToken();
            var asyncToken = SyntaxFactory.Token(SyntaxKind.AsyncKeyword)
                .WithLeadingTrivia(firstToken.LeadingTrivia)
                .WithTrailingTrivia(SyntaxFactory.Space);
            newModifiers = modifiers.Count > 0
                ? modifiers.Replace(modifiers[0], modifiers[0].WithLeadingTrivia(SyntaxFactory.TriviaList())).Insert(0, asyncToken)
                : SyntaxFactory.TokenList(asyncToken);
        }
        else
        {
            var asyncToken = SyntaxFactory.Token(SyntaxKind.AsyncKeyword)
                .WithTrailingTrivia(SyntaxFactory.Space);
            newModifiers = modifiers.Insert(insertIndex, asyncToken);
        }
        if (modifiers.Count == 0)
        {
            fixedReturn = fixedReturn.WithLeadingTrivia(SyntaxFactory.TriviaList());
        }

        return (newModifiers, fixedReturn);
    }

    /// <summary>True when the token is an accessibility keyword, after which <c>async</c> belongs.</summary>
    /// <param name="token">The modifier token to classify.</param>
    private static bool IsAccessibilityToken(SyntaxToken token) =>
        token.IsKind(SyntaxKind.PublicKeyword)
        || token.IsKind(SyntaxKind.PrivateKeyword)
        || token.IsKind(SyntaxKind.ProtectedKeyword)
        || token.IsKind(SyntaxKind.InternalKeyword);

    /// <summary>The name that binds <c>Task</c> at <paramref name="position"/>, or its full name when none binds.</summary>
    /// <param name="model">The semantic model of the declaration.</param>
    /// <param name="position">The declaration offset.</param>
    private static string TaskNameAt(SemanticModel model, int position)
    {
        foreach (var symbol in model.LookupSymbols(position, null, "Task"))
        {
            if (symbol is INamedTypeSymbol { Name: "Task", Arity: 0 or 1 }
                && string.Equals(symbol.ContainingNamespace?.ToDisplayString(), "System.Threading.Tasks", StringComparison.Ordinal))
                return "Task";
        }

        return "System.Threading.Tasks.Task";
    }

    /// <summary>True when the diagnostic is an await-in-a-non-async-method error.</summary>
    /// <param name="diagnostic">The compilation diagnostic to classify.</param>
    private static bool IsAwaitInNonAsync(Diagnostic diagnostic) =>
        string.Equals(diagnostic.Id, AwaitInNonAsyncId, StringComparison.Ordinal)
        || string.Equals(diagnostic.Id, AwaitInNonAsyncAltId, StringComparison.Ordinal);

    /// <summary>True when <paramref name="after"/> introduces no new error and holds fewer errors than <paramref name="baseline"/>.</summary>
    /// <param name="baseline">The error counts before the trial change.</param>
    /// <param name="after">The error counts after the trial change.</param>
    private static bool IsVerifiedReduction(Dictionary<string, int> baseline, Dictionary<string, int> after)
    {
        var afterTotal = 0;
        foreach (var (key, count) in after)
        {
            afterTotal += count;
            if (count > (baseline.TryGetValue(key, out var already) ? already : 0))
                return false;
        }

        return afterTotal < baseline.Values.Sum();
    }

    /// <summary>The error counts of a compilation's diagnostics, keyed by diagnostic id and message.</summary>
    /// <param name="diagnostics">The compilation diagnostics to count.</param>
    private static Dictionary<string, int> ErrorCounts(ImmutableArray<Diagnostic> diagnostics)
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
}
