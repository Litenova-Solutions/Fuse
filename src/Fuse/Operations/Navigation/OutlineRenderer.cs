using System.Text;
using System.Text.Json;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Navigation;

/// <summary>
///     Renders an <see cref="OutlineReport"/> as the text an agent reads or as JSON. Skeleton mode prints the file,
///     its namespace, and each declaration indented under its type with its 1-based line number. Types mode prints one
///     line per declared type.
/// </summary>
internal static class OutlineRenderer
{
    /// <summary>The declaration kinds that declare a type, which are the only lines types mode prints.</summary>
    private static readonly string[] TypeKinds = ["class", "struct", "record", "interface", "enum", "delegate"];

    /// <summary>Whether a declaration kind that ends in a word such as <c>constructor</c> is a type kind.</summary>
    /// <param name="kind">The declaration kind, such as <c>class</c>, <c>record struct</c>, or <c>method</c>.</param>
    /// <returns>True when one word of <paramref name="kind"/> names a type.</returns>
    internal static bool IsTypeKind(string kind)
    {
        foreach (var word in kind.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var typeKind in TypeKinds)
            {
                if (string.Equals(word, typeKind, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Renders <paramref name="report"/> as JSON when <paramref name="json"/> is true, and as text otherwise.</summary>
    /// <param name="report">The outline the engine answered with.</param>
    /// <param name="json">True for the JSON report.</param>
    /// <returns>The rendered outline, which always exits clean.</returns>
    internal static OperationResult Render(OutlineReport report, bool json)
    {
        if (json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(report, ProtocolJson.Default.OutlineReport));
        return new OperationResult(Outcome.Clean, report.TypesOnly ? RenderTypes(report) : RenderSkeleton(report));
    }

    /// <summary>Renders the full skeleton: each file, its namespace, and every declaration with its line number.</summary>
    /// <param name="report">The outline the engine answered with.</param>
    /// <returns>The text, without a trailing newline.</returns>
    private static string RenderSkeleton(OutlineReport report)
    {
        var text = new StringBuilder();
        foreach (var file in report.Files)
        {
            if (text.Length > 0)
                text.Append('\n');
            text.Append("// ").Append(file.Path).Append('\n');
            if (file.Namespace is { Length: > 0 } namespaceName)
                text.Append("namespace ").Append(namespaceName).Append(";\n");
            AppendDeclarations(text, file.Declarations, 0);
        }

        return text.ToString().TrimEnd('\n');
    }

    /// <summary>Appends one declaration and its nested members, indented two spaces per level.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="declarations">The declarations to append in source order.</param>
    /// <param name="depth">How deeply the declarations nest, which sets the indentation.</param>
    private static void AppendDeclarations(StringBuilder text, OutlinedDeclaration[] declarations, int depth)
    {
        var indent = new string(' ', depth * 2);
        foreach (var declaration in declarations)
        {
            if (declaration.DocSummary is { Length: > 0 } docSummary)
                AppendDoc(text, docSummary, indent);
            text.Append($"L{declaration.Line}: {indent}");
            if (declaration.Attributes is { Length: > 0 } attributes)
                AppendAttributes(text, attributes);
            text.Append(declaration.Signature).Append('\n');
            if (declaration.Members is { Length: > 0 } members)
                AppendDeclarations(text, members, depth + 1);
        }
    }

    /// <summary>Appends the condensed XML doc summary on one line, prefixed with <c>///</c> unless it already is.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="docSummary">The condensed summary and specification tags.</param>
    /// <param name="indent">The indentation of the declaration the summary documents.</param>
    private static void AppendDoc(StringBuilder text, string docSummary, string indent)
    {
        var summary = docSummary.ReplaceLineEndings(" ").Trim();
        if (summary.Length == 0)
            return;
        text.Append(indent);
        if (!summary.StartsWith("///", StringComparison.Ordinal))
            text.Append("/// ");
        text.Append(summary).Append('\n');
    }

    /// <summary>Appends the attributes on the declaration's line, each inside brackets when it is not already.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="attributes">The attribute texts, without their surrounding brackets or with them.</param>
    private static void AppendAttributes(StringBuilder text, string[] attributes)
    {
        foreach (var attribute in attributes)
        {
            var trimmed = attribute.Trim();
            if (trimmed.Length == 0)
                continue;
            text.Append(trimmed.StartsWith('[') ? trimmed : $"[{trimmed}]").Append(' ');
        }
    }

    /// <summary>Renders the compact type index: one line per declared type across every matched file.</summary>
    /// <param name="report">The outline the engine answered with.</param>
    /// <returns>One line per type, without a trailing newline.</returns>
    private static string RenderTypes(OutlineReport report)
    {
        var text = new StringBuilder();
        foreach (var file in report.Files)
            AppendTypeLines(text, file, file.Declarations, "");
        return text.ToString();
    }

    /// <summary>Appends one line per type declared in <paramref name="declarations"/> and in their nested types.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="file">The file the declarations belong to, which supplies the path and namespace.</param>
    /// <param name="declarations">The declarations to index.</param>
    /// <param name="outer">The names of the enclosing types, joined with dots, or empty at the top level.</param>
    private static void AppendTypeLines(StringBuilder text, OutlinedFile file, OutlinedDeclaration[] declarations, string outer)
    {
        foreach (var declaration in declarations)
        {
            if (!IsTypeDeclaration(declaration))
                continue;
            var (line, name) = TypeLine(file, declaration, outer);
            if (line.Length == 0)
                continue;
            if (text.Length > 0)
                text.Append('\n');
            text.Append(line);
            if (declaration.Members is { Length: > 0 } members)
                AppendTypeLines(text, file, members, outer.Length > 0 ? $"{outer}.{name}" : name);
        }
    }

    /// <summary>Writes the type index line for one declaration and returns it with the type's own name.</summary>
    /// <param name="file">The file the declaration belongs to.</param>
    /// <param name="declaration">The type declaration.</param>
    /// <param name="outer">The enclosing type names, or empty at the top level.</param>
    /// <returns>The line to print, empty when the signature names no type, and the type's own name.</returns>
    private static (string Line, string Name) TypeLine(OutlinedFile file, OutlinedDeclaration declaration, string outer)
    {
        var signature = WithoutAttributes(declaration.Signature);
        var kindIndex = TypeKindIndex(signature, out var kind);
        if (kindIndex < 0)
            return ("", "");
        var (name, nameEnd) = ReadTypeName(signature, kindIndex, kind);
        if (name.Length == 0)
            return ("", "");
        var modifiers = Modifiers(signature, kindIndex);
        var subjectKind = SubjectKind(signature, kindIndex, kind);
        var subject = modifiers.Length > 0 ? $"{modifiers} {subjectKind}" : subjectKind;
        var typeName = outer.Length > 0 ? $"{outer}.{name}" : name;
        var qualified = file.Namespace is { Length: > 0 } namespaceName ? $"{namespaceName}.{typeName}" : typeName;
        var bases = BaseList(signature, nameEnd, kind);
        var line = $"{qualified} ({subject}, {file.Path}:{declaration.Line})";
        return bases.Length > 0 ? ($"{line} : {bases}", name) : (line, name);
    }

    /// <summary>Whether <paramref name="declaration"/> declares a type, which types mode prints and members do not.</summary>
    /// <param name="declaration">The declaration to test.</param>
    /// <returns>True for a class, record, struct, interface, enum, or delegate.</returns>
    private static bool IsTypeDeclaration(OutlinedDeclaration declaration) =>
        declaration.Kind.Length > 0 ? IsTypeKind(declaration.Kind) : TypeKindIndex(WithoutAttributes(declaration.Signature), out _) >= 0;

    /// <summary>The type keyword as the source writes it: a record keeps <c>class</c> or <c>struct</c> when it has one.</summary>
    /// <param name="signature">A declaration header with attributes already removed.</param>
    /// <param name="kindIndex">The offset of the type keyword.</param>
    /// <param name="kind">The type keyword found.</param>
    /// <returns>The keyword, such as <c>record struct</c>, or <paramref name="kind"/> unchanged.</returns>
    private static string SubjectKind(string signature, int kindIndex, string kind)
    {
        if (kind != "record")
            return kind;
        var after = SkipSpaces(signature, kindIndex + kind.Length);
        if (IsWordAt(signature, after, "class"))
            return "record class";
        if (IsWordAt(signature, after, "struct"))
            return "record struct";
        return kind;
    }

    /// <summary>The type name in <paramref name="signature"/> and the offset just past it, including generic parameters.</summary>
    /// <param name="signature">A declaration header with attributes already removed.</param>
    /// <param name="kindIndex">The offset of the type keyword.</param>
    /// <param name="kind">The type keyword.</param>
    /// <returns>The name, which is empty when the signature holds no identifier after the keyword.</returns>
    private static (string Name, int End) ReadTypeName(string signature, int kindIndex, string kind)
    {
        var start = SkipSpaces(signature, kindIndex + kind.Length);
        if (kind == "delegate")
            return DelegateName(signature, start);
        // A record is written record class or record struct; the name follows the second word.
        if (kind == "record" && IsWordAt(signature, start, "class"))
            start = SkipSpaces(signature, start + "class".Length);
        else if (kind == "record" && IsWordAt(signature, start, "struct"))
            start = SkipSpaces(signature, start + "struct".Length);
        var name = ReadIdentifier(signature, start);
        return (name, start + name.Length);
    }

    /// <summary>The delegate type's name, which follows the return type rather than the keyword.</summary>
    /// <param name="signature">A delegate declaration header.</param>
    /// <param name="start">The offset after the <c>delegate</c> keyword.</param>
    /// <returns>The name including its generic parameters, and the offset just past it.</returns>
    private static (string Name, int End) DelegateName(string signature, int start)
    {
        var open = signature.IndexOf('(', start);
        if (open < 0)
            return (ReadIdentifier(signature, start), start);
        var end = open;
        while (end > start && char.IsWhiteSpace(signature[end - 1]))
            end--;
        var i = end - 1;
        if (i >= start && signature[i] == '>')
        {
            var depth = 0;
            for (; i >= start; i--)
            {
                if (signature[i] == '>')
                    depth++;
                else if (signature[i] == '<')
                {
                    depth--;
                    if (depth == 0)
                    {
                        i--;
                        break;
                    }
                }
            }
        }

        while (i >= start && char.IsWhiteSpace(signature[i]))
            i--;
        while (i >= start && IsIdentifierChar(signature[i]))
            i--;
        return (signature[(i + 1)..end], end);
    }

    /// <summary>Reads the identifier at <paramref name="start"/>, including a generic parameter list.</summary>
    /// <param name="signature">The text to read.</param>
    /// <param name="start">The offset of the identifier's first character.</param>
    /// <returns>The identifier, or an empty string when none starts there.</returns>
    private static string ReadIdentifier(string signature, int start)
    {
        var i = start;
        if (i < signature.Length && signature[i] == '@')
            i++;
        while (i < signature.Length && IsIdentifierChar(signature[i]))
            i++;
        if (i < signature.Length && signature[i] == '<')
        {
            var depth = 0;
            for (; i < signature.Length; i++)
            {
                if (signature[i] == '<')
                    depth++;
                else if (signature[i] == '>')
                {
                    depth--;
                    if (depth == 0)
                    {
                        i++;
                        break;
                    }
                }
            }
        }

        return signature[start..i];
    }

    /// <summary>The type's base list, which follows the name and any primary constructor parameters.</summary>
    /// <param name="signature">A declaration header with attributes already removed.</param>
    /// <param name="nameEnd">The offset just past the type name.</param>
    /// <param name="kind">The type keyword.</param>
    /// <returns>The base list without its colon, or an empty string when the type has none.</returns>
    private static string BaseList(string signature, int nameEnd, string kind)
    {
        if (kind is "enum" or "delegate")
            return "";
        var i = SkipSpaces(signature, nameEnd);
        if (i < signature.Length && signature[i] == '(')
            i = SkipParentheses(signature, i);
        i = SkipSpaces(signature, i);
        if (i >= signature.Length || signature[i] != ':')
            return "";
        var start = i + 1;
        var depth = 0;
        var end = signature.Length;
        for (var j = start; j < signature.Length; j++)
        {
            var c = signature[j];
            if (c is '<' or '(' or '[')
            {
                depth++;
            }
            else if (c is '>' or ')' or ']')
            {
                depth--;
            }
            else if (depth == 0 && (c == '{' || c == ';'))
            {
                end = j;
                break;
            }
            else if (depth == 0 && c == 'w' && IsWordAt(signature, j, "where"))
            {
                end = j;
                break;
            }
        }

        return signature[start..end].Trim();
    }

    /// <summary>The modifiers written before the type keyword, without the accessibility words.</summary>
    /// <param name="signature">A declaration header with attributes already removed.</param>
    /// <param name="kindIndex">The offset of the type keyword.</param>
    /// <returns>The modifiers joined by spaces, or an empty string when every word is an accessibility word.</returns>
    private static string Modifiers(string signature, int kindIndex)
    {
        var kept = new List<string>();
        foreach (var word in signature[..kindIndex].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (word is not ("public" or "internal" or "protected" or "private" or "file"))
                kept.Add(word);
        }

        return string.Join(' ', kept);
    }

    /// <summary>The offset of the earliest type keyword in <paramref name="signature"/>, or -1 when none appears.</summary>
    /// <param name="signature">A declaration header with attributes already removed.</param>
    /// <param name="kind">The type keyword found.</param>
    /// <returns>The offset of the keyword, or -1.</returns>
    private static int TypeKindIndex(string signature, out string kind)
    {
        var best = -1;
        kind = "";
        foreach (var candidate in TypeKinds)
        {
            var index = FindWord(signature, candidate, 0);
            if (index >= 0 && (best < 0 || index < best))
            {
                best = index;
                kind = candidate;
            }
        }

        return best;
    }

    /// <summary>The declaration header without the attributes written before it.</summary>
    /// <param name="signature">The signature as the engine wrote it.</param>
    /// <returns>The signature starting at the first word after any attribute lists.</returns>
    private static string WithoutAttributes(string signature)
    {
        var text = signature.Trim();
        while (text.StartsWith('['))
        {
            var depth = 0;
            var end = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '[')
                {
                    depth++;
                }
                else if (text[i] == ']')
                {
                    depth--;
                    if (depth == 0)
                    {
                        end = i + 1;
                        break;
                    }
                }
            }

            if (end == 0)
                break;
            text = text[end..].TrimStart();
        }

        return text;
    }

    /// <summary>The offset of <paramref name="word"/> in <paramref name="text"/> at or after <paramref name="start"/>, when it is a whole word.</summary>
    /// <param name="text">The text to search.</param>
    /// <param name="word">The word to find.</param>
    /// <param name="start">The offset to search from.</param>
    /// <returns>The offset found, or -1.</returns>
    private static int FindWord(string text, string word, int start)
    {
        for (var i = start; i + word.Length <= text.Length; i++)
        {
            if (string.CompareOrdinal(text, i, word, 0, word.Length) != 0)
                continue;
            var before = i == 0 || !IsIdentifierChar(text[i - 1]);
            var after = i + word.Length == text.Length || !IsIdentifierChar(text[i + word.Length]);
            if (before && after)
                return i;
        }

        return -1;
    }

    /// <summary>Whether <paramref name="word"/> appears at <paramref name="index"/> in <paramref name="text"/> as a whole word.</summary>
    /// <param name="text">The text to test.</param>
    /// <param name="index">The offset to test.</param>
    /// <param name="word">The word expected.</param>
    /// <returns>True when the word starts there and ends on a word boundary.</returns>
    private static bool IsWordAt(string text, int index, string word) =>
        index >= 0 && index + word.Length <= text.Length
        && string.CompareOrdinal(text, index, word, 0, word.Length) == 0
        && (index == 0 || !IsIdentifierChar(text[index - 1]))
        && (index + word.Length == text.Length || !IsIdentifierChar(text[index + word.Length]));

    /// <summary>The first offset at or after <paramref name="start"/> that is not a space.</summary>
    /// <param name="text">The text to scan.</param>
    /// <param name="start">The offset to scan from.</param>
    /// <returns>The offset of the first non-space character, or the text's length.</returns>
    private static int SkipSpaces(string text, int start)
    {
        var i = start;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
            i++;
        return i;
    }

    /// <summary>The offset just past the parenthesis group that starts at <paramref name="start"/>.</summary>
    /// <param name="text">The text to scan.</param>
    /// <param name="start">The offset of the opening parenthesis.</param>
    /// <returns>The offset after the matching closing parenthesis, or the text's length.</returns>
    private static int SkipParentheses(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '(')
                depth++;
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0)
                    return i + 1;
            }
        }

        return text.Length;
    }

    /// <summary>Whether <paramref name="c"/> continues an identifier or decorates one.</summary>
    /// <param name="c">The character to test.</param>
    /// <returns>True for a letter, digit, underscore, or <c>@</c>.</returns>
    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@';
}
