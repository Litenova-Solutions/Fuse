using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Testing.Selection;

/// <summary>
///     Rewrites a body so a rename does not register: every local, parameter and range variable becomes the order it
///     is first seen in, and every local type the type it names. A name under <c>nameof</c> keeps its text, because the
///     name is the value there; a name that is an inferred member or a captured argument fails the comparison, for the
///     same reason; and a query fails it, because its range variables declare nowhere this rewriter reaches.
/// </summary>
internal sealed class BodyNormalizer : CSharpSyntaxRewriter
{
    private readonly SemanticModel _model;
    private readonly Dictionary<ISymbol, string> _names = new(SymbolEqualityComparer.Default);
    private readonly CapturedArgumentDetector _detector;

    public BodyNormalizer(SemanticModel model)
    {
        _model = model;
        _detector = new CapturedArgumentDetector(model);
    }

    /// <summary>True when the body holds a construct this normalizer does not rewrite, so the comparison fails.</summary>
    public bool Failed { get; private set; }

    /// <summary>True when an identifier bound to nothing, which on the HEAD side fails the comparison.</summary>
    public bool SawUnbound { get; private set; }


    public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
    {
        if (node.IsVar || IsInNameof(node))
            return node;
        var symbol = _model.GetSymbolInfo(node).Symbol;
        if (symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol)
        {
            // A parameter name is not a value: renaming a local never changes it, so it normalizes as before.
            if (node.Parent is NameColonSyntax or NameEqualsSyntax)
                return SyntaxFactory.IdentifierName(Placeholder(symbol));
            if (IsInferredMemberName(node) || _detector.IsCapturedArgument(node))
            {
                Failed = true;
                return node;
            }

            return SyntaxFactory.IdentifierName(Placeholder(symbol));
        }

        if (symbol is null)
            SawUnbound = true;
        return node;
    }

    public override SyntaxNode? VisitVariableDeclaration(VariableDeclarationSyntax node)
    {
        ITypeSymbol? type = null;
        foreach (var variable in node.Variables)
        {
            if (_model.GetDeclaredSymbol(variable) is not ILocalSymbol local || local.Type is IErrorTypeSymbol)
            {
                Failed = true;
                return node;
            }

            type ??= local.Type;
        }

        if (type is null || type.TypeKind == TypeKind.Dynamic)
        {
            Failed = true;
            return node;
        }

        return node.WithType(LocalType(node.Type, type)).WithVariables(VisitList(node.Variables));
    }

