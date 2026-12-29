
using System.Text;
namespace Fuse.Contracts;

/// <summary>
///     Reads YAML scalars for OpenAPI documents: comments, mapping keys, quoted and flow scalars.
/// </summary>
internal sealed class YamlScalarReader
{
    /// <summary>Creates a YAML scalar reader.</summary>
    public YamlScalarReader()
    {
    }

    internal string StripComment(string line)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < line.Length; i++)
        {
            var character = line[i];
            if (character == '\'' && !inDouble)
                inSingle = !inSingle;
            else if (character == '"' && !inSingle)
                inDouble = !inDouble;
            else if (character == '#' && !inSingle && !inDouble && (i == 0 || line[i - 1] is ' ' or '\t'))
                return line[..i];
        }

        return line;
    }

    internal bool TrySplitKey(string text, out string key, out string value)
    {
        key = "";
        value = "";
        var inSingle = false;
        var inDouble = false;
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (character == '\'' && !inDouble && depth == 0)
                inSingle = !inSingle;
            else if (character == '"' && !inSingle && depth == 0)
                inDouble = !inDouble;
            else if (!inSingle && !inDouble)
            {
                if (character is '[' or '{')
                    depth++;
                else if (character is ']' or '}')
                    depth--;
                else if (character == ':' && depth == 0 && (i + 1 >= text.Length || text[i + 1] == ' '))
                {
                    key = UnquoteYaml(text[..i].Trim());
                    value = i + 1 < text.Length ? text[(i + 1)..].Trim() : "";
                    return key.Length > 0;
                }
            }
        }

        return false;
    }

    internal object? ParseScalar(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            var inner = trimmed[1..^1].Trim();
            if (inner.Length == 0)
                return new List<object?>();
            return SplitFlow(inner).Select(ParseScalar).ToList();
        }

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            var inner = trimmed[1..^1].Trim();
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (inner.Length > 0)
            {
                foreach (var part in SplitFlow(inner))
                {
                    if (TrySplitKey(part.Trim(), out var key, out var value))
                        map[key] = ParseScalar(value);
                }
            }

            return map;
        }

        return UnquoteYaml(trimmed);
    }

    private List<string> SplitFlow(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var inSingle = false;
        var inDouble = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (character == '\'' && !inDouble)
                inSingle = !inSingle;
            else if (character == '"' && !inSingle)
                inDouble = !inDouble;
            else if (!inSingle && !inDouble)
            {
                if (character is '[' or '{')
                    depth++;
                else if (character is ']' or '}')
                    depth--;
                else if (character == ',' && depth == 0)
                {
                    parts.Add(text[start..i]);
                    start = i + 1;
                }
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    private string UnquoteYaml(string text)
    {
        if (text.Length >= 2 && text[0] == '\'' && text[^1] == '\'')
            return text[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            return UnescapeYamlDoubleQuoted(text[1..^1]);

        return text;
    }

    private string UnescapeYamlDoubleQuoted(string text)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                var escaped = text[++i];
                builder.Append(escaped switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => escaped,
                });
            }
            else
            {
                builder.Append(text[i]);
            }
        }

        return builder.ToString();
    }
}

