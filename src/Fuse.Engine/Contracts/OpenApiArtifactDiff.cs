using System.Text;
using System.Text.Json;
using Fuse.Contracts.Model;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Contracts;

/// <summary>
///     Discovers committed OpenAPI and Swagger JSON/YAML artifacts, parses each document into operations and
///     component schemas, and diffs the working-tree documents against their HEAD contents. A repository with no
///     committed artifact is reported explicitly (<see cref="ContractProvenance.Absent"/>) so callers run in
///     semantic-only mode instead of mistaking a missing document for an empty contract.
/// </summary>
internal sealed class OpenApiArtifactDiff
{
    /// <summary>Maximum bytes read from one artifact: larger documents are skipped and mark the diff incomplete.</summary>
    internal const int MaxArtifactBytes = 4 * 1024 * 1024;

    /// <summary>Maximum artifacts discovered in one generation.</summary>
    internal const int MaxArtifacts = 64;

    /// <summary>One operation parameter as a diff compares it.</summary>
    /// <param name="Name">Parameter name.</param>
    /// <param name="Location">Parameter location (<c>path</c>, <c>query</c>, <c>header</c>, or <c>cookie</c>).</param>
    /// <param name="Required">True when the parameter is required.</param>
    internal sealed record ParamInfo(string Name, string Location, bool Required);

    /// <summary>One parsed OpenAPI operation.</summary>
    /// <param name="Method">Uppercase HTTP method.</param>
    /// <param name="Route">Normalized route template.</param>
    /// <param name="OperationId">Declared <c>operationId</c>, or null.</param>
    /// <param name="Parameters">Declared parameters.</param>
    /// <param name="RequestSchemaNames">Component schema names referenced by the request body.</param>
    /// <param name="ResponseSchemaNames">Component schema names referenced by the responses.</param>
    internal sealed record ArtifactOperation(
        string Method,
        string Route,
        string? OperationId,
        IReadOnlyList<ParamInfo> Parameters,
        IReadOnlyList<string> RequestSchemaNames,
        IReadOnlyList<string> ResponseSchemaNames);

    /// <summary>One parsed OpenAPI component schema.</summary>
    /// <param name="Name">Schema name.</param>
    /// <param name="PropertyNames">Declared property names.</param>
    /// <param name="RequiredNames">Required property names.</param>
    /// <param name="EnumValues">Declared enum values.</param>
    /// <param name="DiscriminatorProperty">Discriminator property name, or null.</param>
    /// <param name="DiscriminatorValues">Discriminator mapping values.</param>
    /// <param name="TypeName">Declared schema type, or null.</param>
    internal sealed record ArtifactSchema(
        string Name,
        IReadOnlyList<string> PropertyNames,
        IReadOnlyList<string> RequiredNames,
        IReadOnlyList<string> EnumValues,
        string? DiscriminatorProperty,
        IReadOnlyList<string> DiscriminatorValues,
        string? TypeName);

    /// <summary>One parsed OpenAPI document.</summary>
    /// <param name="DocumentPath">Repository-relative document path.</param>
    /// <param name="Operations">Parsed operations.</param>
    /// <param name="Schemas">Parsed component schemas.</param>
    /// <param name="IsComplete">True when the document parsed without error.</param>
    internal sealed record ArtifactDocument(
        string DocumentPath,
        IReadOnlyList<ArtifactOperation> Operations,
        IReadOnlyList<ArtifactSchema> Schemas,
        bool IsComplete);

    /// <summary>The result of diffing one or more artifact documents.</summary>
    /// <param name="Operations">Document-scoped operations of the current documents.</param>
    /// <param name="Changes">Changes against HEAD.</param>
    /// <param name="Documents">Parsed current documents.</param>
    /// <param name="HasArtifact">True when at least one current artifact document exists.</param>
    /// <param name="IsComplete">True when every document parsed and no document was skipped for size.</param>
    internal sealed record DiffResult(
        IReadOnlyList<ContractOperationKey> Operations,
        IReadOnlyList<ContractChange> Changes,
        IReadOnlyList<ArtifactDocument> Documents,
        bool HasArtifact,
        bool IsComplete);

