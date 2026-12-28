using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Testing.Selection;

/// <summary>Builds the comparable form of a changed declaration: its header with bodies stripped, and its raw bodies.</summary>
internal sealed class DeclarationUnitFactory
{
    private readonly DeclarationHeaderRewriter _headerRewriter;

    /// <param name="headerRewriter">Strips bodies from a declaration header.</param>
    public DeclarationUnitFactory(DeclarationHeaderRewriter headerRewriter)
    {
        _headerRewriter = headerRewriter;
    }

    /// <summary>One declaration whose code is compared: its header, its bodies, and the identity the baseline declaration is found under.</summary>
    internal sealed record Comparable(SyntaxNode Header, IReadOnlyList<RawBody> Bodies, string DocId);

    /// <summary>One body: a block, or an expression body with whether it returns a value.</summary>
    internal sealed record RawBody(BlockSyntax? Block, ArrowExpressionClauseSyntax? Arrow, bool ReturnsValue);

    /// <summary>The comparable declarations of one file version, keyed by the identity both versions share.</summary>
    internal static Dictionary<string, List<Comparable>> ByDocId(SemanticModel model, SyntaxNode root)
    {
        var map = new Dictionary<string, List<Comparable>>(StringComparer.Ordinal);
        foreach (var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (UnitOf(member, model) is not { } unit)
                continue;
            if (!map.TryGetValue(unit.DocId, out var units))
                map[unit.DocId] = units = [];
            units.Add(unit);
        }

        return map;
    }

    /// <summary>
    ///     The comparable form of <paramref name="declaration"/>, or null when it is not a shape this comparison reads:
    ///     a method, constructor, operator or conversion with a body, or a property or indexer without an initializer
    ///     that has at least one body. A signature, constant, attribute or type-header change keeps today's path because
    ///     the header below still differs; a field, an event and a delegate never qualify.
    /// </summary>
    internal static Comparable? UnitOf(SyntaxNode declaration, SemanticModel model) =>
        declaration switch
        {
            MethodDeclarationSyntax method when model.GetDeclaredSymbol(method) is IMethodSymbol symbol && symbol.GetDocumentationCommentId() is { } id
                && RawBodyOf(method.Body, method.ExpressionBody, !symbol.ReturnsVoid) is { } body => new Comparable(declaration, [body], id),
            ConstructorDeclarationSyntax ctor when model.GetDeclaredSymbol(ctor) is IMethodSymbol symbol && symbol.GetDocumentationCommentId() is { } id
                && RawBodyOf(ctor.Body, ctor.ExpressionBody, returnsValue: false) is { } body => new Comparable(declaration, [body], id),
            OperatorDeclarationSyntax op when model.GetDeclaredSymbol(op) is IMethodSymbol symbol && symbol.GetDocumentationCommentId() is { } id
                && RawBodyOf(op.Body, op.ExpressionBody, !symbol.ReturnsVoid) is { } body => new Comparable(declaration, [body], id),
            ConversionOperatorDeclarationSyntax conversion when model.GetDeclaredSymbol(conversion) is IMethodSymbol symbol && symbol.GetDocumentationCommentId() is { } id
                && RawBodyOf(conversion.Body, conversion.ExpressionBody, !symbol.ReturnsVoid) is { } body => new Comparable(declaration, [body], id),
            PropertyDeclarationSyntax property when property.Initializer is null && model.GetDeclaredSymbol(property) is IPropertySymbol symbol
                && symbol.GetDocumentationCommentId() is { } id && BodiesOf(property.AccessorList, property.ExpressionBody) is { Count: > 0 } bodies =>
                new Comparable(declaration, bodies, id),
            IndexerDeclarationSyntax indexer when model.GetDeclaredSymbol(indexer) is IPropertySymbol symbol
                && symbol.GetDocumentationCommentId() is { } id && BodiesOf(indexer.AccessorList, indexer.ExpressionBody) is { Count: > 0 } bodies =>
                new Comparable(declaration, bodies, id),
            _ => null,
        };

    /// <summary>One body: a block, an expression body, or null when the member has neither, as an abstract member has.</summary>
    private static RawBody? RawBodyOf(BlockSyntax? block, ArrowExpressionClauseSyntax? arrow, bool returnsValue)
    {
        if (block is not null && arrow is not null)
            return null;
        if (block is not null)
            return new RawBody(block, null, ReturnsValue: true);
        return arrow is null ? null : new RawBody(null, arrow, returnsValue);
    }

    /// <summary>Every accessor body and the expression body of a property or indexer, in source order.</summary>
    private static List<RawBody> BodiesOf(AccessorListSyntax? accessors, ArrowExpressionClauseSyntax? expression)
    {
        var bodies = new List<RawBody>();
        if (accessors is not null)
        {
            foreach (var accessor in accessors.Accessors)
            {
                var returnsValue = !accessor.Keyword.IsKind(SyntaxKind.SetKeyword) && !accessor.Keyword.IsKind(SyntaxKind.InitKeyword);
                if (RawBodyOf(accessor.Body, accessor.ExpressionBody, returnsValue) is { } body)
                    bodies.Add(body);
            }
        }

        if (expression is not null)
            bodies.Add(new RawBody(null, expression, ReturnsValue: true));
        return bodies;
    }

    /// <summary>Whether two headers read the same with every body stripped: signature, constraints, attributes and accessor kinds.</summary>
    internal bool HeaderEqual(SyntaxNode current, SyntaxNode baseline) =>
        SyntaxFactory.AreEquivalent(_headerRewriter.Visit(current), _headerRewriter.Visit(baseline), topLevel: false);
}
