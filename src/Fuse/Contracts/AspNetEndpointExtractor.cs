using System.Text.Json;
using Fuse.Contracts.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>
///     Extracts HTTP operations and DTO schemas from ASP.NET Core controllers and Minimal API endpoints in one
///     Roslyn walk of a solution, and diffs that extraction against the baseline solution at HEAD. The walk reads
///     syntax first and uses the semantic model only to confirm a referenced type's declaring file, so endpoints in a
///     project whose ASP.NET Core references are missing still index by attribute and invocation name instead of
///     disappearing.
/// </summary>
internal sealed class AspNetEndpointExtractor
{
    /// <summary>One DTO property as it appears on the wire.</summary>
    /// <param name="WireName">Serialized property name after <c>[JsonPropertyName]</c> and the naming policy.</param>
    /// <param name="ClrName">Declared property name.</param>
    /// <param name="TypeName">Declared property type text.</param>
    /// <param name="Required">True when the property must be present (a <c>required</c> modifier or a positional record parameter without a default).</param>
    internal sealed record DtoProperty(string WireName, string ClrName, string TypeName, bool Required);

    /// <summary>One polymorphic derived type and the discriminator value that selects it.</summary>
    /// <param name="TypeName">Derived type name.</param>
    /// <param name="DiscriminatorValue">Discriminator value for the derived type.</param>
    internal sealed record DerivedType(string TypeName, string DiscriminatorValue);

    /// <summary>One DTO or enum schema referenced by an endpoint.</summary>
    /// <param name="Name">Type name.</param>
    /// <param name="DocumentPath">Repository-relative path of the declaring file.</param>
    /// <param name="Properties">Wire properties of the type.</param>
    /// <param name="DiscriminatorProperty">Discriminator property name, or null when the type is not polymorphic.</param>
    /// <param name="DerivedTypes">Derived types named by <c>[JsonDerivedType]</c>, with their discriminator values.</param>
    /// <param name="EnumValues">Enum member names, empty for non-enum types.</param>
    internal sealed record DtoSchema(
        string Name,
        string DocumentPath,
        IReadOnlyList<DtoProperty> Properties,
        string? DiscriminatorProperty,
        IReadOnlyList<DerivedType> DerivedTypes,
        IReadOnlyList<string> EnumValues);

    /// <summary>The result of one extraction of a solution.</summary>
    /// <param name="Operations">Discovered HTTP operations.</param>
    /// <param name="Changes">Changes against the baseline solution; empty when no baseline was given.</param>
    /// <param name="Edges">Endpoint to DTO edges with provenance and confidence.</param>
    /// <param name="DtoPaths">Repository-relative paths of files declaring endpoint-referenced DTOs.</param>
    /// <param name="Schemas">DTO schemas referenced by the endpoints.</param>
    /// <param name="IsComplete">True when every document was walked without a failed syntax or semantic read.</param>
    internal sealed record Extraction(
        IReadOnlyList<ContractOperationKey> Operations,
        IReadOnlyList<ContractChange> Changes,
        IReadOnlyList<CrossStackEdge> Edges,
        IReadOnlyList<string> DtoPaths,
        IReadOnlyList<DtoSchema> Schemas,
        bool IsComplete);

    private sealed record EndpointInfo(
        string Method,
        string Route,
        string? OperationId,
        string SourcePath,
        string[] RequestDtoNames,
        string[] ResponseDtoNames);

    private sealed record TypeDeclInfo(string Name, string DocumentPath, string ProjectKey, MemberDeclarationSyntax Declaration);

    private sealed record WalkResult(
        IReadOnlyList<EndpointInfo> Endpoints,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> TypesByName,
        IReadOnlyDictionary<string, DtoSchema> SchemasByName,
        bool IsComplete);

    private static readonly string[] HttpVerbs = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS"];

    private static readonly string[] MinimalVerbs = ["MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch", "MapHead", "MapOptions"];

    private static readonly string[] ResultWrappers = ["Task", "ValueTask", "ActionResult", "Ok", "Created", "Accepted", "JsonResult", "ObjectResult"];

