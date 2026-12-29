using System.Text.Json;
using static Fuse.Contracts.OpenApiArtifactDiff;
namespace Fuse.Contracts;

/// <summary>
///     Reads operation parameters and referenced schema names from a parsed OpenAPI document.
/// </summary>
internal sealed class OpenApiParameterReader
{
    private readonly OpenApiRefResolver _refs;

    /// <summary>Creates an OpenAPI parameter reader.</summary>
    /// <param name="refs">Resolves local JSON references.</param>
    public OpenApiParameterReader(OpenApiRefResolver refs)
    {
        _refs = refs;
    }

    internal List<ParamInfo> ParametersOf(JsonElement owner, JsonElement root)
    {
        var result = new List<ParamInfo>();
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var parameter in parameters.EnumerateArray())
        {
            var element = parameter;
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String
                && _refs.TryResolveRef(root, reference.GetString() ?? "", out var target))
                element = target;
            if (element.ValueKind != JsonValueKind.Object)
                continue;
            var name = element.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() ?? "" : "";
            var location = element.TryGetProperty("in", out var inElement) && inElement.ValueKind == JsonValueKind.String ? inElement.GetString() ?? "query" : "query";
            var isRequired = element.TryGetProperty("required", out var requiredElement)
                && (requiredElement.ValueKind == JsonValueKind.True || (requiredElement.ValueKind == JsonValueKind.String && requiredElement.GetString() == "true"));
            if (name.Length > 0)
                result.Add(new ParamInfo(name, location, isRequired));
        }

        return result;
    }

    internal List<string> SchemaNamesOf(JsonElement owner)
    {
        var names = new List<string>();
        if (owner.ValueKind == JsonValueKind.Undefined)
            return names;
        foreach (var refName in _refs.RefNamesIn(owner))
            names.Add(refName);
        return names;
    }
}

