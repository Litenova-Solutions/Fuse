using System.Text;
namespace Fuse.Contracts;

/// <summary>
///     Converts a block-style YAML OpenAPI document to JSON text by reading indentation maps and sequences.
/// </summary>
internal sealed class YamlBlockParser
{
    private readonly YamlScalarReader _scalars;
    private readonly YamlJsonWriter _writer;

    /// <summary>Creates a YAML block parser.</summary>
    /// <param name="scalars">Reads YAML scalars, keys, and comments.</param>
    /// <param name="writer">Writes the parsed node as JSON.</param>
    public YamlBlockParser(YamlScalarReader scalars, YamlJsonWriter writer)
    {
        _scalars = scalars;
        _writer = writer;
    }

    // Minimal block-YAML reader for OpenAPI documents: indentation maps and sequences, quoted scalars, and
    // one-line flow collections. It reads the structure OpenAPI emitters write; anchors and multi-line scalars are
    // treated as plain text, which keeps the diff honest about the operations and schemas it can see.
    private sealed record YamlLine(int Indent, string Text);

    public string ToJson(string text)
    {
        var lines = new List<YamlLine>();
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var stripped = _scalars.StripComment(raw);
            if (stripped.Trim().Length == 0 || stripped.Trim() == "---")
                continue;
            var indent = 0;
            while (indent < stripped.Length && stripped[indent] == ' ')
                indent++;
            lines.Add(new YamlLine(indent, stripped.Trim()));
        }

        var index = 0;
        var node = ParseYamlBlock(lines, ref index, 0);
        var builder = new StringBuilder();
        _writer.WriteJson(node, builder);
        return builder.ToString();
    }

    private object? ParseYamlBlock(List<YamlLine> lines, ref int index, int minIndent)
    {
        if (index >= lines.Count || lines[index].Indent < minIndent)
            return null;
        if (lines[index].Text.StartsWith('-') && (lines[index].Text.Length == 1 || lines[index].Text[1] == ' '))
        {
            var list = new List<object?>();
            var listIndent = lines[index].Indent;
            while (index < lines.Count && lines[index].Indent == listIndent && lines[index].Text.StartsWith('-'))
            {
                var rest = lines[index].Text.Length > 1 ? lines[index].Text[2..].TrimStart() : "";
                var itemIndent = listIndent + 2;
                if (rest.Length == 0)
                {
                    index++;
                    list.Add(ParseYamlBlock(lines, ref index, itemIndent));
                }
                else if (_scalars.TrySplitKey(rest, out var key, out var value))
                {
                    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                    index++;
                    map[key] = value.Length > 0 ? _scalars.ParseScalar(value) : ParseYamlBlock(lines, ref index, itemIndent);
                    while (index < lines.Count && lines[index].Indent >= itemIndent && !IsYamlListItem(lines[index]))
                    {
                        var nested = ParseYamlMap(lines, ref index, itemIndent);
                        foreach (var entry in nested)
                            map[entry.Key] = entry.Value;
                        break;
                    }

                    list.Add(map);
                }
                else
                {
                    index++;
                    list.Add(_scalars.ParseScalar(rest));
                }
            }

            return list;
        }

        return ParseYamlMap(lines, ref index, lines[index].Indent);
    }

    private bool IsYamlListItem(YamlLine line) =>
        line.Text.StartsWith('-') && (line.Text.Length == 1 || line.Text[1] == ' ');

    private Dictionary<string, object?> ParseYamlMap(List<YamlLine> lines, ref int index, int indent)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (index < lines.Count && lines[index].Indent == indent && !IsYamlListItem(lines[index]))
        {
            var text = lines[index].Text;
            if (!_scalars.TrySplitKey(text, out var key, out var value))
            {
                index++;
                continue;
            }

            index++;
            if (value.Length > 0)
            {
                map[key] = _scalars.ParseScalar(value);
            }
            else if (index < lines.Count && lines[index].Indent > indent)
            {
                map[key] = ParseYamlBlock(lines, ref index, lines[index].Indent);
            }
            else if (index < lines.Count && lines[index].Indent == indent && IsYamlListItem(lines[index]))
            {
                map[key] = ParseYamlBlock(lines, ref index, indent);
            }
            else
            {
                map[key] = null;
            }
        }

        return map;
    }
}