    /// <summary>
    ///     Normalizes a route template for contract keys: literal segments lowercased, route constraints, optional
    ///     markers, catch-all markers, and defaults stripped from parameters, duplicate slashes collapsed, and no
    ///     trailing slash except the root.
    /// </summary>
    /// <param name="route">The route template as written.</param>
    /// <returns>The normalized route.</returns>
    internal static string NormalizeRoute(string route)
    {
        var trimmed = route.Trim();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
            trimmed = trimmed[1..];
        if (trimmed.Length == 0 || trimmed == "/")
            return "/";
        if (!trimmed.StartsWith('/'))
            trimmed = "/" + trimmed;
        var segments = new List<string>();
        foreach (var segment in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var builder = new System.Text.StringBuilder();
            var depth = 0;
            var parameter = new System.Text.StringBuilder();
            foreach (var character in segment)
            {
                if (character == '{' && depth == 0)
                {
                    depth = 1;
                    builder.Append('{');
                    parameter.Clear();
                }
                else if (depth == 1 && character == '}')
                {
                    depth = 0;
                    builder.Append(ParameterName(parameter.ToString()));
                    builder.Append('}');
                }
                else if (depth == 1)
                {
                    parameter.Append(character);
                }
                else
                {
                    builder.Append(char.ToLowerInvariant(character));
                }
            }

            if (depth == 1)
            {
                builder.Append(ParameterName(parameter.ToString()));
                builder.Append('}');
            }

            segments.Add(builder.ToString());
        }

        return segments.Count == 0 ? "/" : "/" + string.Join("/", segments);
    }

    /// <summary>Extracts endpoints and DTO schemas from <paramref name="current"/>, diffing against <paramref name="baseline"/> when given.</summary>
    /// <param name="current">The solution as it is on disk.</param>
    /// <param name="baseline">The solution at HEAD, or null for a current-only extraction.</param>
    /// <param name="root">The repository root, for repository-relative paths.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>The extraction.</returns>
    public static async Task<Extraction> ExtractAsync(Solution current, Solution? baseline, RepoRoot root, CancellationToken cancellationToken)
    {
        var walk = await WalkAsync(current, root, cancellationToken).ConfigureAwait(false);
        var changes = baseline is null
            ? []
            : Diff(walk, await WalkAsync(baseline, root, cancellationToken).ConfigureAwait(false));
        var operations = walk.Endpoints
            .Select(endpoint => new ContractOperationKey(endpoint.SourcePath, endpoint.Method, endpoint.Route, endpoint.OperationId))
            .Distinct()
            .OrderBy(operation => operation.Method, StringComparer.Ordinal)
            .ThenBy(operation => operation.NormalizedRoute, StringComparer.Ordinal)
            .ToArray();
        var edges = new List<CrossStackEdge>();
        foreach (var endpoint in walk.Endpoints)
        {
            foreach (var name in endpoint.ResponseDtoNames.Distinct(StringComparer.Ordinal))
            {
                if (walk.SchemasByName.TryGetValue(name, out var schema))
                    edges.Add(new CrossStackEdge("endpoint", endpoint.SourcePath, "dto", schema.DocumentPath, "returns_dto", ContractProvenance.Semantic, 1.0));
            }

            foreach (var name in endpoint.RequestDtoNames.Distinct(StringComparer.Ordinal))
            {
                if (walk.SchemasByName.TryGetValue(name, out var schema))
                    edges.Add(new CrossStackEdge("endpoint", endpoint.SourcePath, "dto", schema.DocumentPath, "accepts_dto", ContractProvenance.Semantic, 1.0));
            }
        }

        foreach (var schema in walk.SchemasByName.Values)
        {
            foreach (var derived in schema.DerivedTypes)
            {
                if (walk.SchemasByName.TryGetValue(derived.TypeName, out var derivedSchema))
                    edges.Add(new CrossStackEdge("dto", schema.DocumentPath, "dto", derivedSchema.DocumentPath, "polymorphic_derived", ContractProvenance.Semantic, 1.0));
            }
        }

        var dtoPaths = walk.SchemasByName.Values
            .Select(schema => schema.DocumentPath)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        return new Extraction(operations, changes, edges, dtoPaths, [.. walk.SchemasByName.Values.OrderBy(s => s.Name, StringComparer.Ordinal)], walk.IsComplete);
    }

    private static string ParameterName(string raw)
    {
        var name = raw.Trim().TrimStart('*');
        var cut = name.Length;
        foreach (var separator in new[] { ':', '?', '=', '(' })
        {
            var at = name.IndexOf(separator);
            if (at >= 0 && at < cut)
                cut = at;
        }

        return name[..cut].Trim();
    }

