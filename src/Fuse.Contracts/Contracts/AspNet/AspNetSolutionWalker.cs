using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>
///     Walks every C# project in a solution once, collecting type declarations, controller and Minimal API endpoints, and the DTO schemas those endpoints reference.
/// </summary>
internal sealed class AspNetSolutionWalker
{
    private readonly ControllerEndpointWalker _controllers;
    private readonly MinimalApiEndpointWalker _minimalApi;
    private readonly DtoSchemaBuilder _schemaBuilder;

    /// <summary>Creates a solution walker.</summary>
    /// <param name="controllers">Walks controller endpoints in one document.</param>
    /// <param name="minimalApi">Walks Minimal API endpoints in one document.</param>
    /// <param name="schemaBuilder">Builds DTO schemas for referenced types.</param>
    public AspNetSolutionWalker(ControllerEndpointWalker controllers, MinimalApiEndpointWalker minimalApi, DtoSchemaBuilder schemaBuilder)
    {
        _controllers = controllers;
        _minimalApi = minimalApi;
        _schemaBuilder = schemaBuilder;
    }

    internal async Task<WalkResult> WalkAsync(Solution solution, RepoRoot root, CancellationToken cancellationToken)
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
                _controllers.Walk(syntaxRoot, path, typesByName, endpoints);
                _minimalApi.Walk(syntaxRoot, path, typesByName, endpoints);
            }
        }

        // Schemas for every type an endpoint references, plus complex property types one level down.
        var schemas = new Dictionary<string, AspNetEndpointExtractor.DtoSchema>(StringComparer.Ordinal);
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
            var schema = _schemaBuilder.Build(candidates[0], policyByProject.GetValueOrDefault(candidates[0].ProjectKey));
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

    private string RelativeOf(RepoRoot root, Document document)
    {
        if (string.IsNullOrEmpty(document.FilePath))
            return document.Name;
        return root.PathOf(document.FilePath).Relative;
    }
}

