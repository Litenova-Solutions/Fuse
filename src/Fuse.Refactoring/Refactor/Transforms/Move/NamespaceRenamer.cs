using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>Rewrites every namespace declaration of a compilation unit to one namespace, preserving file-scoped style.</summary>
internal sealed class NamespaceRenamer
{
    private readonly UsingDirectiveRewriter _usingRewriter;

    internal NamespaceRenamer(UsingDirectiveRewriter usingRewriter)
    {
        ArgumentNullException.ThrowIfNull(usingRewriter);
        _usingRewriter = usingRewriter;
    }

    /// <summary>The compilation unit with every namespace declaration renamed, preserving file-scoped style.</summary>
    /// <param name="root">The compilation unit to rewrite.</param>
    /// <param name="newNamespace">The namespace every declaration takes, or empty to unwrap to global scope.</param>
    /// <returns>The rewritten root, or the same instance when nothing changed.</returns>
    internal CompilationUnitSyntax WithRenamedNamespaces(CompilationUnitSyntax root, string newNamespace)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(newNamespace);
        var declarations = root.Members.OfType<BaseNamespaceDeclarationSyntax>().ToList();
        if (declarations.Count == 0)
            return newNamespace.Length == 0 || HasGlobalStatements(root) ? root : WrapInNamespace(root, newNamespace);
        if (newNamespace.Length == 0)
            return UnwrapNamespaces(root, declarations);
        var updated = root;
        foreach (var declaration in declarations)
        {
            var renamed = declaration.WithName(SyntaxFactory.ParseName(newNamespace).WithTriviaFrom(declaration.Name));
            updated = (CompilationUnitSyntax)updated.ReplaceNode(declaration, renamed);
        }

        return updated;
    }

    /// <summary>The compilation unit wrapped in a new file-scoped namespace declaration.</summary>
    /// <param name="root">The compilation unit in global scope.</param>
    /// <param name="newNamespace">The namespace wrapping the members.</param>
    /// <returns>The root with the namespace declaration prepended.</returns>
    private CompilationUnitSyntax WrapInNamespace(CompilationUnitSyntax root, string newNamespace)
    {
        if (root.Members.Count == 0)
            return root;
        var first = root.Members[0];
        var parsed = CSharpSyntaxTree.ParseText("namespace " + newNamespace + ";" + Environment.NewLine).GetCompilationUnitRoot();
        BaseNamespaceDeclarationSyntax? declaration = null;
        foreach (var member in parsed.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax namespaceDeclaration)
                declaration = namespaceDeclaration;
        }

        if (declaration is null)
            return root;
        declaration = declaration.WithLeadingTrivia(first.GetLeadingTrivia());
        var members = new List<MemberDeclarationSyntax> { declaration };
        if (first.WithoutLeadingTrivia() is MemberDeclarationSyntax bare)
            members.Add(bare);
        else
            members.Add(first);
        foreach (var member in root.Members.Skip(1))
            members.Add(member);
        return root.WithMembers(new SyntaxList<MemberDeclarationSyntax>(members));
    }

    /// <summary>The compilation unit with namespace declarations unwrapped to global scope.</summary>
    /// <param name="root">The compilation unit holding the declarations.</param>
    /// <param name="declarations">The namespace declarations to unwrap.</param>
    /// <returns>The root with declaration members spliced to the top level.</returns>
    private CompilationUnitSyntax UnwrapNamespaces(CompilationUnitSyntax root, List<BaseNamespaceDeclarationSyntax> declarations)
    {
        var updated = root;
        foreach (var usingDirective in declarations.SelectMany(d => d.Usings))
        {
            var name = usingDirective.Name?.ToString();
            if (name is not null && usingDirective.Alias is null
                && !usingDirective.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                && !usingDirective.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                updated = _usingRewriter.AddUsing(updated, name);
        }

        var members = new List<MemberDeclarationSyntax>();
        foreach (var member in root.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax declaration && declarations.Contains(declaration))
            {
                foreach (var inner in declaration.Members)
                    members.Add(inner);
            }
            else
            {
                members.Add(member);
            }
        }

        return updated.WithMembers(new SyntaxList<MemberDeclarationSyntax>(members));
    }

    /// <summary>True when the file holds top-level statements, which a namespace cannot wrap.</summary>
    /// <param name="root">The compilation unit to inspect.</param>
    /// <returns>True for global statements, which stay in global scope.</returns>
    private bool HasGlobalStatements(CompilationUnitSyntax root) =>
        root.Members.OfType<GlobalStatementSyntax>().Any();
}
