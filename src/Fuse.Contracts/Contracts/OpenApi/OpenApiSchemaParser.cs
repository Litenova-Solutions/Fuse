using System.Text.Json;
using static Fuse.Contracts.OpenApiArtifactDiff;
namespace Fuse.Contracts;

/// <summary>
///     Parses the component schemas of an OpenAPI document, following references and composition keywords for properties and required names.
/// </summary>
internal sealed class OpenApiSchemaParser
{
    private readonly OpenApiRefResolver _refs;

    /// <summary>Creates an OpenAPI schema parser.</summary>
    /// <param name="refs">Resolves local JSON references.</param>
    public OpenApiSchemaParser(OpenApiRefResolver refs)
    {
        _refs = refs;
    }

    internal List<ArtifactSchema> ParseSchemas(JsonElement root)
    {
        var schemas = new List<ArtifactSchema>();
        if (!root.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Object
            || !components.TryGetProperty("schemas", out var componentSchemas) || componentSchemas.ValueKind != JsonValueKind.Object)
            return schemas;
        foreach (var property in componentSchemas.EnumerateObject())
        {
            var element = property.Value;
            var properties = new SortedSet<string>(StringComparer.Ordinal);
            var required = new SortedSet<string>(StringComparer.Ordinal);
            CollectSchemaProperties(element, root, new HashSet<string>(StringComparer.Ordinal), properties, required);
            var enumValues = new List<string>();
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var value in enumElement.EnumerateArray())
                    enumValues.Add(_refs.ScalarText(value));
            }

            string? discriminator = null;
            var discriminatorValues = new List<string>();
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("discriminator", out var disc) && disc.ValueKind == JsonValueKind.Object)
            {
                if (disc.TryGetProperty("propertyName", out var discName) && discName.ValueKind == JsonValueKind.String)
                    discriminator = discName.GetString();
                if (disc.TryGetProperty("mapping", out var mapping) && mapping.ValueKind == JsonValueKind.Object)
                {
                    foreach (var entry in mapping.EnumerateObject())
                        discriminatorValues.Add(entry.Name);
                }
            }

            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array)
            {
                foreach (var variant in oneOf.EnumerateArray())
                {
                    foreach (var refName in _refs.RefNamesIn(variant))
                        discriminatorValues.Add(refName);
                }
            }

            var typeName = element.ValueKind == JsonValueKind.Object && element.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : null;
            schemas.Add(new ArtifactSchema(
                property.Name,
                [.. properties],
                [.. required],
                enumValues.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToArray(),
                discriminator,
                discriminatorValues.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToArray(),
                typeName));
        }

        return schemas;
    }

    private void CollectSchemaProperties(
        JsonElement element,
        JsonElement root,
        HashSet<string> visitedRefs,
        SortedSet<string> properties,
        SortedSet<string> required)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return;
        if (element.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
        {
            var refText = reference.GetString() ?? "";
            if (visitedRefs.Add(refText) && _refs.TryResolveRef(root, refText, out var target))
                CollectSchemaProperties(target, root, visitedRefs, properties, required);
            return;
        }

        if (element.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in props.EnumerateObject())
                properties.Add(property.Name);
        }

        if (element.TryGetProperty("required", out var requiredElement) && requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in requiredElement.EnumerateArray())
            {
                if (value.ValueKind == JsonValueKind.String)
                    required.Add(value.GetString() ?? "");
            }
        }

        foreach (var combinator in new[] { "allOf", "oneOf", "anyOf" })
        {
            if (element.TryGetProperty(combinator, out var variants) && variants.ValueKind == JsonValueKind.Array)
            {
                foreach (var variant in variants.EnumerateArray())
                    CollectSchemaProperties(variant, root, visitedRefs, properties, required);
            }
        }
    }
}