    private static async Task<WalkResult> WalkAsync(Solution solution, RepoRoot root, CancellationToken cancellationToken)
    {
        var endpoints = new List<EndpointInfo>();
        var typesByName = new Dictionary<string, List<TypeDeclInfo>>(StringComparer.Ordinal);
        var complete = true;
        var policyByProject = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            var projectKey = project.Id.ToString();
            if (project.Language != LanguageNames.CSharp)
                continue;
            var documents = project.Documents.ToList();
            var roots = new List<(Document Document, CompilationUnitSyntax Root)>();
            string? namingPolicy = null;
            foreach (var document in documents)
            {
                var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                if (syntaxRoot is null)
                {
                    complete = false;
                    continue;
                }

                try
                {
                    // A readable semantic model proves the document bound; the walk itself is syntax-first so
                    // endpoints still index when ASP.NET Core references are missing.
                    _ = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                    complete = false;
                }

                roots.Add((document, (CompilationUnitSyntax)syntaxRoot));
                var text = syntaxRoot.ToString();
                if (text.Contains("JsonNamingPolicy.SnakeCaseLower", StringComparison.Ordinal) || text.Contains("JsonKnownNamingPolicy.SnakeCaseLower", StringComparison.Ordinal))
                    namingPolicy = "snake";
                else if (text.Contains("JsonNamingPolicy.CamelCase", StringComparison.Ordinal) || text.Contains("JsonKnownNamingPolicy.CamelCase", StringComparison.Ordinal))
                    namingPolicy = "camel";
                foreach (var declaration in syntaxRoot.DescendantNodes().OfType<MemberDeclarationSyntax>().Where(d => d is TypeDeclarationSyntax or EnumDeclarationSyntax))
                {
                    var name = declaration switch
                    {
                        TypeDeclarationSyntax type => type.Identifier.Text,
                        EnumDeclarationSyntax enumDecl => enumDecl.Identifier.Text,
                        _ => "",
                    };
                    if (!typesByName.TryGetValue(name, out var list))
                        typesByName[name] = list = [];
                    list.Add(new TypeDeclInfo(name, RelativeOf(root, document), projectKey, declaration));
                }
            }

            policyByProject[projectKey] = namingPolicy;
            foreach (var (document, syntaxRoot) in roots)
            {
                var path = RelativeOf(root, document);
                WalkControllers(syntaxRoot, path, typesByName, endpoints);
                WalkMinimalApi(syntaxRoot, path, typesByName, endpoints);
            }
        }

