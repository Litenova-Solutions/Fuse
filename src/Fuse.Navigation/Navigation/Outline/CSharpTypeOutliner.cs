using Fuse.Navigation.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation.Outline;

/// <summary>Outlines the types of one syntax tree: namespaces, type declarations with their nested types and members, and top-level delegates.</summary>
internal sealed class CSharpTypeOutliner
{
    /// <summary>Creates a type outliner. Outlining holds no state, so one value serves every file.</summary>
    public CSharpTypeOutliner()
    {
    }

    /// <summary>The outline of the one file <paramref name="tree"/> parses.</summary>
    internal static OutlinedFileResult OutlineTree(RepoPath file, SyntaxTree tree, bool typesOnly, CancellationToken cancellationToken)
    {
        var compilationRoot = tree.GetCompilationUnitRoot(cancellationToken);
        string? primary = null;
        var declarations = new List<OutlinedDeclarationResult>();
        foreach (var member in compilationRoot.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax ns)
            {
                primary ??= OutlineSignatureText.Dotted(ns.Name);
                foreach (var nested in ns.Members)
                    AddDeclaration(nested, tree, typesOnly, declarations);
                continue;
            }

            AddDeclaration(member, tree, typesOnly, declarations);
        }

        return new OutlinedFileResult(file, primary, declarations);
    }

    /// <summary>How many declared types the outline holds, counting nested types but not extension blocks.</summary>
    internal static int CountTypes(IReadOnlyList<OutlinedDeclarationResult> declarations)
    {
        var count = 0;
        foreach (var declaration in declarations)
        {
            if (declaration.Kind is "class" or "record" or "struct" or "interface" or "enum" or "delegate")
                count++;
            count += CountTypes(declaration.Members);
        }

        return count;
    }

    /// <summary>Adds the outline of a top-level declaration; anything that declares no surface is skipped.</summary>
    private static void AddDeclaration(MemberDeclarationSyntax member, SyntaxTree tree, bool typesOnly, List<OutlinedDeclarationResult> into)
    {
        var outlined = member switch
        {
            BaseTypeDeclarationSyntax type => OutlineType(type, tree, typesOnly),
            DelegateDeclarationSyntax delegateDeclaration => CSharpMemberOutliner.OutlineDelegate(delegateDeclaration, tree, typesOnly),
            _ => null,
        };
        if (outlined is not null)
            into.Add(outlined);
    }

    /// <summary>The outline of a type and, except in types-only mode, the members declared in its body.</summary>
    private static OutlinedDeclarationResult OutlineType(BaseTypeDeclarationSyntax type, SyntaxTree tree, bool typesOnly)
    {
        var members = new List<OutlinedDeclarationResult>();
        if (typesOnly)
        {
            if (type is TypeDeclarationSyntax nestedOwner)
            {
                foreach (var member in nestedOwner.Members)
                {
                    if (member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
                        AddDeclaration(member, tree, typesOnly: true, members);
                }
            }
        }
        else if (type is EnumDeclarationSyntax enumDeclaration)
        {
            foreach (var member in enumDeclaration.Members)
                CSharpMemberOutliner.AddMember(member, tree, members);
        }
        else if (type is TypeDeclarationSyntax typeDeclaration)
        {
            foreach (var member in typeDeclaration.Members)
            {
                if (member is BaseTypeDeclarationSyntax nested)
                    members.Add(OutlineType(nested, tree, typesOnly: false));
                else
                    CSharpMemberOutliner.AddMember(member, tree, members);
            }
        }

        string signature;
        if (type is ExtensionBlockDeclarationSyntax extension)
        {
            signature = OutlineSignatureText.Signature(OutlineSignatureText.Flat(extension.Modifiers), "extension", "", "", null, extension.ParameterList, null, []);
        }
        else if (type is TypeDeclarationSyntax typeDeclaration)
        {
            signature = OutlineSignatureText.Signature(OutlineSignatureText.Flat(type.Modifiers), OutlineSignatureText.TypeKeyword(type), "", type.Identifier.Text, typeDeclaration.TypeParameterList, typeDeclaration.ParameterList, type.BaseList, typeDeclaration.ConstraintClauses);
        }
        else
        {
            signature = OutlineSignatureText.Signature(OutlineSignatureText.Flat(type.Modifiers), OutlineSignatureText.TypeKeyword(type), "", type.Identifier.Text, null, null, type.BaseList, []);
        }

        return new OutlinedDeclarationResult(
            OutlineSignatureText.KindOf(type),
            signature,
            OutlineSignatureText.LineOf(tree, type),
            typesOnly ? null : DeclarationDocCommentReader.DocSummaryOf(type),
            typesOnly ? [] : DeclarationDocCommentReader.AttributesOf(type),
            members);
    }
}
