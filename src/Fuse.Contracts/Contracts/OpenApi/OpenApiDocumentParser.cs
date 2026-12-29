using System.Text.Json;
using static Fuse.Contracts.OpenApiArtifactDiff;
namespace Fuse.Contracts;

/// <summary>
///     Parses one OpenAPI or Swagger JSON/YAML document into its operations and component schemas.
/// </summary>
internal sealed class OpenApiDocumentParser
{
    private static readonly string[] HttpMethods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

    private readonly OpenApiSchemaParser _schemas;
    private readonly OpenApiParameterReader _parameters;
    private readonly RouteNormalizer _routes;
    private readonly YamlBlockParser _yaml;

    /// <summary>Creates an OpenAPI document parser.</summary>
    /// <param name="schemas">Parses component schemas.</param>
    /// <param name="parameters">Reads operation parameters and schema references.</param>
    /// <param name="routes">Normalizes route templates.</param>
    /// <param name="yaml">Converts YAML documents to JSON.</param>
    public OpenApiDocumentParser(OpenApiSchemaParser schemas, OpenApiParameterReader parameters, RouteNormalizer routes, YamlBlockParser yaml)
    {
        _schemas = schemas;
        _parameters = parameters;
        _routes = routes;
        _yaml = yaml;
    }

    /// <summary>Parses one OpenAPI/Swagger JSON or YAML document.</summary>
    /// <param name="documentPath">Repository-relative document path.</param>
    /// <param name="text">The document text.</param>
    /// <returns>The parsed document; on a parse error it is empty and incomplete.</returns>
    public ArtifactDocument Parse(string documentPath, string text)
    {
        try
        {
            var json = IsYaml(documentPath, text) ? _yaml.ToJson(text) : text;
            using var parsed = JsonDocument.Parse(json);
            return ParseJson(documentPath, parsed.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return new ArtifactDocument(documentPath, [], [], false);
        }
    }

    private bool IsYaml(string documentPath, string text)
    {
        if (documentPath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || documentPath.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            return true;
        var trimmed = text.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] != '{' && trimmed[0] != '[';
    }

    private ArtifactDocument ParseJson(string documentPath, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return new ArtifactDocument(documentPath, [], [], false);
        var schemas = _schemas.ParseSchemas(root);
        var operations = new List<ArtifactOperation>();
        if (root.TryGetProperty("paths", out var paths) && paths.ValueKind == JsonValueKind.Object)
        {
            foreach (var pathProperty in paths.EnumerateObject())
            {
                if (pathProperty.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var route = _routes.Normalize(pathProperty.Name);
                var pathParameters = _parameters.ParametersOf(pathProperty.Value, root);
                foreach (var methodProperty in pathProperty.Value.EnumerateObject())
                {
                    var methodName = methodProperty.Name;
                    if (!HttpMethods.Contains(methodName, StringComparer.OrdinalIgnoreCase) || methodProperty.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    var operation = methodProperty.Value;
                    var parameters = new List<ParamInfo>(pathParameters);
                    parameters.AddRange(_parameters.ParametersOf(operation, root));
                    var requestSchemas = _parameters.SchemaNamesOf(operation.TryGetProperty("requestBody", out var body) ? body : default);
                    var responses = new List<string>();
                    if (operation.TryGetProperty("responses", out var responseObject) && responseObject.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var response in responseObject.EnumerateObject())
                            responses.AddRange(_parameters.SchemaNamesOf(response.Value));
                    }

                    string? operationId = operation.TryGetProperty("operationId", out var idElement) && idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString()
                        : null;
                    operations.Add(new ArtifactOperation(
                        methodName.ToUpperInvariant(),
                        route,
                        operationId,
                        parameters,
                        requestSchemas.Distinct(StringComparer.Ordinal).ToArray(),
                        responses.Distinct(StringComparer.Ordinal).ToArray()));
                }
            }
        }

        return new ArtifactDocument(
            documentPath,
            operations.OrderBy(o => o.Method, StringComparer.Ordinal).ThenBy(o => o.Route, StringComparer.Ordinal).ToArray(),
            schemas.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray(),
            true);
    }
}

