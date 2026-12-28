using System.Text.Json;
namespace Fuse.Contracts;

/// <summary>
///     Resolves local JSON references and reads the schema names and scalar text a parsed OpenAPI document contains.
/// </summary>
internal sealed class OpenApiRefResolver
{
    /// <summary>Creates an OpenAPI reference resolver.</summary>
    public OpenApiRefResolver()
    {
    }

    internal IEnumerable<string> RefNamesIn(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "$ref" && property.Value.ValueKind == JsonValueKind.String)
                {
                    var text = property.Value.GetString() ?? "";
                    var slash = text.LastIndexOf('/');
                    yield return slash >= 0 ? text[(slash + 1)..] : text;
                }
                else
                {
                    foreach (var nested in RefNamesIn(property.Value))
                        yield return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var nested in RefNamesIn(item))
                    yield return nested;
            }
        }
    }

    internal bool TryResolveRef(JsonElement root, string reference, out JsonElement target)
    {
        target = default;
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
            return false;
        var current = root;
        foreach (var segment in reference[2..].Split('/'))
        {
            var decoded = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(decoded, out current))
                return false;
        }

        target = current;
        return true;
    }

    internal string ScalarText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => value.GetRawText(),
    };
}

