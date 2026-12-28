using Fuse.Navigation.Abstractions.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation.Resolution;

/// <summary>
///     Builds the call hierarchy of the method at a location: incoming callers from the semantic reference search,
///     and outgoing callees from the invocations and object creations inside the method declaration.
/// </summary>
internal sealed class CallHierarchyFinder
{
    /// <summary>How many incoming call sites one hierarchy answer holds.</summary>
    private const int MaxIncomingCalls = 256;

    /// <summary>The whole-solution scope: an empty project set searches every loaded C# project.</summary>
    private static readonly HashSet<ProjectId> WholeSolution = [];

    /// <summary>Creates a call hierarchy finder. Finding holds no state, so one value serves every request.</summary>
    public CallHierarchyFinder()
    {
    }

    /// <summary>The incoming and outgoing calls of the method at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    internal static async Task<CallHierarchyResult> FindAsync(Solution solution, RepoPath path, int line, int column, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line, column, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
        {
            return new CallHierarchyResult
            {
                SymbolDisplayName = "",
                IncomingCalls = [],
                OutgoingCalls = [],
            };
        }

        var symbol = resolved.Symbol;
        var displayName = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var incoming = await IncomingCallsAsync(solution, symbol, cancellationToken).ConfigureAwait(false);
        var outgoing = await OutgoingCallsAsync(solution, symbol, cancellationToken).ConfigureAwait(false);
        return new CallHierarchyResult
        {
            SymbolDisplayName = displayName,
            IncomingCalls = incoming,
            OutgoingCalls = outgoing,
        };
    }

    /// <summary>Every call site referencing <paramref name="symbol"/>, capped, each named by its enclosing declaration.</summary>
    private static async Task<IReadOnlyList<CallHierarchyEntry>> IncomingCallsAsync(Solution solution, ISymbol symbol, CancellationToken cancellationToken)
    {
        var (hits, _) = await WorkingReferenceFinder.FindReferencesCappedAsync(solution, symbol, WholeSolution, null, MaxIncomingCalls, cancellationToken).ConfigureAwait(false);
        var roots = new Dictionary<DocumentId, SyntaxNode?>();
        var entries = new List<CallHierarchyEntry>();
        foreach (var hit in hits)
        {
            if (hit.Document.FilePath is null)
                continue;
            if (!roots.TryGetValue(hit.Document.Id, out var syntaxRoot))
            {
                syntaxRoot = await hit.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                roots[hit.Document.Id] = syntaxRoot;
            }

            var callerName = syntaxRoot is null ? null : EnclosingDeclarationName(syntaxRoot, hit.Span);
            entries.Add(new CallHierarchyEntry
            {
                DisplayName = callerName ?? symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                Kind = "caller",
                FilePath = hit.Document.FilePath,
                Line = hit.Line,
                Column = hit.Column,
            });
        }

        return entries;
    }

    /// <summary>The invocations and object creations inside the declaring syntax of <paramref name="symbol"/>.</summary>
    private static async Task<IReadOnlyList<CallHierarchyEntry>> OutgoingCallsAsync(Solution solution, ISymbol symbol, CancellationToken cancellationToken)
    {
        var entries = new List<CallHierarchyEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            var document = solution.GetDocument(reference.SyntaxTree);
            if (document?.FilePath is null)
                continue;
            var compilation = await document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
                continue;
            var model = compilation.GetSemanticModel(reference.SyntaxTree);
            var declaration = await reference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
            foreach (var node in declaration.DescendantNodesAndSelf())
            {
                var callee = CalleeOf(model, node, cancellationToken);
                if (callee is null)
                    continue;
                var span = node.GetLocation().GetLineSpan();
                var displayName = callee.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                var key = document.FilePath + ":" + span.StartLinePosition.Line + ":" + span.StartLinePosition.Character + ":" + displayName;
                if (!seen.Add(key))
                    continue;
                entries.Add(new CallHierarchyEntry
                {
                    DisplayName = displayName,
                    Kind = "call",
                    FilePath = document.FilePath,
                    Line = span.StartLinePosition.Line + 1,
                    Column = span.StartLinePosition.Character + 1,
                });
            }
        }

        return entries;
    }

    /// <summary>The symbol an invocation or object creation calls, or null for any other node.</summary>
    private static ISymbol? CalleeOf(SemanticModel model, SyntaxNode node, CancellationToken cancellationToken)
    {
        switch (node)
        {
            case InvocationExpressionSyntax invocation:
                var info = model.GetSymbolInfo(invocation, cancellationToken);
                return info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            case ObjectCreationExpressionSyntax creation:
                return model.GetSymbolInfo(creation, cancellationToken).Symbol;
            default:
                return null;
        }
    }

    /// <summary>The name of the method, constructor, property, event, or indexer enclosing <paramref name="span"/>, or null.</summary>
    private static string? EnclosingDeclarationName(SyntaxNode syntaxRoot, Microsoft.CodeAnalysis.Text.TextSpan span)
    {
        var node = syntaxRoot.FindNode(span);
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case MethodDeclarationSyntax method:
                    return method.Identifier.Text;
                case ConstructorDeclarationSyntax constructor:
                    return constructor.Identifier.Text;
                case PropertyDeclarationSyntax property:
                    return property.Identifier.Text;
                case EventDeclarationSyntax evt:
                    return evt.Identifier.Text;
                case IndexerDeclarationSyntax:
                    return "this";
                case AccessorDeclarationSyntax accessor when accessor.Parent?.Parent is PropertyDeclarationSyntax property:
                    return property.Identifier.Text;
                case AccessorDeclarationSyntax accessor when accessor.Parent?.Parent is EventDeclarationSyntax evt:
                    return evt.Identifier.Text;
                case AccessorDeclarationSyntax accessor when accessor.Parent?.Parent is IndexerDeclarationSyntax:
                    return "this";
            }
        }

        return null;
    }
}
