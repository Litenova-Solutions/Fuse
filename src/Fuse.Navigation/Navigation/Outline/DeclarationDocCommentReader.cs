using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation.Outline;

/// <summary>Reads doc summaries and attributes off declaration syntax for the outline.</summary>
internal sealed class DeclarationDocCommentReader
{
    /// <summary>Creates a doc comment reader. Reading is stateless, so one value serves every declaration.</summary>
    public DeclarationDocCommentReader()
    {
    }

    /// <summary>The attributes on a declaration, one <c>[Name(args)]</c> string per attribute.</summary>
    internal static List<string> AttributesOf(MemberDeclarationSyntax member)
    {
        var attributes = new List<string>();
        foreach (var list in member.AttributeLists)
        {
            foreach (var attribute in list.Attributes)
                attributes.Add("[" + OutlineSignatureText.SingleLine(attribute.ToString()) + "]");
        }

        return attributes;
    }

    /// <summary>The condensed XML doc summary and specification tags of a declaration, or null when it has none.</summary>
    internal static string? DocSummaryOf(SyntaxNode node)
    {
        foreach (var trivia in node.GetLeadingTrivia())
        {
            if (trivia.GetStructure() is not DocumentationCommentTriviaSyntax comment)
                continue;
            var parts = new List<string>();
            foreach (var content in comment.Content)
            {
                if (content is not XmlElementSyntax element || element.StartTag is null)
                    continue;
                var tag = OutlineSignatureText.SingleLine(element.StartTag.Name.ToString());
                if (tag is not ("summary" or "implements" or "follows"))
                    continue;
                var text = OutlineSignatureText.SingleLine(string.Concat(element.Content.OfType<XmlTextSyntax>().SelectMany(t => t.TextTokens).Select(t => t.Text)));
                if (text.Length == 0)
                    continue;
                parts.Add(tag == "summary" ? text : "<" + tag + "> " + text);
            }

            return parts.Count == 0 ? null : string.Join(" ", parts);
        }

        return null;
    }
}