    public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node)
    {
        if (_model.GetDeclaredSymbol(node) is not ILocalSymbol symbol)
        {
            Failed = true;
            return node;
        }

        var visited = (VariableDeclaratorSyntax?)base.VisitVariableDeclarator(node) ?? node;
        return visited.WithIdentifier(SyntaxFactory.Identifier(Placeholder(symbol)));
    }

    public override SyntaxNode? VisitParameter(ParameterSyntax node)
    {
        if (_model.GetDeclaredSymbol(node) is not IParameterSymbol symbol)
        {
            Failed = true;
            return node;
        }

        var visited = (ParameterSyntax?)base.VisitParameter(node) ?? node;
        return visited.WithIdentifier(SyntaxFactory.Identifier(Placeholder(symbol)));
    }

    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        if (_model.GetDeclaredSymbol(node) is not ILocalSymbol symbol || symbol.Type is IErrorTypeSymbol || symbol.Type.TypeKind == TypeKind.Dynamic)
        {
            Failed = true;
            return node;
        }

        return node.WithType(LocalType(node.Type, symbol.Type))
            .WithIdentifier(SyntaxFactory.Identifier(Placeholder(symbol)))
            .WithExpression(Stay(node.Expression))
            .WithStatement(Stay(node.Statement));
    }

    public override SyntaxNode? VisitCatchDeclaration(CatchDeclarationSyntax node)
    {
        ITypeSymbol? type = null;
        if (node.Type is not null)
        {
            type = (_model.GetDeclaredSymbol(node) as ILocalSymbol)?.Type ?? _model.GetSymbolInfo(node.Type).Symbol as ITypeSymbol;
            if (type is null or IErrorTypeSymbol)
            {
                Failed = true;
                return node;
            }
        }

        ILocalSymbol? symbol = null;
        if (!node.Identifier.IsKind(SyntaxKind.None))
        {
            symbol = _model.GetDeclaredSymbol(node) as ILocalSymbol;
            if (symbol is null)
            {
                Failed = true;
                return node;
            }
        }

        var visited = (CatchDeclarationSyntax?)base.VisitCatchDeclaration(node) ?? node;
        if (type is not null && node.Type is { } declared)
            visited = visited.WithType(LocalType(declared, type));
        return symbol is null ? visited : visited.WithIdentifier(SyntaxFactory.Identifier(Placeholder(symbol)));
    }

    public override SyntaxNode? VisitSingleVariableDesignation(SingleVariableDesignationSyntax node)
    {
        if (_model.GetDeclaredSymbol(node) is not ILocalSymbol symbol)
        {
            Failed = true;
            return node;
        }

        return node.WithIdentifier(SyntaxFactory.Identifier(Placeholder(symbol)));
    }

    public override SyntaxNode? VisitDeclarationExpression(DeclarationExpressionSyntax node)
    {
        if (node.Type is IdentifierNameSyntax { IsVar: true } && node.Designation is not SingleVariableDesignationSyntax)
            return base.VisitDeclarationExpression(node);
        if (DesignatedType(node.Designation, node.Type) is not { } type)
        {
            Failed = true;
            return node;
        }

        var visited = (DeclarationExpressionSyntax?)base.VisitDeclarationExpression(node) ?? node;
        return visited.WithType(LocalType(node.Type, type));
    }

    public override SyntaxNode? VisitDeclarationPattern(DeclarationPatternSyntax node)
    {
        if (node.Type is IdentifierNameSyntax { IsVar: true } && node.Designation is not SingleVariableDesignationSyntax)
            return base.VisitDeclarationPattern(node);
        if (DesignatedType(node.Designation, node.Type) is not { } type)
        {
            Failed = true;
            return node;
        }

        var visited = (DeclarationPatternSyntax?)base.VisitDeclarationPattern(node) ?? node;
        return visited.WithType(LocalType(node.Type, type));
    }

    public override SyntaxNode? VisitTypePattern(TypePatternSyntax node)
    {
        if (_model.GetSymbolInfo(node.Type).Symbol is not ITypeSymbol type || type is IErrorTypeSymbol)
        {
            Failed = true;
            return node;
        }

        var visited = (TypePatternSyntax?)base.VisitTypePattern(node) ?? node;
        return visited.WithType(LocalType(node.Type, type));
    }

    public override SyntaxNode? VisitQueryExpression(QueryExpressionSyntax node)
    {
        Failed = true;
        return node;
    }

    /// <summary>The type a pattern or an <c>out</c> variable declares: its symbol's, or the type the syntax names.</summary>
    private ITypeSymbol? DesignatedType(VariableDesignationSyntax designation, TypeSyntax type)
    {
        if (designation is SingleVariableDesignationSyntax single && _model.GetDeclaredSymbol(single) is ILocalSymbol local && local.Type is not IErrorTypeSymbol)
            return local.Type.TypeKind == TypeKind.Dynamic ? null : local.Type;
        return _model.GetSymbolInfo(type).Symbol is ITypeSymbol named && named is not IErrorTypeSymbol ? named : null;
    }

    /// <summary>The placeholder for <paramref name="symbol"/>, assigned in first-seen order, so a rename keeps it.</summary>
    private string Placeholder(ISymbol symbol)
    {
        if (!_names.TryGetValue(symbol, out var name))
            _names[symbol] = name = "__" + _names.Count;
        return name;
    }

    private T Stay<T>(T node)
        where T : SyntaxNode =>
        (T?)Visit(node) ?? node;

    /// <summary>True when <paramref name="node"/> is the name <c>nameof</c> reads or under it.</summary>
    private static bool IsInNameof(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is InvocationExpressionSyntax invocation && invocation.Expression is IdentifierNameSyntax name && name.Identifier.Text == "nameof")
                return true;
        }

        return false;
    }

    /// <summary>
    ///     True when <paramref name="node"/> is an inferred member name: an anonymous-object member without an explicit
    ///     name, or a tuple element without one. The name is the value there, so a rename changes what the code does.
    /// </summary>
    private static bool IsInferredMemberName(IdentifierNameSyntax node)
    {
        if (node.Parent is AnonymousObjectMemberDeclaratorSyntax member && member.NameEquals is null && member.Expression == node)
            return true;
        return node.Parent is ArgumentSyntax argument && argument.NameColon is null && argument.Expression == node && argument.Parent is TupleExpressionSyntax;
    }

    /// <summary>The type as the identity it names, keeping <c>ref</c>, so <c>var</c> compares against the explicit type.</summary>
    private static TypeSyntax LocalType(TypeSyntax type, ITypeSymbol symbol)
    {
        var placeholder = (TypeSyntax)SyntaxFactory.IdentifierName("__T<" + symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ">");
        return type is RefTypeSyntax re ? re.WithType(placeholder) : placeholder;
    }
}