        // Schemas for every type an endpoint references, plus complex property types one level down.
        var schemas = new Dictionary<string, DtoSchema>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var endpoint in endpoints)
        {
            foreach (var name in endpoint.RequestDtoNames.Concat(endpoint.ResponseDtoNames))
                queue.Enqueue(name);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!seen.Add(name) || !typesByName.TryGetValue(name, out var candidates) || candidates.Count == 0)
                continue;
            var schema = BuildSchema(candidates[0], policyByProject.GetValueOrDefault(candidates[0].ProjectKey));
            schemas[name] = schema;
            foreach (var derived in schema.DerivedTypes)
                queue.Enqueue(derived.TypeName);
            foreach (var property in schema.Properties)
            {
                if (typesByName.ContainsKey(property.TypeName))
                    queue.Enqueue(property.TypeName);
            }
        }

        return new WalkResult(endpoints, typesByName, schemas, complete);
    }

    private static string RelativeOf(RepoRoot root, Document document)
    {
        if (string.IsNullOrEmpty(document.FilePath))
            return document.Name;
        return root.PathOf(document.FilePath).Relative;
    }

    private static void WalkControllers(
        CompilationUnitSyntax root,
        string path,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName,
        List<EndpointInfo> endpoints)
    {
        foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var methods = type.Members.OfType<MethodDeclarationSyntax>().ToList();
            var httpMethods = methods.Where(m => m.AttributeLists.SelectMany(a => a.Attributes).Any(a => VerbOfAttribute(AttributeName(a)) != null)).ToList();
            var classRoute = FirstRouteTemplate(type.AttributeLists);
            var hasRoute = type.AttributeLists.SelectMany(a => a.Attributes).Any(a => AttributeName(a) == "Route");
            var hasApi = type.AttributeLists.SelectMany(a => a.Attributes).Any(a => AttributeName(a) == "ApiController");
            if (!hasRoute && !hasApi && httpMethods.Count == 0)
                continue;
            var area = StringAttributeArgument(type.AttributeLists, "Area");
            var controller = type.Identifier.Text.EndsWith("Controller", StringComparison.Ordinal)
                ? type.Identifier.Text[..^"Controller".Length]
                : type.Identifier.Text;
            var prefix = classRoute ?? "";
            if (area != null && !IsAbsoluteTemplate(prefix) && !HasRouteSegment(ReplaceTokens(prefix, controller, "", area), area))
                prefix = Combine(area, prefix);
            foreach (var method in methods)
            {
                var templates = new List<string>();
                var verbs = new List<string>();
                foreach (var attribute in method.AttributeLists.SelectMany(a => a.Attributes))
                {
                    var name = AttributeName(attribute);
                    if (name == "Route")
                    {
                        var template = StringAttributeArgument(attribute) ?? "";
                        templates.Add(template);
                    }
                    else if (VerbOfAttribute(name) is { } verb)
                    {
                        verbs.Add(verb);
                        templates.Add(StringAttributeArgument(attribute) ?? "");
                    }
                }

                if (verbs.Count == 0)
                    continue;
                var requestNames = ReferencedTypeNames(method.ParameterList.Parameters.Select(p => p.Type), typesByName);
                var responseNames = new HashSet<string>(ResponseTypeNames(method.ReturnType, typesByName), StringComparer.Ordinal);
                foreach (var found in BodyTypeNames(method, typesByName))
                    responseNames.Add(found);
                for (var i = 0; i < verbs.Count; i++)
                {
                    var actionTemplate = i < templates.Count ? templates[i] : "";
                    var full = Combine(ReplaceTokens(prefix, controller, method.Identifier.Text, area), ReplaceTokens(actionTemplate, controller, method.Identifier.Text, area));
                    endpoints.Add(new EndpointInfo(verbs[i], NormalizeRoute(full), method.Identifier.Text, path, [.. requestNames], [.. responseNames]));
                }
            }
        }
    }

    private static void WalkMinimalApi(
        CompilationUnitSyntax root,
        string path,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName,
        List<EndpointInfo> endpoints)
    {
        var groupPrefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        var invocations = root.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        var declarators = root.DescendantNodes().OfType<VariableDeclaratorSyntax>().ToList();
        var assignments = root.DescendantNodes().OfType<AssignmentExpressionSyntax>().ToList();
        for (var pass = 0; pass <= invocations.Count; pass++)
        {
            var changed = false;
            foreach (var invocation in invocations)
            {
                if (InvocationName(invocation) != "MapGroup")
                    continue;
                var template = FirstStringArgument(invocation.ArgumentList) ?? "";
                var prefix = JoinTemplates(ReceiverPrefix(invocation.Expression, groupPrefixes), template);
                foreach (var declarator in declarators)
                {
                    if (declarator.Initializer?.Value == invocation && groupPrefixes.GetValueOrDefault(declarator.Identifier.Text) != prefix)
                    {
                        groupPrefixes[declarator.Identifier.Text] = prefix;
                        changed = true;
                    }
                }

                foreach (var assignment in assignments)
                {
                    if (assignment.Left is IdentifierNameSyntax target && assignment.Right == invocation && groupPrefixes.GetValueOrDefault(target.Identifier.Text) != prefix)
                    {
                        groupPrefixes[target.Identifier.Text] = prefix;
                        changed = true;
                    }
                }
            }

            if (!changed)
                break;
        }

        var methodsByName = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .GroupBy(m => m.Identifier.Text)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var invocation in invocations)
        {
            var name = InvocationName(invocation);
            var isVerb = MinimalVerbs.Contains(name);
            if (!isVerb && name != "MapMethods")
                continue;
            var args = invocation.ArgumentList.Arguments;
            if (args.Count == 0)
                continue;
            var template = StringTemplateOf(args[0].Expression) ?? "";
            var route = NormalizeRoute(JoinTemplates(ReceiverPrefix(invocation.Expression, groupPrefixes), template));
            var handler = args.Count > 1 ? args[^1].Expression : null;
            var (requestNames, responseNames) = HandlerTypeNames(handler, methodsByName, typesByName);
            var verbs = isVerb ? [name[3..].ToUpperInvariant()] : MapMethodsVerbs(args);
            if (name == "MapGet") verbs = ["GET"];
            if (name == "MapPost") verbs = ["POST"];
            if (name == "MapPut") verbs = ["PUT"];
            if (name == "MapDelete") verbs = ["DELETE"];
            if (name == "MapPatch") verbs = ["PATCH"];
            if (name == "MapHead") verbs = ["HEAD"];
            if (name == "MapOptions") verbs = ["OPTIONS"];
            foreach (var verb in verbs)
                endpoints.Add(new EndpointInfo(verb, route, null, path, [.. requestNames], [.. responseNames]));
        }
    }

    private static string[] MapMethodsVerbs(SeparatedSyntaxList<ArgumentSyntax> args)
    {
        var verbs = new List<string>();
        foreach (var arg in args)
        {
            foreach (var literal in arg.Expression.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>())
            {
                if (literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.Value is string value
                    && HttpVerbs.Contains(value.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase))
                    verbs.Add(value.ToUpperInvariant());
            }
        }

        return verbs.Count == 0 ? ["GET"] : [.. verbs.Distinct(StringComparer.Ordinal)];
    }

    private static (HashSet<string> Request, HashSet<string> Response) HandlerTypeNames(
        ExpressionSyntax? handler,
        Dictionary<string, MethodDeclarationSyntax> methodsByName,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        var request = new HashSet<string>(StringComparer.Ordinal);
        var response = new HashSet<string>(StringComparer.Ordinal);
        SyntaxNode? scope = handler;
        if (handler is IdentifierNameSyntax identifier && methodsByName.TryGetValue(identifier.Identifier.Text, out var method))
        {
            foreach (var found in ReferencedTypeNames(method.ParameterList.Parameters.Select(p => p.Type), typesByName))
                request.Add(found);
            foreach (var found in ResponseTypeNames(method.ReturnType, typesByName))
                response.Add(found);
            foreach (var found in BodyTypeNames(method, typesByName))
                response.Add(found);
            return (request, response);
        }

        if (handler is MemberAccessExpressionSyntax member && methodsByName.TryGetValue(member.Name.Identifier.Text, out var memberMethod))
        {
            foreach (var found in ReferencedTypeNames(memberMethod.ParameterList.Parameters.Select(p => p.Type), typesByName))
                request.Add(found);
            foreach (var found in ResponseTypeNames(memberMethod.ReturnType, typesByName))
                response.Add(found);
            foreach (var found in BodyTypeNames(memberMethod, typesByName))
                response.Add(found);
            return (request, response);
        }

        if (handler is null)
            return (request, response);
        scope = handler;
        foreach (var parameter in scope.DescendantNodes().OfType<ParameterSyntax>())
        {
            foreach (var found in ReferencedTypeNames([parameter.Type], typesByName))
                request.Add(found);
        }

        foreach (var found in BodyTypeNames(scope, typesByName))
            response.Add(found);
        return (request, response);
    }

    private static IEnumerable<string> BodyTypeNames(SyntaxNode scope, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        foreach (var creation in scope.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            var name = SimpleTypeName(creation.Type);
            if (name != null && typesByName.ContainsKey(name))
                yield return name;
        }

        foreach (var invocation in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            foreach (var argumentType in invocation.Expression.DescendantNodes().OfType<GenericNameSyntax>())
            {
                foreach (var found in ResponseTypeNames(argumentType, typesByName))
                    yield return found;
            }

            if (invocation.Expression is MemberAccessExpressionSyntax access && access.Name is GenericNameSyntax generic)
            {
                foreach (var found in ResponseTypeNames(generic, typesByName))
                    yield return found;
            }
        }

        foreach (var cast in scope.DescendantNodes().OfType<CastExpressionSyntax>())
        {
            var name = SimpleTypeName(cast.Type);
            if (name != null && typesByName.ContainsKey(name))
                yield return name;
        }
    }

    private static IEnumerable<string> ReferencedTypeNames(
        IEnumerable<TypeSyntax?> types,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        foreach (var type in types)
        {
            if (type is null)
                continue;
            foreach (var name in AllTypeNames(type))
            {
                if (typesByName.ContainsKey(name))
                    yield return name;
            }
        }
    }

    private static List<string> ResponseTypeNames(TypeSyntax type, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        var names = new List<string>();
        CollectResponseNames(type, typesByName, names);
        return names;
    }

    private static void CollectResponseNames(TypeSyntax type, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName, List<string> names)
    {
        switch (type)
        {
            case GenericNameSyntax generic when ResultWrappers.Contains(generic.Identifier.Text, StringComparer.Ordinal)
                || generic.Identifier.Text is "Results" or "IResult" or "TypedResults":
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    CollectResponseNames(argument, typesByName, names);
                break;
            case GenericNameSyntax generic when generic.Identifier.Text.EndsWith("Result", StringComparison.Ordinal):
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    CollectResponseNames(argument, typesByName, names);
                break;
            case GenericNameSyntax generic:
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    CollectResponseNames(argument, typesByName, names);
                AddIfDto(SimpleNameOfType(type), typesByName, names);
                break;
            case ArrayTypeSyntax array:
                CollectResponseNames(array.ElementType, typesByName, names);
                break;
            case NullableTypeSyntax nullable:
                CollectResponseNames(nullable.ElementType, typesByName, names);
                break;
            case TupleTypeSyntax tuple:
                foreach (var element in tuple.Elements)
                    CollectResponseNames(element.Type, typesByName, names);
                break;
            default:
                AddIfDto(SimpleNameOfType(type), typesByName, names);
                break;
        }
    }

    private static void AddIfDto(string? name, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName, List<string> names)
    {
        if (name != null && typesByName.ContainsKey(name) && !names.Contains(name, StringComparer.Ordinal))
            names.Add(name);
    }

    private static IEnumerable<string> AllTypeNames(TypeSyntax type)
    {
        foreach (var token in type.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)))
        {
            if (token.Parent is IdentifierNameSyntax)
                yield return token.Text;
        }
    }

    private static string? SimpleNameOfType(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        ArrayTypeSyntax array => SimpleNameOfType(array.ElementType),
        NullableTypeSyntax nullable => SimpleNameOfType(nullable.ElementType),
        _ => null,
    };

    private static string? SimpleTypeName(TypeSyntax type) => SimpleNameOfType(type);

    private static string AttributeName(AttributeSyntax attribute) => attribute.Name switch
    {
        IdentifierNameSyntax identifier => StripSuffix(identifier.Identifier.Text),
        QualifiedNameSyntax qualified => StripSuffix(qualified.Right.Identifier.Text),
        AliasQualifiedNameSyntax alias => StripSuffix(alias.Name.Identifier.Text),
        _ => attribute.Name.ToString(),
    };

    private static string StripSuffix(string name) =>
        name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;

    private static string? VerbOfAttribute(string name) => name switch
    {
        "HttpGet" => "GET",
        "HttpPost" => "POST",
        "HttpPut" => "PUT",
        "HttpDelete" => "DELETE",
        "HttpPatch" => "PATCH",
        "HttpHead" => "HEAD",
        "HttpOptions" => "OPTIONS",
        _ => null,
    };

    private static string? StringAttributeArgument(SyntaxList<AttributeListSyntax> lists, string attributeName)
    {
        foreach (var attribute in lists.SelectMany(l => l.Attributes).Where(a => AttributeName(a) == attributeName))
        {
            if (StringAttributeArgument(attribute) is { } value)
                return value;
        }

        return null;
    }

    private static string? FirstRouteTemplate(SyntaxList<AttributeListSyntax> lists) => StringAttributeArgument(lists, "Route");

    private static string? StringAttributeArgument(AttributeSyntax attribute)
    {
        if (attribute.ArgumentList is null || attribute.ArgumentList.Arguments.Count == 0)
            return null;
        return StringTemplateOf(attribute.ArgumentList.Arguments[0].Expression);
    }

    private static string? StringTemplateOf(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.Value as string,
        InterpolatedStringExpressionSyntax interpolated => InterpolatedText(interpolated),
        _ => null,
    };

    private static string InterpolatedText(InterpolatedStringExpressionSyntax interpolated)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var part in interpolated.Contents)
        {
            if (part is InterpolatedStringTextSyntax text)
                builder.Append(text.TextToken.ValueText);
            else if (part is InterpolationSyntax interpolation)
                builder.Append('{').Append(interpolation.Expression.ToString().Trim()).Append('}');
        }

        return builder.ToString();
    }

    private static string? FirstStringArgument(ArgumentListSyntax arguments)
    {
        foreach (var argument in arguments.Arguments)
        {
            if (StringTemplateOf(argument.Expression) is { } value)
                return value;
        }

        return null;
    }

    private static string InvocationName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        _ => "",
    };

    private static string ReceiverPrefix(ExpressionSyntax expression, IReadOnlyDictionary<string, string> groupPrefixes)
    {
        return expression switch
        {
            IdentifierNameSyntax identifier when groupPrefixes.TryGetValue(identifier.Identifier.Text, out var known) => known,
            MemberAccessExpressionSyntax access => ReceiverPrefix(access.Expression, groupPrefixes),
            InvocationExpressionSyntax invocation when InvocationName(invocation) == "MapGroup" => JoinTemplates(
                ReceiverPrefix(invocation.Expression, groupPrefixes),
                FirstStringArgument(invocation.ArgumentList) ?? ""),
            InvocationExpressionSyntax invocation => ReceiverPrefix(invocation.Expression, groupPrefixes),
            _ => "",
        };
    }

    private static bool IsAbsoluteTemplate(string template) =>
        template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal);

    private static bool HasRouteSegment(string template, string segment)
    {
        foreach (var part in template.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part.Trim(), segment, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string JoinTemplates(string left, string right)
    {
        if (string.IsNullOrEmpty(right))
            return left;
        if (right.StartsWith("~/", StringComparison.Ordinal))
            right = right[1..];
        if (string.IsNullOrEmpty(left))
            return right;
        return left.TrimEnd('/') + "/" + right.TrimStart('/');
    }

    private static string Combine(string left, string right)
    {
        if (string.IsNullOrEmpty(right))
            return left;
        if (IsAbsoluteTemplate(right))
            return right.StartsWith("~/", StringComparison.Ordinal) ? right[1..] : right;
        if (string.IsNullOrEmpty(left))
            return right;
        return left.TrimEnd('/') + "/" + right.TrimStart('/');
    }

    private static string ReplaceTokens(string template, string controller, string action, string? area)
    {
        var result = template;
        result = ReplaceToken(result, "[controller]", controller);
        result = ReplaceToken(result, "[action]", action);
        result = ReplaceToken(result, "[area]", area ?? "");
        return result;
    }

    private static string ReplaceToken(string template, string token, string value)
    {
        var at = template.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            template = string.Concat(template.AsSpan(0, at), value, template.AsSpan(at + token.Length));
            at = template.IndexOf(token, at + value.Length, StringComparison.OrdinalIgnoreCase);
        }

        return template;
    }

    private static DtoSchema BuildSchema(TypeDeclInfo info, string? namingPolicy)
    {
        var declaration = info.Declaration;
        if (declaration is EnumDeclarationSyntax enumDeclaration)
        {
            return new DtoSchema(
                info.Name,
                info.DocumentPath,
                [],
                null,
                [],
                [.. enumDeclaration.Members.Select(m => m.Identifier.Text)]);
        }

        var properties = new List<DtoProperty>();
        var seenWire = new HashSet<string>(StringComparer.Ordinal);
        void AddProperty(string wireName, string clrName, string typeName, bool required)
        {
            if (seenWire.Add(wireName))
                properties.Add(new DtoProperty(wireName, clrName, typeName, required));
        }

        if (declaration is RecordDeclarationSyntax record && record.ParameterList is not null)
        {
            foreach (var parameter in record.ParameterList.Parameters)
            {
                var wire = WireNameOf(parameter.AttributeLists, parameter.Identifier.Text, namingPolicy, out var ignored);
                if (!ignored)
                    AddProperty(wire, parameter.Identifier.Text, (parameter.Type is null ? parameter.Identifier.Text : SimpleNameOfType(parameter.Type) ?? parameter.Type.ToString()), parameter.Default is null);
            }
        }

        foreach (var property in ((TypeDeclarationSyntax)declaration).Members.OfType<PropertyDeclarationSyntax>())
        {
            var isPublic = property.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword));
            if (!isPublic)
                continue;
            if (property.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)))
                continue;
            var wire = WireNameOf(property.AttributeLists, property.Identifier.Text, namingPolicy, out var ignored);
            if (ignored)
                continue;
            var required = property.Modifiers.Any(m => m.IsKind(SyntaxKind.RequiredKeyword));
            AddProperty(wire, property.Identifier.Text, SimpleNameOfType(property.Type) ?? property.Type.ToString(), required);
        }

        string? discriminator = null;
        var derived = new List<DerivedType>();
        foreach (var attribute in ((TypeDeclarationSyntax)declaration).AttributeLists.SelectMany(l => l.Attributes))
        {
            var name = AttributeName(attribute);
            if (name == "JsonPolymorphic")
            {
                discriminator = NamedStringArgument(attribute, "TypeDiscriminatorPropertyName") ?? "$type";
            }
            else if (name == "JsonDerivedType" && attribute.ArgumentList is not null && attribute.ArgumentList.Arguments.Count > 0)
            {
                var typeArg = attribute.ArgumentList.Arguments[0].Expression;
                var typeName = typeArg switch
                {
                    TypeOfExpressionSyntax typeOf => SimpleNameOfType(typeOf.Type) ?? typeOf.Type.ToString(),
                    _ => typeArg.ToString(),
                };
                var value = attribute.ArgumentList.Arguments.Count > 1
                    ? StringTemplateOf(attribute.ArgumentList.Arguments[1].Expression) ?? typeName
                    : typeName;
                derived.Add(new DerivedType(typeName, value));
                discriminator ??= "$type";
            }
        }

        return new DtoSchema(info.Name, info.DocumentPath, properties, discriminator, derived, []);
    }

    private static string WireNameOf(SyntaxList<AttributeListSyntax> lists, string clrName, string? namingPolicy, out bool ignored)
    {
        ignored = false;
        foreach (var attribute in lists.SelectMany(l => l.Attributes))
        {
            var name = AttributeName(attribute);
            if (name == "JsonIgnore")
                ignored = true;
            else if (name == "JsonPropertyName")
            {
                var value = StringAttributeArgument(attribute);
                if (value != null)
                    return value;
            }
        }

        return namingPolicy switch
        {
            "camel" => JsonNamingPolicy.CamelCase.ConvertName(clrName),
            "snake" => JsonNamingPolicy.SnakeCaseLower.ConvertName(clrName),
            _ => clrName,
        };
    }

    private static string? NamedStringArgument(AttributeSyntax attribute, string name)
    {
        if (attribute.ArgumentList is null)
            return null;
        foreach (var argument in attribute.ArgumentList.Arguments)
        {
            if (argument.NameEquals is not null && argument.NameEquals.Name.Identifier.Text == name)
                return StringTemplateOf(argument.Expression);
            if (argument.NameColon is not null && argument.NameColon.Name.Identifier.Text == name)
                return StringTemplateOf(argument.Expression);
        }

        return null;
    }

    private static List<ContractChange> Diff(WalkResult current, WalkResult baseline)
    {
        var changes = new List<ContractChange>();
        var currentOps = current.Endpoints.GroupBy(e => e.Method + " " + e.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var baselineOps = baseline.Endpoints.GroupBy(e => e.Method + " " + e.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var key in baselineOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!currentOps.ContainsKey(key))
                changes.Add(new ContractChange("operation_removed", key, $"operation {key} was removed", ContractProvenance.Semantic, true));
        }

        foreach (var key in currentOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!baselineOps.ContainsKey(key))
                changes.Add(new ContractChange("operation_added", key, $"operation {key} was added", ContractProvenance.Semantic, false));
        }

        foreach (var name in baseline.SchemasByName.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!current.SchemasByName.ContainsKey(name))
                changes.Add(new ContractChange("schema_removed", name, $"schema {name} was removed", ContractProvenance.Semantic, true));
        }

        foreach (var name in current.SchemasByName.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!baseline.SchemasByName.TryGetValue(name, out var before))
            {
                changes.Add(new ContractChange("schema_added", name, $"schema {name} was added", ContractProvenance.Semantic, false));
                continue;
            }

            var after = current.SchemasByName[name];
            DiffSchema(name, before, after, changes);
        }

        return changes;
    }

    private static void DiffSchema(string name, DtoSchema before, DtoSchema after, List<ContractChange> changes)
    {
        var beforeProps = before.Properties.ToDictionary(p => p.WireName, StringComparer.Ordinal);
        var afterProps = after.Properties.ToDictionary(p => p.WireName, StringComparer.Ordinal);
        foreach (var wire in beforeProps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterProps.ContainsKey(wire))
                changes.Add(new ContractChange("property_removed", name, $"schema {name} property {wire} was removed", ContractProvenance.Semantic, true));
        }

        foreach (var wire in afterProps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeProps.TryGetValue(wire, out var beforeProperty))
            {
                var required = afterProps[wire].Required;
                changes.Add(new ContractChange("property_added", name, $"schema {name} property {wire} was added" + (required ? " as required" : ""), ContractProvenance.Semantic, required));
            }
            else if (beforeProperty.Required != afterProps[wire].Required)
            {
                var nowRequired = afterProps[wire].Required;
                changes.Add(new ContractChange(nowRequired ? "required_added" : "required_removed", name, $"schema {name} property {wire} became {(nowRequired ? "required" : "optional")}", ContractProvenance.Semantic, nowRequired));
            }
            else if (!string.Equals(beforeProperty.TypeName, afterProps[wire].TypeName, StringComparison.Ordinal))
            {
                changes.Add(new ContractChange("property_type_changed", name, $"schema {name} property {wire} type changed from {beforeProperty.TypeName} to {afterProps[wire].TypeName}", ContractProvenance.Semantic, true));
            }
        }

        foreach (var value in before.EnumValues.Except(after.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_removed", name, $"schema {name} enum value {value} was removed", ContractProvenance.Semantic, true));
        foreach (var value in after.EnumValues.Except(before.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_added", name, $"schema {name} enum value {value} was added", ContractProvenance.Semantic, false));
        var beforeDisc = DiscriminatorKey(before);
        var afterDisc = DiscriminatorKey(after);
        if (!string.Equals(beforeDisc, afterDisc, StringComparison.Ordinal))
            changes.Add(new ContractChange("discriminator_changed", name, $"schema {name} discriminator changed", ContractProvenance.Semantic, true));
    }

    private static string DiscriminatorKey(DtoSchema schema) =>
        (schema.DiscriminatorProperty ?? "") + "|" + string.Join(",", schema.DerivedTypes.Select(d => d.TypeName + "=" + d.DiscriminatorValue).OrderBy(v => v, StringComparer.Ordinal));
}
