using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Testing.Selection;

/// <summary>Strips every body, leaving the header: signature, constraints, attributes and accessor kinds.</summary>
internal sealed class DeclarationHeaderRewriter : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node) =>
        base.VisitMethodDeclaration(node) is MethodDeclarationSyntax visited
            ? visited.WithBody(null).WithExpressionBody(null).WithSemicolonToken(default)
            : null;

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node) =>
        base.VisitConstructorDeclaration(node) is ConstructorDeclarationSyntax visited
            ? visited.WithBody(null).WithExpressionBody(null).WithSemicolonToken(default)
            : null;

    public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node) =>
        base.VisitOperatorDeclaration(node) is OperatorDeclarationSyntax visited
            ? visited.WithBody(null).WithExpressionBody(null).WithSemicolonToken(default)
            : null;

    public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node) =>
        base.VisitConversionOperatorDeclaration(node) is ConversionOperatorDeclarationSyntax visited
            ? visited.WithBody(null).WithExpressionBody(null).WithSemicolonToken(default)
            : null;

    public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node) =>
        base.VisitPropertyDeclaration(node) is PropertyDeclarationSyntax visited
            ? visited.WithExpressionBody(null).WithSemicolonToken(default)
            : null;

    public override SyntaxNode? VisitIndexerDeclaration(IndexerDeclarationSyntax node) =>
        base.VisitIndexerDeclaration(node) is IndexerDeclarationSyntax visited
            ? visited.WithExpressionBody(null).WithSemicolonToken(default)
            : null;

    public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node) =>
        base.VisitAccessorDeclaration(node) is AccessorDeclarationSyntax visited
            ? visited.WithBody(null).WithExpressionBody(null).WithSemicolonToken(default)
            : null;
}
