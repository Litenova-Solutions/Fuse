using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Workspace.Indexing;

/// <summary>Scans one executable body with a semantic model and reports every symbol usage to the extractor.</summary>
internal static class SymbolEdgeBodyScanner
{
    /// <summary>Reports the calls, field and property reads and writes, and type references inside <paramref name="root"/>.</summary>
    /// <param name="root">The syntax subtree to scan, or null for a bodyless declaration.</param>
    /// <param name="owner">The symbol that owns the body.</param>
    /// <param name="model">The semantic model binding the subtree.</param>
    /// <param name="addEdge">Records one edge from <paramref name="owner"/> to a used symbol at a site.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    internal static void ScanExecutableBody(
        SyntaxNode? root,
        ISymbol owner,
        SemanticModel model,
        Action<ISymbol, ISymbol, SymbolEdgeKind, SyntaxNode> addEdge,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(addEdge);
        if (root is null)
            return;

        foreach (var node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                    if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol called)
                        addEdge(owner, called, SymbolEdgeKind.Call, invocation);
                    break;

                case BaseObjectCreationExpressionSyntax creation:
                    if (model.GetSymbolInfo(creation, cancellationToken).Symbol is IMethodSymbol ctor)
                        addEdge(owner, ctor, SymbolEdgeKind.Call, creation);
                    break;

                case IdentifierNameSyntax identifier when identifier.Parent is not QualifiedNameSyntax and not NameColonSyntax and not TypeParameterSyntax:
                    {
                        if (identifier.Parent is MemberAccessExpressionSyntax ma && ma.Name == identifier)
                            continue;
                        if (identifier.Parent is InvocationExpressionSyntax inv && inv.Expression == identifier)
                            continue;
                        var sym = model.GetSymbolInfo(identifier, cancellationToken).Symbol;
                        RecordSymbolUsage(owner, sym, identifier, addEdge);
                        break;
                    }

                case MemberAccessExpressionSyntax memberAccess:
                    {
                        if (memberAccess.Parent is InvocationExpressionSyntax inv && inv.Expression == memberAccess)
                            continue;
                        var sym = model.GetSymbolInfo(memberAccess, cancellationToken).Symbol;
                        RecordSymbolUsage(owner, sym, memberAccess, addEdge);
                        break;
                    }
            }
        }
    }

    private static void RecordSymbolUsage(
        ISymbol owner,
        ISymbol? target,
        SyntaxNode site,
        Action<ISymbol, ISymbol, SymbolEdgeKind, SyntaxNode> addEdge)
    {
        if (target is null)
            return;
        if (target is IFieldSymbol or IPropertySymbol)
        {
            var isWrite = IsWriteTarget(site);
            addEdge(owner, target, isWrite ? SymbolEdgeKind.Write : SymbolEdgeKind.FieldOrPropertyRead, site);
        }
        else if (target is INamedTypeSymbol { SpecialType: SpecialType.None } namedType)
        {
            addEdge(owner, namedType, SymbolEdgeKind.TypeReference, site);
        }
    }

    private static bool IsWriteTarget(SyntaxNode site) => site.Parent switch
    {
        AssignmentExpressionSyntax assignment => assignment.Left == site,
        PrefixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression,
        PostfixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression,
        ArgumentSyntax arg => arg.RefKindKeyword.Kind() is SyntaxKind.OutKeyword or SyntaxKind.RefKeyword,
        _ => false,
    };
}
