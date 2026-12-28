using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Rewrites namespace-qualified references to moved types from their old namespace to their new one.
/// </summary>
/// <remarks>
/// The rewrite is textual over dotted names, so it covers qualified type names, member access on a moved
/// type, <c>using static</c> and alias directives, <c>global::</c> qualifications, and XML documentation
/// <c>cref</c> attributes. Callers only visit documents that reference a moved type, so an exact dotted
/// match names the moved type. Plain <c>using</c> directives, comments, and string literals are untouched.
/// </remarks>
internal sealed class NamespaceReferenceRewriter : CSharpSyntaxRewriter
{
    private readonly IReadOnlyDictionary<string, string> _renames;

    /// <summary>Creates a rewriter for dotted old to new type names, compared ordinally.</summary>
    /// <param name="renames">Old dotted type names to their new dotted type names.</param>
    public NamespaceReferenceRewriter(IReadOnlyDictionary<string, string> renames)
        : base(visitIntoStructuredTrivia: true)
    {
        ArgumentNullException.ThrowIfNull(renames);
        _renames = renames;
    }

    /// <summary>True when a visit replaced at least one name.</summary>
    public bool Changed { get; private set; }

    /// <summary>The root with every moved-type qualification rewritten to its new namespace.</summary>
    /// <typeparam name="T">The syntax node type, preserved through the rewrite.</typeparam>
    /// <param name="root">The syntax root to rewrite.</param>
    /// <returns>The rewritten root, or the same instance when nothing matched.</returns>
    public T Rewrite<T>(T root)
        where T : SyntaxNode
    {
        ArgumentNullException.ThrowIfNull(root);
        var visited = Visit(root);
        if (visited is T typed)
            return typed;
        throw new InvalidOperationException("The reference rewriter returned no syntax root.");
    }

    /// <summary>Rewrites a qualified type name whose dotted form names a moved type.</summary>
    /// <param name="node">The qualified name to inspect.</param>
    /// <returns>The rewritten name, or the base visit when nothing matched.</returns>
    public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (IsNamespaceDeclarationName(node))
            return node;
        if (ReplaceNamePrefix(node) is { } replaced)
        {
            Changed = true;
            return replaced.WithTriviaFrom(node);
        }