    private static readonly string[] HttpMethods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

    private static readonly string[] SkippedDirectoryNames = [".git", "node_modules", "bin", "obj", "dist", ".svelte-kit", ".next", "out", "coverage"];

    /// <summary>
    ///     Discovers OpenAPI artifacts for one generation: the graph's frontend-root artifacts plus a bounded disk
    ///     scan for JSON/YAML files whose name or leading text declares an OpenAPI/Swagger document.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <param name="generation">The generation whose graph names frontend artifacts.</param>
    /// <returns>Distinct repository-relative artifact paths in sorted order.</returns>
    public static IReadOnlyList<string> Discover(RepoRoot root, Generation generation)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in generation.Graph.FrontendRoots.SelectMany(f => f.OpenApiArtifacts))
            found.Add(artifact.Relative);
        var scanned = 0;
        var pending = new Stack<string>();
        pending.Push(root.Path);
        while (pending.Count > 0 && scanned < 20000 && found.Count < MaxArtifacts)
        {
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (Directory.Exists(entry))
                {
                    var name = Path.GetFileName(entry);
                    if (!SkippedDirectoryNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                        pending.Push(entry);
                    continue;
                }

                scanned++;
                var fileName = Path.GetFileName(entry);
                var extension = Path.GetExtension(fileName);
                if (!extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".yml", StringComparison.OrdinalIgnoreCase))
                    continue;
                var named = fileName.Contains("openapi", StringComparison.OrdinalIgnoreCase)
                    || fileName.Contains("swagger", StringComparison.OrdinalIgnoreCase);
                string relative;
                try
                {
                    relative = root.PathOf(entry).Relative;
                }
                catch (Exception exception) when (exception is ArgumentException or IOException)
                {
                    continue;
                }

                if (found.Contains(relative))
                    continue;
                if (!named && !DeclaresOpenApi(entry))
                    continue;
                found.Add(relative);
                if (found.Count >= MaxArtifacts)
                    break;
            }
        }

        return [.. found.OrderBy(p => p, StringComparer.Ordinal)];
    }

    /// <summary>Diffs one document's HEAD text (null when the document is new) against its working-tree text.</summary>
    /// <param name="documentPath">Repository-relative document path.</param>
    /// <param name="baselineText">The document at HEAD, or null when it did not exist.</param>
    /// <param name="currentText">The document on disk, or null when it was deleted.</param>
    /// <returns>The diff for this document.</returns>
    public static DiffResult Diff(string documentPath, string? baselineText, string? currentText) =>
        DiffDocuments(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [documentPath] = baselineText },
            currentText is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal) { [documentPath] = currentText });

    /// <summary>Diffs every current document against its HEAD text (a missing HEAD entry means a new document).</summary>
    /// <param name="baselineByPath">HEAD texts by repository-relative path.</param>
    /// <param name="currentByPath">Working-tree texts by repository-relative path.</param>
    /// <returns>The combined diff.</returns>
    public static DiffResult DiffDocuments(
        IReadOnlyDictionary<string, string?> baselineByPath,
        IReadOnlyDictionary<string, string> currentByPath)
    {
        var changes = new List<ContractChange>();
        var documents = new List<ArtifactDocument>();
        var operations = new List<ContractOperationKey>();
        var complete = true;
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in baselineByPath.Keys)
            paths.Add(path);
        foreach (var path in currentByPath.Keys)
            paths.Add(path);
        foreach (var path in paths)
        {
            var baseline = baselineByPath.TryGetValue(path, out var baselineText) && baselineText != null
                ? Parse(path, baselineText)
                : null;
            var current = currentByPath.TryGetValue(path, out var currentText) ? Parse(path, currentText) : null;
            if (current != null)
            {
                documents.Add(current);
                complete &= current.IsComplete;
                operations.AddRange(current.Operations.Select(op => new ContractOperationKey(path, op.Method, op.Route, op.OperationId)));
            }

            if (baseline != null)
                complete &= baseline.IsComplete;
            DiffDocument(path, baseline, current, changes);
        }

        return new DiffResult(operations, changes, documents, currentByPath.Count > 0, complete);
    }

    /// <summary>Parses one OpenAPI/Swagger JSON or YAML document.</summary>
    /// <param name="documentPath">Repository-relative document path.</param>
    /// <param name="text">The document text.</param>
    /// <returns>The parsed document; on a parse error it is empty and incomplete.</returns>
    public static ArtifactDocument Parse(string documentPath, string text)
    {
        try
        {
            var json = IsYaml(documentPath, text) ? YamlToJson(text) : text;
            using var parsed = JsonDocument.Parse(json);
            return ParseJson(documentPath, parsed.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return new ArtifactDocument(documentPath, [], [], false);
        }
    }

    private static bool IsYaml(string documentPath, string text)
    {
        if (documentPath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || documentPath.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            return true;
        var trimmed = text.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] != '{' && trimmed[0] != '[';
    }

    private static bool DeclaresOpenApi(string absolute)
    {
        try
        {
            var info = new FileInfo(absolute);
            if (info.Length > MaxArtifactBytes)
                return false;
            using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64 * 1024];
            var read = stream.Read(buffer, 0, buffer.Length);
            var prefix = Encoding.UTF8.GetString(buffer, 0, read);
            if (prefix.Contains("\"openapi\"", StringComparison.Ordinal) || prefix.Contains("\"swagger\"", StringComparison.Ordinal))
                return true;
            foreach (var line in prefix.Split('\n'))
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("openapi:", StringComparison.Ordinal) || trimmed.StartsWith("swagger:", StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static ArtifactDocument ParseJson(string documentPath, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return new ArtifactDocument(documentPath, [], [], false);
        var schemas = ParseSchemas(root);
        var operations = new List<ArtifactOperation>();
        if (root.TryGetProperty("paths", out var paths) && paths.ValueKind == JsonValueKind.Object)
        {
            foreach (var pathProperty in paths.EnumerateObject())
            {
                if (pathProperty.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var route = AspNetEndpointExtractor.NormalizeRoute(pathProperty.Name);
                var pathParameters = ParametersOf(pathProperty.Value, root);
                foreach (var methodProperty in pathProperty.Value.EnumerateObject())
                {
                    var methodName = methodProperty.Name;
                    if (!HttpMethods.Contains(methodName, StringComparer.OrdinalIgnoreCase) || methodProperty.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    var operation = methodProperty.Value;
                    var parameters = new List<ParamInfo>(pathParameters);
                    parameters.AddRange(ParametersOf(operation, root));
                    var requestSchemas = SchemaNamesOf(operation.TryGetProperty("requestBody", out var body) ? body : default);
                    var responses = new List<string>();
                    if (operation.TryGetProperty("responses", out var responseObject) && responseObject.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var response in responseObject.EnumerateObject())
                            responses.AddRange(SchemaNamesOf(response.Value));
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

    private static List<ArtifactSchema> ParseSchemas(JsonElement root)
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
                    enumValues.Add(ScalarText(value));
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
                    foreach (var refName in RefNamesIn(variant))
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

    private static void CollectSchemaProperties(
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
            if (visitedRefs.Add(refText) && TryResolveRef(root, refText, out var target))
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

    private static List<ParamInfo> ParametersOf(JsonElement owner, JsonElement root)
    {
        var result = new List<ParamInfo>();
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var parameter in parameters.EnumerateArray())
        {
            var element = parameter;
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String
                && TryResolveRef(root, reference.GetString() ?? "", out var target))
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

    private static List<string> SchemaNamesOf(JsonElement owner)
    {
        var names = new List<string>();
        if (owner.ValueKind == JsonValueKind.Undefined)
            return names;
        foreach (var refName in RefNamesIn(owner))
            names.Add(refName);
        return names;
    }

    private static IEnumerable<string> RefNamesIn(JsonElement element)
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

    private static bool TryResolveRef(JsonElement root, string reference, out JsonElement target)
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

    private static string ScalarText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => value.GetRawText(),
    };

    private static void DiffDocument(string documentPath, ArtifactDocument? baseline, ArtifactDocument? current, List<ContractChange> changes)
    {
        var beforeOps = (baseline?.Operations ?? []).GroupBy(o => o.Method + " " + o.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var afterOps = (current?.Operations ?? []).GroupBy(o => o.Method + " " + o.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var key in beforeOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterOps.ContainsKey(key))
                changes.Add(new ContractChange("operation_removed", key, $"operation {key} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        }

        foreach (var key in afterOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeOps.TryGetValue(key, out var before))
            {
                changes.Add(new ContractChange("operation_added", key, $"operation {key} was added to {documentPath}", ContractProvenance.SchemaArtifact, false));
                continue;
            }

            DiffParameters(key, documentPath, before.Parameters, afterOps[key].Parameters, changes);
        }

        var beforeSchemas = (baseline?.Schemas ?? []).ToDictionary(s => s.Name, StringComparer.Ordinal);
        var afterSchemas = (current?.Schemas ?? []).ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var name in beforeSchemas.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterSchemas.ContainsKey(name))
                changes.Add(new ContractChange("schema_removed", name, $"schema {name} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        }

        foreach (var name in afterSchemas.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeSchemas.TryGetValue(name, out var before))
            {
                changes.Add(new ContractChange("schema_added", name, $"schema {name} was added to {documentPath}", ContractProvenance.SchemaArtifact, false));
                continue;
            }

            DiffSchema(name, documentPath, before, afterSchemas[name], changes);
        }
    }

    private static void DiffParameters(string key, string documentPath, IReadOnlyList<ParamInfo> before, IReadOnlyList<ParamInfo> after, List<ContractChange> changes)
    {
        var beforeByKey = before.GroupBy(p => p.Name + ":" + p.Location).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var afterByKey = after.GroupBy(p => p.Name + ":" + p.Location).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var parameterKey in beforeByKey.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterByKey.ContainsKey(parameterKey))
                changes.Add(new ContractChange("parameter_removed", key, $"operation {key} parameter {parameterKey} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        }

        foreach (var parameterKey in afterByKey.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeByKey.TryGetValue(parameterKey, out var beforeParameter))
            {
                var required = afterByKey[parameterKey].Required;
                changes.Add(new ContractChange("parameter_added", key, $"operation {key} parameter {parameterKey} was added" + (required ? " as required" : "") + $" to {documentPath}", ContractProvenance.SchemaArtifact, required));
            }
            else if (beforeParameter.Required != afterByKey[parameterKey].Required)
            {
                var nowRequired = afterByKey[parameterKey].Required;
                changes.Add(new ContractChange("parameter_required_changed", key, $"operation {key} parameter {parameterKey} became {(nowRequired ? "required" : "optional")} in {documentPath}", ContractProvenance.SchemaArtifact, nowRequired));
            }
        }
    }

    private static void DiffSchema(string name, string documentPath, ArtifactSchema before, ArtifactSchema after, List<ContractChange> changes)
    {
        var beforeProps = before.PropertyNames.ToHashSet(StringComparer.Ordinal);
        var afterProps = after.PropertyNames.ToHashSet(StringComparer.Ordinal);
        var beforeRequired = before.RequiredNames.ToHashSet(StringComparer.Ordinal);
        var afterRequired = after.RequiredNames.ToHashSet(StringComparer.Ordinal);
        foreach (var property in beforeProps.Except(afterProps, StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
            changes.Add(new ContractChange("property_removed", name, $"schema {name} property {property} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        foreach (var property in afterProps.Except(beforeProps, StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
        {
            var required = afterRequired.Contains(property);
            changes.Add(new ContractChange("property_added", name, $"schema {name} property {property} was added" + (required ? " as required" : "") + $" to {documentPath}", ContractProvenance.SchemaArtifact, required));
        }

        foreach (var property in beforeProps.Intersect(afterProps, StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
        {
            if (beforeRequired.Contains(property) != afterRequired.Contains(property))
            {
                var nowRequired = afterRequired.Contains(property);
                changes.Add(new ContractChange(nowRequired ? "required_added" : "required_removed", name, $"schema {name} property {property} became {(nowRequired ? "required" : "optional")} in {documentPath}", ContractProvenance.SchemaArtifact, nowRequired));
            }
        }

        if (!string.Equals(before.TypeName, after.TypeName, StringComparison.Ordinal))
            changes.Add(new ContractChange("property_type_changed", name, $"schema {name} type changed from {before.TypeName ?? "none"} to {after.TypeName ?? "none"} in {documentPath}", ContractProvenance.SchemaArtifact, true));
        foreach (var value in before.EnumValues.Except(after.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_removed", name, $"schema {name} enum value {value} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        foreach (var value in after.EnumValues.Except(before.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_added", name, $"schema {name} enum value {value} was added to {documentPath}", ContractProvenance.SchemaArtifact, false));
        var beforeDisc = (before.DiscriminatorProperty ?? "") + "|" + string.Join(",", before.DiscriminatorValues);
        var afterDisc = (after.DiscriminatorProperty ?? "") + "|" + string.Join(",", after.DiscriminatorValues);
        if (!string.Equals(beforeDisc, afterDisc, StringComparison.Ordinal))
            changes.Add(new ContractChange("discriminator_changed", name, $"schema {name} discriminator changed in {documentPath}", ContractProvenance.SchemaArtifact, true));
    }

    // Minimal block-YAML reader for OpenAPI documents: indentation maps and sequences, quoted scalars, and
    // one-line flow collections. It reads the structure OpenAPI emitters write; anchors and multi-line scalars are
    // treated as plain text, which keeps the diff honest about the operations and schemas it can see.
    private sealed record YamlLine(int Indent, string Text);

    private static string YamlToJson(string text)
    {
        var lines = new List<YamlLine>();
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var stripped = StripYamlComment(raw);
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
        WriteJson(node, builder);
        return builder.ToString();
    }

    private static string StripYamlComment(string line)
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

    private static object? ParseYamlBlock(List<YamlLine> lines, ref int index, int minIndent)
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
                else if (TrySplitYamlKey(rest, out var key, out var value))
                {
                    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                    index++;
                    map[key] = value.Length > 0 ? ParseYamlScalar(value) : ParseYamlBlock(lines, ref index, itemIndent);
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
                    list.Add(ParseYamlScalar(rest));
                }
            }

            return list;
        }

        return ParseYamlMap(lines, ref index, lines[index].Indent);
    }

    private static bool IsYamlListItem(YamlLine line) =>
        line.Text.StartsWith('-') && (line.Text.Length == 1 || line.Text[1] == ' ');

    private static Dictionary<string, object?> ParseYamlMap(List<YamlLine> lines, ref int index, int indent)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (index < lines.Count && lines[index].Indent == indent && !IsYamlListItem(lines[index]))
        {
            var text = lines[index].Text;
            if (!TrySplitYamlKey(text, out var key, out var value))
            {
                index++;
                continue;
            }

            index++;
            if (value.Length > 0)
            {
                map[key] = ParseYamlScalar(value);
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

    private static bool TrySplitYamlKey(string text, out string key, out string value)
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

    private static object? ParseYamlScalar(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            var inner = trimmed[1..^1].Trim();
            if (inner.Length == 0)
                return new List<object?>();
            return SplitFlow(inner).Select(ParseYamlScalar).ToList();
        }

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            var inner = trimmed[1..^1].Trim();
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (inner.Length > 0)
            {
                foreach (var part in SplitFlow(inner))
                {
                    if (TrySplitYamlKey(part.Trim(), out var key, out var value))
                        map[key] = ParseYamlScalar(value);
                }
            }

            return map;
        }

        return UnquoteYaml(trimmed);
    }

    private static List<string> SplitFlow(string text)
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

    private static string UnquoteYaml(string text)
    {
        if (text.Length >= 2 && text[0] == '\'' && text[^1] == '\'')
            return text[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            return UnescapeYamlDoubleQuoted(text[1..^1]);

        return text;
    }

    private static void WriteJson(object? node, StringBuilder builder)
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

    private static void WriteJsonString(string value, StringBuilder builder)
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

    private static string UnescapeYamlDoubleQuoted(string text)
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
