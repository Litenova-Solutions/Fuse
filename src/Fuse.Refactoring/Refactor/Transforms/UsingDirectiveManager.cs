using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>Compatibility delegator for <see cref="UsingDirectiveRewriter"/>; new code uses a rewriter instance.</summary>
internal static class UsingDirectiveManager
{
    /// <summary>Delegates to <see cref="UsingDirectiveRewriter.AddUsing"/>.</summary>
    /// <param name="root">The compilation unit to extend.</param>
    /// <param name="namespaceName">Dotted namespace to import, such as <c>System.Text</c>.</param>
    /// <returns>The compilation unit with the new using directive, or the same instance when unchanged.</returns>
    internal static CompilationUnitSyntax AddUsing(CompilationUnitSyntax root, string namespaceName) =>
        new UsingDirectiveRewriter().AddUsing(root, namespaceName);

    /// <summary>Delegates to <see cref="UsingDirectiveRewriter.RemoveUnusedUsingsAsync"/>.</summary>
    /// <param name="document">The document to prune.</param>
    /// <param name="candidateNamespaces">Only usings that name one of these namespaces are considered, or every non-global using when null.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The document with the verified-unused usings removed, or the same document when unchanged.</returns>
    internal static Task<Document> RemoveUnusedUsingsAsync(Document document, IReadOnlySet<string>? candidateNamespaces, CancellationToken cancellationToken) =>
        new UsingDirectiveRewriter().RemoveUnusedUsingsAsync(document, candidateNamespaces, cancellationToken);
}
