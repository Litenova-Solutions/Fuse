namespace Fuse.Navigation.Decompilation;

/// <summary>Finds a type or member declaration line inside decompiled C# text, as 0-based line and column.</summary>
internal sealed class DecompiledSymbolLocator
{
    /// <summary>Words that open a type declaration line.</summary>
    private static readonly string[] TypeKeywords = ["class", "struct", "interface", "enum", "record", "delegate"];

    /// <summary>Creates a decompiled text locator. Locating is stateless, so one value serves every lookup.</summary>
    public DecompiledSymbolLocator()
    {
    }

    /// <summary>
    ///     Finds the declaration of <paramref name="memberName"/> inside the type <paramref name="typeName"/> in
    ///     <paramref name="text"/>, or the type declaration itself when <paramref name="memberName"/> is null.
    /// </summary>
    /// <returns>True when a type declaration line was found; line and column are then 0-based.</returns>
    internal static bool TryFind(string text, string typeName, string? memberName, out int line, out int column)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(typeName);
        line = 0;
        column = 0;
        var lines = text.Split('\n');
        var typeLine = -1;
        var typeColumn = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var candidate = lines[i].TrimEnd('\r');
            var at = IndexOfWord(candidate, typeName, 0);
            if (at < 0)
                continue;
            if (!TypeKeywords.Any(keyword => IndexOfWord(candidate, keyword, 0) >= 0))
                continue;
            typeLine = i;
            typeColumn = at;
            break;
        }

        if (typeLine < 0)
            return false;
        if (string.IsNullOrEmpty(memberName))
        {
            line = typeLine;
            column = typeColumn;
            return true;
        }

        for (var i = typeLine + 1; i < lines.Length; i++)
        {
            var candidate = lines[i].TrimEnd('\r');
            var at = IndexOfWord(candidate, memberName, 0);
            if (at < 0)
                continue;
            if (!IsDeclarationFollow(candidate, at + memberName.Length))
                continue;
            line = i;
            column = at;
            return true;
        }

        line = typeLine;
        column = typeColumn;
        return true;
    }

    /// <summary>The index of <paramref name="word"/> in <paramref name="line"/> as a whole word at or after <paramref name="start"/>, or -1.</summary>
    private static int IndexOfWord(string line, string word, int start)
    {
        var at = start;
        while (at <= line.Length - word.Length)
        {
            at = line.IndexOf(word, at, StringComparison.Ordinal);
            if (at < 0)
                return -1;
            var beforeOk = at == 0 || !IsNameChar(line[at - 1]);
            var afterIndex = at + word.Length;
            var afterOk = afterIndex >= line.Length || !IsNameChar(line[afterIndex]);
            if (beforeOk && afterOk)
                return at;
            at++;
        }

        return -1;
    }

    /// <summary>True when the text after a member name opens a parameter list, accessor list, or declaration end.</summary>
    private static bool IsDeclarationFollow(string line, int afterName)
    {
        var i = afterName;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
            i++;
        return i >= line.Length || line[i] is '(' or '{' or ';' or '=' or ':' or ',' or '>';
    }

    /// <summary>True for characters that continue an identifier.</summary>
    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
