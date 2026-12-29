using System.Text;
namespace Fuse.Contracts;

/// <summary>
///     Writes one parsed YAML node as JSON text.
/// </summary>
internal sealed class YamlJsonWriter
{
    /// <summary>Creates a YAML-to-JSON writer.</summary>
    public YamlJsonWriter()
    {
    }

    public void WriteJson(object? node, StringBuilder builder)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case Dictionary<string, object?> map:
                builder.Append('{');
                var first = true;
                foreach (var (key, value) in map)
                {
                    if (!first)
                        builder.Append(',');
                    first = false;
                    WriteJsonString(key, builder);
                    builder.Append(':');
                    WriteJson(value, builder);
                }

                builder.Append('}');
                break;
            case List<object?> list:
                builder.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                        builder.Append(',');
                    WriteJson(list[i], builder);
                }

                builder.Append(']');
                break;
            case string scalar when scalar is "true" or "false" or "null":
                builder.Append(scalar);
                break;
            case string scalar when long.TryParse(scalar, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var integer):
                builder.Append(integer.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case string scalar when double.TryParse(scalar, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number):
                builder.Append(number.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case string scalar:
                WriteJsonString(scalar, builder);
                break;
            default:
                WriteJsonString(node.ToString() ?? "", builder);
                break;
        }
    }

    private void WriteJsonString(string value, StringBuilder builder)
    {
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (character < ' ')
                        builder.Append("\\u").Append(((int)character).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);
                    break;
            }
        }

        builder.Append('"');
    }
}

