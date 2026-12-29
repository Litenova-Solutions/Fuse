using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation.Outline;

/// <summary>Formats declaration signatures and header text for the outline: signature words, accessor shapes, keywords, and one-line text.</summary>
internal sealed class OutlineSignatureText
{
    /// <summary>Creates a signature formatter. Formatting is stateless, so one value serves every outline.</summary>
    public OutlineSignatureText()
    {
    }

    /// <summary>The declaration kind word: class, record, struct, interface, enum, delegate, or extension.</summary>
    internal static string KindOf(BaseTypeDeclarationSyntax type) => type switch
    {
        RecordDeclarationSyntax => "record",
        ClassDeclarationSyntax => "class",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        ExtensionBlockDeclarationSyntax => "extension",
        _ => "type",
    };

    /// <summary>The type keyword as written: class, record, record class, record struct, struct, interface, enum, or extension.</summary>
    internal static string TypeKeyword(BaseTypeDeclarationSyntax type) => type switch
    {
        RecordDeclarationSyntax record => record.ClassOrStructKeyword.Text.Length == 0 ? "record" : "record " + record.ClassOrStructKeyword.Text,
        ClassDeclarationSyntax => "class",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        ExtensionBlockDeclarationSyntax => "extension",
        _ => "type",
    };

    /// <summary>The signature words joined with single spaces: modifiers, keyword, return type, name, generics, parameters, base list, and constraints.</summary>
    internal static string Signature(
        string modifiers,
        string keyword,
        string returns,
        string name,
        TypeParameterListSyntax? typeParameters,
        BaseParameterListSyntax? parameters,
        BaseListSyntax? bases,
        IEnumerable<TypeParameterConstraintClauseSyntax> constraints)
    {
        var parts = new List<string>();
        if (modifiers.Length > 0)
            parts.Add(modifiers);
        if (keyword.Length > 0)
            parts.Add(keyword);
        if (returns.Length > 0)
            parts.Add(returns);
        var target = name;
        if (typeParameters is not null)
            target += SingleLine(typeParameters.ToString());
        if (parameters is not null)
            target += SingleLine(parameters.ToString());
        if (target.Length > 0)
            parts.Add(target);
        if (bases is not null)
            parts.Add(SingleLine(bases.ToString()));
        foreach (var constraint in constraints)
            parts.Add(SingleLine(constraint.ToString()));
        return string.Join(" ", parts);
    }

    /// <summary>The accessor shape of a property, indexer, or custom event: <c>{ get; }</c> or <c>{ get; private set; }</c>.</summary>
    internal static string AccessorShape(AccessorListSyntax? accessors)
    {
        if (accessors is null)
            return "{ get; }";
        var shapes = new List<string>();
        foreach (var accessor in accessors.Accessors)
        {
            var head = Flat(accessor.Modifiers);
            shapes.Add((head.Length == 0 ? "" : head + " ") + accessor.Keyword.Text + ";");
        }

        return "{ " + string.Join(" ", shapes) + " }";
    }

    /// <summary>The 1-based line number of <paramref name="node"/>'s declaration header (past any attribute lists) in <paramref name="tree"/>.</summary>
    internal static int LineOf(SyntaxTree tree, SyntaxNode node)
    {
        var span = node is MemberDeclarationSyntax { AttributeLists.Count: > 0 } member
            ? member.AttributeLists[^1].GetLastToken().GetNextToken().Span
            : node.Span;
        return tree.GetLineSpan(span).StartLinePosition.Line + 1;
    }

    /// <summary>An explicit interface qualifier as written, with a trailing dot, or empty.</summary>
    internal static string Explicit(ExplicitInterfaceSpecifierSyntax? specifier) =>
        specifier is null ? "" : SingleLine(specifier.ToString());

    /// <summary>A checked operator marker, or empty.</summary>
    internal static string Checked(SyntaxToken keyword) =>
        keyword.IsKind(SyntaxKind.CheckedKeyword) ? "checked " : "";

    /// <summary>A namespace name with its trivia removed, <c>A.B</c> however it is spaced.</summary>
    internal static string Dotted(NameSyntax name) =>
        string.Concat(name.DescendantTokens().Select(t => t.Text));

    /// <summary>The node's tokens separated by single spaces.</summary>
    internal static string Flat(SyntaxNode? node)
    {
        if (node is null)
            return "";
        var builder = new StringBuilder();
        foreach (var token in node.DescendantTokens())
        {
            if (builder.Length > 0)
                builder.Append(' ');
            builder.Append(token.Text);
        }

        return builder.ToString();
    }

    /// <summary>Modifiers separated by single spaces.</summary>
    internal static string Flat(SyntaxTokenList tokens) =>
        string.Join(" ", tokens.Select(t => t.Text));

    /// <summary><paramref name="text"/> on one line: every whitespace run reads as one space, with no leading or trailing space.</summary>
    internal static string SingleLine(string text)
    {
        if (text.Length == 0)
            return text;
        var clean = text[0] != ' ' && text[^1] != ' ';
        if (clean)
        {
            var prevSpace = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c is '\t' or '\r' or '\n')
                {
                    clean = false;
                    break;
                }

                if (c == ' ')
                {
                    if (prevSpace)
                    {
                        clean = false;
                        break;
                    }

                    prevSpace = true;
                }
                else
                {
                    prevSpace = false;
                }
            }
        }

        if (clean)
            return text;
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
            {
                pendingSpace = true;
            }
            else
            {
                if (pendingSpace && builder.Length > 0)
                    builder.Append(' ');
                pendingSpace = false;
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
