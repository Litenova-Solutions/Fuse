using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>Adds the usings a moved file needs for references its namespace change broke, from the pre-move bindings.</summary>
internal sealed class SiblingReferencePreserver
{
    private readonly UsingDirectiveRewriter _usingRewriter;

    internal SiblingReferencePreserver(UsingDirectiveRewriter usingRewriter)
    {
        ArgumentNullException.ThrowIfNull(usingRewriter);
        _usingRewriter = usingRewriter;
    }

    /// <summary>The moved file with sibling usings added for references the namespace change broke.</summary>
    /// <param name="document">The moved file after its namespace was rewritten.</param>
    /// <param name="preMove">Simple names to the namespaces they resolved to before the move.</param>
    /// <param name="newNamespace">The namespace the file declares now.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The file with a using per broken reference, or the same document when nothing broke.</returns>
    internal async Task<Document> PreserveSiblingReferencesAsync(
        Document document,
        IReadOnlyDictionary<string, HashSet<string>> preMove,
        string newNamespace,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(preMove);
        ArgumentNullException.ThrowIfNull(newNamespace);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var syntax = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (model is null || syntax is not CompilationUnitSyntax root)
            return document;
        var failing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var diagnostic in model.GetDiagnostics(cancellationToken: cancellationToken))
        {
            if (!string.Equals(diagnostic.Id, "CS0246", StringComparison.Ordinal)
                && !string.Equals(diagnostic.Id, "CS0103", StringComparison.Ordinal)
                && !string.Equals(diagnostic.Id, "CS0234", StringComparison.Ordinal)
                && !string.Equals(diagnostic.Id, "CS1061", StringComparison.Ordinal))
                continue;
            var text = syntax.FindToken(diagnostic.Location.SourceSpan.Start).ValueText;
            if (text.Length != 0)
                failing.Add(text);
        }

        if (failing.Count == 0)
            return document;
        var updated = root;
        foreach (var name in failing.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!preMove.TryGetValue(name, out var namespaces))
                continue;
            var qualified = IsQualifiedLeft(root, name);
            foreach (var ns in namespaces.OrderBy(n => n, StringComparer.Ordinal))
            {
                var required = qualified && ns.Contains('.') ? ns[..ns.LastIndexOf('.')] : ns;
                if (required.Length == 0
                    || string.Equals(required, newNamespace, StringComparison.Ordinal)
                    || newNamespace.StartsWith(required + ".", StringComparison.Ordinal))
                    continue;
                updated = _usingRewriter.AddUsing(updated, required);
            }
        }

        return ReferenceEquals(updated, root) ? document : document.WithSyntaxRoot(updated);
    }

    /// <summary>True when the identifier is the left part of a qualified name in the updated file.</summary>
    /// <param name="root">The compilation unit holding the identifier.</param>
    /// <param name="name">The failing identifier text.</param>
    /// <returns>True when a qualified name starts with the identifier.</returns>
    private bool IsQualifiedLeft(CompilationUnitSyntax root, string name)
    {
        foreach (var identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!string.Equals(identifier.Identifier.ValueText, name, StringComparison.Ordinal))
                continue;
            if (identifier.Parent is QualifiedNameSyntax qualified && qualified.Left == identifier)
                return true;
        }

        return false;
    }
}
