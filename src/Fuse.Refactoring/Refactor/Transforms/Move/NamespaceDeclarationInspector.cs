using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>Reads declared namespaces, declared types, and the namespaces bound names resolved to in one C# file.</summary>
internal sealed class NamespaceDeclarationInspector
{
    /// <summary>The declared namespace of the file: the first declaration name, or empty for global scope.</summary>
    /// <param name="root">The compilation unit to read.</param>
    /// <returns>The declared namespace, or empty when the file declares none.</returns>
    internal string DeclaredNamespace(CompilationUnitSyntax root)
    {
        ArgumentNullException.ThrowIfNull(root);
        foreach (var member in root.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax declaration)
                return declaration.Name.ToString();
        }

        return string.Empty;
    }

    /// <summary>True when code in the document namespace reaches the target namespace without a using.</summary>
    /// <param name="documentNamespace">The namespace declaring the reference, or empty for global scope.</param>
    /// <param name="targetNamespace">The namespace of the referenced type, or empty for global scope.</param>
    /// <returns>True for the same namespace, a parent prefix, or a global target.</returns>
    internal bool IsInNamespaceScope(string documentNamespace, string targetNamespace)
    {
        ArgumentNullException.ThrowIfNull(documentNamespace);
        ArgumentNullException.ThrowIfNull(targetNamespace);
        if (targetNamespace.Length == 0)
            return true;
        return string.Equals(documentNamespace, targetNamespace, StringComparison.Ordinal)
            || documentNamespace.StartsWith(targetNamespace + ".", StringComparison.Ordinal);
    }

    /// <summary>The dotted full name of a named type: its namespace plus each nesting type name.</summary>
    /// <param name="type">The named type to spell.</param>
    /// <returns>The dotted name as code spells it, without generic arity.</returns>
    internal string DottedFullName(INamedTypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var nesting = new Stack<string>();
        var current = type;
        while (current is not null)
        {
            nesting.Push(current.Name);
            current = current.ContainingType;
        }

        var ns = type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString();
        return ns.Length == 0 ? string.Join('.', nesting) : ns + "." + string.Join('.', nesting);
    }

    /// <summary>Every named type the file declares: top-level and nested, with dotted names and namespaces.</summary>
    /// <param name="model">The semantic model binding the file.</param>
    /// <param name="root">The compilation unit to scan.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>One entry per declared named type, deduplicated across partial parts.</returns>
    internal IReadOnlyList<(INamedTypeSymbol Symbol, string FullName, string Namespace)> DeclaredTypes(
        SemanticModel model,
        CompilationUnitSyntax root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(root);
        var declared = new List<(INamedTypeSymbol Symbol, string FullName, string Namespace)>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var node in root.DescendantNodes())
        {
            if (node is not BaseTypeDeclarationSyntax && node is not DelegateDeclarationSyntax)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (model.GetDeclaredSymbol(node, cancellationToken) is not INamedTypeSymbol type || !seen.Add(type))
                continue;
            var ns = type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString();
            declared.Add((type, DottedFullName(type), ns));
        }

        return declared;
    }

    /// <summary>Each simple name bound in the file with the namespaces its symbols live in.</summary>
    /// <param name="model">The semantic model binding the file before the namespace change.</param>
    /// <param name="root">The compilation unit to scan.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>Simple names to the namespaces they resolved to, for breakage detection.</returns>
    internal IReadOnlyDictionary<string, HashSet<string>> BindingNamespaces(
        SemanticModel model,
        CompilationUnitSyntax root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(root);
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes())
        {
            if (node is not IdentifierNameSyntax && node is not GenericNameSyntax)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Ancestors().OfType<UsingDirectiveSyntax>().Any())
                continue;
            var text = node is IdentifierNameSyntax identifier ? identifier.Identifier.ValueText : ((GenericNameSyntax)node).Identifier.ValueText;
            if (text.Length == 0)
                continue;
            var ns = BoundNamespace(model, node, cancellationToken);
            if (ns is null)
                continue;
            if (!map.TryGetValue(text, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                map[text] = set;
            }

            set.Add(ns);
        }

        return map;
    }

    /// <summary>The namespace a bound name lives in: its type, extension container, or namespace itself.</summary>
    /// <param name="model">The semantic model binding the file.</param>
    /// <param name="node">The bound name node.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The dotted namespace, or null when the name binds to nothing namespaced.</returns>
    private string? BoundNamespace(SemanticModel model, SyntaxNode node, CancellationToken cancellationToken)
    {
        var symbol = model.GetSymbolInfo(node, cancellationToken).Symbol;
        string? ns = symbol switch
        {
            INamedTypeSymbol named => named.ContainingNamespace.IsGlobalNamespace ? null : named.ContainingNamespace.ToDisplayString(),
            IMethodSymbol method when method.IsExtensionMethod && method.ContainingType is not null
                => method.ContainingType.ContainingNamespace.IsGlobalNamespace ? null : method.ContainingType.ContainingNamespace.ToDisplayString(),
            INamespaceSymbol space => space.IsGlobalNamespace ? null : space.ToDisplayString(),
            _ => null,
        };
        return ns;
    }
}
