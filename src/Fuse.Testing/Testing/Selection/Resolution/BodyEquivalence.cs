using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Testing.Selection;

/// <summary>
///     Decides whether a changed declaration compiles to the same code as HEAD's, so test selection seeds nothing for
///     it. A declaration qualifies when its header reads the same without bodies and its bodies read the same after
///     every local, parameter and range variable name is replaced with the order it is first seen in and every local
///     type with the type it names, so a local rename and <c>var</c> against the explicit type qualify. Anything
///     else, and anything undecidable, counts as changed.
/// </summary>
internal sealed class BodyEquivalence
{
    private readonly DeclarationUnitFactory _factory;

    /// <summary>Creates the composition with its declaration factory and header rewriter.</summary>
    public BodyEquivalence()
        : this(new DeclarationUnitFactory(new DeclarationHeaderRewriter()))
    {
    }

    /// <param name="factory">Builds comparable declaration units.</param>
    internal BodyEquivalence(DeclarationUnitFactory factory)
    {
        _factory = factory;
    }

    /// <summary>
    ///     True when <paramref name="changed"/>, a declaration <see cref="Fuse.Changes.CodeDiff"/> found in
    ///     <paramref name="document"/>, compiles to the same code as the same declaration at HEAD. Only a method,
    ///     constructor, operator or conversion, and a property or indexer without an initializer, can qualify; a field,
    ///     an event, a type and anything without a body still select their tests.
    /// </summary>
    /// <param name="document">The working-tree document the declaration changed in.</param>
    /// <param name="changed">The changed declaration.</param>
    /// <param name="model">The working-tree semantic model.</param>
    /// <param name="baseline">The baseline solution, with every changed file at its HEAD content.</param>
    /// <param name="cancellationToken">Cancels binding.</param>
    private async Task<bool> SameAsHeadCoreAsync(Document document, SyntaxNode changed, SemanticModel model, Solution baseline, CancellationToken cancellationToken)
    {
        try
        {
            if (DeclarationUnitFactory.UnitOf(changed, model) is not { } unit)
                return false;
            if (baseline.GetDocument(document.Id) is not { } baselineDocument)
                return false;
            var baselineModel = await baselineDocument.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var baselineRoot = await baselineDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (baselineModel is null || baselineRoot is null)
                return false;
            if (!DeclarationUnitFactory.ByDocId(baselineModel, baselineRoot).TryGetValue(unit.DocId, out var candidates))
                return false;
            return candidates.Any(c => c.DocId == unit.DocId && _factory.HeaderEqual(unit.Header, c.Header) && BodyEqual(model, unit.Bodies, baselineModel, c.Bodies));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    ///     True when two declarations of one method, property or indexer compile to the same code: they share an
    ///     identity, their headers read the same without bodies, and their bodies read the same normalized.
    /// </summary>
    private bool SameCodeCore(SemanticModel current, SyntaxNode currentDeclaration, SemanticModel baseline, SyntaxNode baselineDeclaration)
    {
        try
        {
            if (DeclarationUnitFactory.UnitOf(currentDeclaration, current) is not { } unit || DeclarationUnitFactory.UnitOf(baselineDeclaration, baseline) is not { } head)
                return false;
            return unit.DocId == head.DocId && _factory.HeaderEqual(unit.Header, head.Header) && BodyEqual(current, unit.Bodies, baseline, head.Bodies);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Whether two body lists read the same normalized, each body against the one in its position.</summary>
    private static bool BodyEqual(SemanticModel current, IReadOnlyList<DeclarationUnitFactory.RawBody> bodies, SemanticModel baseline, IReadOnlyList<DeclarationUnitFactory.RawBody> before)
    {
        if (bodies.Count != before.Count)
            return false;
        var normalized = new BodyNormalizer(current);
        var normalizedBefore = new BodyNormalizer(baseline);
        for (var i = 0; i < bodies.Count; i++)
        {
            var body = normalized.Visit(BlockOf(bodies[i]));
            var head = normalizedBefore.Visit(BlockOf(before[i]));
            if (body is null || head is null || !SyntaxFactory.AreEquivalent(body, head, topLevel: false))
                return false;
        }

        // An identifier HEAD leaves unbound is not a rename this comparison understands.
        return !normalized.Failed && !normalizedBefore.Failed && !normalizedBefore.SawUnbound;
    }

    /// <summary>The body as a block, so an expression body compares against a block body.</summary>
    private static BlockSyntax? BlockOf(DeclarationUnitFactory.RawBody body)
    {
        if (body.Block is not null)
            return body.Block;
        if (body.Arrow is not { } arrow)
            return null;
        var semicolon = SyntaxFactory.Token(SyntaxKind.SemicolonToken);
        StatementSyntax statement = body.ReturnsValue
            ? SyntaxFactory.ReturnStatement(arrow.Expression).WithSemicolonToken(semicolon)
            : SyntaxFactory.ExpressionStatement(arrow.Expression).WithSemicolonToken(semicolon);
        return SyntaxFactory.Block(statement);
    }

    /// <summary>True when two declarations compile to the same code, through a default instance.</summary>
    public static bool SameCode(SemanticModel current, SyntaxNode currentDeclaration, SemanticModel baseline, SyntaxNode baselineDeclaration) =>
        new BodyEquivalence().SameCodeCore(current, currentDeclaration, baseline, baselineDeclaration);

    /// <summary>True when a declaration compiles to the same code as HEAD, through a default instance.</summary>
    public static async Task<bool> SameAsHeadAsync(Document document, SyntaxNode changed, SemanticModel model, Solution baseline, CancellationToken cancellationToken) =>
        await new BodyEquivalence().SameAsHeadCoreAsync(document, changed, model, baseline, cancellationToken).ConfigureAwait(false);
}