        return base.VisitQualifiedName(node);
    }

    /// <summary>Rewrites member access whose expression names a moved type.</summary>
    /// <param name="node">The member access to inspect.</param>
    /// <returns>The rewritten access, or the base visit when nothing matched.</returns>
    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var own = ExpressionDotted(node);
        if (own is not null && _renames.TryGetValue(own, out var full))
        {
            Changed = true;
            return WithPreservedExpressionArguments(SyntaxFactory.ParseExpression(full), node.Name).WithTriviaFrom(node);
        }

        if (ReplaceExpressionPrefix(node) is { } prefix)
        {
            Changed = true;
            return prefix;
        }

        return base.VisitMemberAccessExpression(node);
    }

    /// <summary>Rewrites a <c>global::</c> qualification whose name part names a moved type.</summary>
    /// <param name="node">The alias-qualified name to inspect.</param>
    /// <returns>The rewritten name, or the base visit when nothing matched.</returns>
    public override SyntaxNode? VisitAliasQualifiedName(AliasQualifiedNameSyntax node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.Alias.Identifier.ValueText != "global")
            return base.VisitAliasQualifiedName(node);
        var dotted = StaticDotted(node);
        if (dotted is null || !_renames.TryGetValue(dotted, out var full))
            return base.VisitAliasQualifiedName(node);
        Changed = true;
        if (node.Name is GenericNameSyntax generic && generic.TypeArgumentList.Arguments.Count != 0)
        {
            var preserved = WithPreservedExpressionArguments(SyntaxFactory.ParseName(full), generic);
            if (preserved is SimpleNameSyntax simple)
                return node.WithName(simple).WithTriviaFrom(node);
            return preserved.WithTriviaFrom(node);
        }

        if (SyntaxFactory.ParseName(full) is SimpleNameSyntax bare)
            return node.WithName(bare).WithTriviaFrom(node);
        return SyntaxFactory.ParseName(full).WithTriviaFrom(node);
    }

    /// <summary>Rewrites an unqualified documentation name that spells a moved type.</summary>
    /// <param name="node">The documentation name to inspect.</param>
    /// <returns>The rewritten name, or the base visit when nothing matched.</returns>
    public override SyntaxNode? VisitNameMemberCref(NameMemberCrefSyntax node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.Parameters is null && node.Name is NameSyntax name && ReplaceNamePrefix(name) is { } replaced)
        {
            Changed = true;
            return node.WithName(replaced).WithTriviaFrom(node);
        }

        return base.VisitNameMemberCref(node);
    }

    /// <summary>Rewrites a qualified documentation reference whose dotted form names a moved type.</summary>
    /// <param name="node">The qualified documentation reference to inspect.</param>
    /// <returns>The rewritten reference, or the base visit when nothing matched.</returns>
    public override SyntaxNode? VisitQualifiedCref(QualifiedCrefSyntax node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var container = StaticDotted(node.Container);
        string? member = node.Member is NameMemberCrefSyntax memberCref && memberCref.Parameters is null
            ? StaticDotted(memberCref.Name)
            : null;
        if (container is not null && member is not null && _renames.TryGetValue(container + "." + member, out var full))
        {
            var dot = full.LastIndexOf('.');
            var parent = dot < 0 ? full : full[..dot];
            Changed = true;
            return node.WithContainer(SyntaxFactory.ParseName(parent).WithTriviaFrom(node.Container));
        }

        return base.VisitQualifiedCref(node);
    }

    /// <summary>The rewritten name for a qualification matching a moved type, or null.</summary>
    /// <param name="node">The name whose dotted form to match.</param>
    /// <returns>The replacement name with generic arguments preserved, or null when unmatched.</returns>
    private NameSyntax? ReplaceNamePrefix(NameSyntax node)
    {
        var dotted = StaticDotted(node);
        if (dotted is not null && _renames.TryGetValue(dotted, out var full))
        {
            if (ContainsGlobalAlias(node))
                full = "global::" + full;
            var replacement = SyntaxFactory.ParseName(full);
            if (node is QualifiedNameSyntax qualified && qualified.Right is GenericNameSyntax generic)
                replacement = WithPreservedArguments(replacement, generic);
            else if (node is GenericNameSyntax bare)
                replacement = WithPreservedArguments(replacement, bare);
            return replacement;
        }

        if (node is QualifiedNameSyntax qualifiedName)
        {
            var left = ReplaceNamePrefix(qualifiedName.Left);
            if (left is not null)
                return qualifiedName.WithLeft(left);
        }

        return null;
    }

    /// <summary>True when the name passes through a <c>global::</c> qualification.</summary>
    /// <param name="node">The name whose left chain to inspect.</param>
    /// <returns>True when a global alias qualifies the name.</returns>
    private static bool ContainsGlobalAlias(NameSyntax node)
    {
        var current = node;
        while (current is QualifiedNameSyntax qualified)
            current = qualified.Left;
        return current is AliasQualifiedNameSyntax alias && alias.Alias.Identifier.ValueText == "global";
    }

    /// <summary>The member access with its namespace expression rewritten to a moved type, or null.</summary>
    /// <param name="node">The member access whose expression to match.</param>
    /// <returns>The access with the rewritten expression, or null when unmatched.</returns>
    private MemberAccessExpressionSyntax? ReplaceExpressionPrefix(MemberAccessExpressionSyntax node)
    {
        if (node.Expression is not (IdentifierNameSyntax or GenericNameSyntax or MemberAccessExpressionSyntax))
            return null;
        var dotted = ExpressionDotted(node.Expression);
        if (dotted is null || !_renames.TryGetValue(dotted, out var full))
            return null;
        ExpressionSyntax replacement = SyntaxFactory.ParseExpression(full);
        if (node.Expression is GenericNameSyntax generic)
            replacement = WithPreservedExpressionArguments(replacement, generic);
        else if (node.Expression is MemberAccessExpressionSyntax innerAccess && innerAccess.Name is GenericNameSyntax innerGeneric)
            replacement = WithPreservedExpressionArguments(replacement, innerGeneric);
        return node.WithExpression(replacement.WithTriviaFrom(node.Expression));
    }

    /// <summary>The replacement name with the generic arguments of the original rightmost name.</summary>
    /// <param name="parsed">The parsed new dotted name.</param>
    /// <param name="original">The original rightmost name carrying the arguments.</param>
    /// <returns>The new name carrying the original type arguments.</returns>
    private static NameSyntax WithPreservedArguments(NameSyntax parsed, SimpleNameSyntax original)
    {
        if (original is not GenericNameSyntax generic || generic.TypeArgumentList.Arguments.Count == 0)
            return parsed;
        if (parsed is QualifiedNameSyntax qualified && qualified.Right is IdentifierNameSyntax identifier)
            return qualified.WithRight(SyntaxFactory.GenericName(identifier.Identifier, generic.TypeArgumentList));
        if (parsed is IdentifierNameSyntax single)
            return SyntaxFactory.GenericName(single.Identifier, generic.TypeArgumentList);
        return parsed;
    }

    /// <summary>The replacement expression with the generic arguments of the original name.</summary>
    /// <param name="parsed">The parsed new dotted name.</param>
    /// <param name="original">The original generic name carrying the arguments.</param>
    /// <returns>The new expression carrying the original type arguments.</returns>
    private static ExpressionSyntax WithPreservedExpressionArguments(ExpressionSyntax parsed, SimpleNameSyntax original)
    {
        if (original is not GenericNameSyntax generic || generic.TypeArgumentList.Arguments.Count == 0)
            return parsed;
        if (parsed is MemberAccessExpressionSyntax access && access.Name is IdentifierNameSyntax accessIdentifier)
            return access.WithName(SyntaxFactory.GenericName(accessIdentifier.Identifier, generic.TypeArgumentList));
        if (parsed is QualifiedNameSyntax qualified && qualified.Right is IdentifierNameSyntax identifier)
            return qualified.WithRight(SyntaxFactory.GenericName(identifier.Identifier, generic.TypeArgumentList));
        if (parsed is IdentifierNameSyntax single)
            return SyntaxFactory.GenericName(single.Identifier, generic.TypeArgumentList);
        return parsed;
    }

    /// <summary>True when the name is part of a declared namespace name, which is never rewritten.</summary>
    /// <param name="node">The name to test.</param>
    /// <returns>True when an enclosing namespace declaration names it.</returns>
    private static bool IsNamespaceDeclarationName(SyntaxNode node)
    {
        foreach (var declaration in node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
        {
            if (declaration.Name.Span.Contains(node.Span))
                return true;
        }

        return false;
    }

    /// <summary>The dotted form of a type name, ignoring generic arguments, or null when not dotted.</summary>
    /// <param name="node">The type syntax to spell.</param>
    /// <returns>The dotted name, or null for predefined or pointer types.</returns>
    private static string? StaticDotted(TypeSyntax node)
    {
        switch (node)
        {
            case IdentifierNameSyntax identifier:
                return identifier.Identifier.ValueText;
            case GenericNameSyntax generic:
                return generic.Identifier.ValueText;
            case QualifiedNameSyntax qualified:
                var left = StaticDotted(qualified.Left);
                var right = StaticDotted(qualified.Right);
                return left is null || right is null ? null : left + "." + right;
            case AliasQualifiedNameSyntax alias:
                return alias.Alias.Identifier.ValueText == "global" ? StaticDotted(alias.Name) : null;
            default:
                return null;
        }
    }

    /// <summary>The dotted form of a value expression through member access, or null.</summary>
    /// <param name="node">The expression to spell.</param>
    /// <returns>The dotted name, or null when the expression is not a plain name chain.</returns>
    private static string? ExpressionDotted(ExpressionSyntax node)
    {
        switch (node)
        {
            case IdentifierNameSyntax identifier:
                return identifier.Identifier.ValueText;
            case GenericNameSyntax generic:
                return generic.Identifier.ValueText;
            case MemberAccessExpressionSyntax access:
                var left = ExpressionDotted(access.Expression);
                var right = access.Name is GenericNameSyntax genericName ? genericName.Identifier.ValueText : access.Name.Identifier.ValueText;
                if (right.Length == 0)
                    return null;
                return left is null ? null : left + "." + right;
            default:
                return null;
        }
    }
}
