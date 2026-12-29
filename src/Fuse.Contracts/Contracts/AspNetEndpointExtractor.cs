using Fuse.Contracts.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Contracts;

/// <summary>
///     Extracts HTTP operations and DTO schemas from ASP.NET Core controllers and Minimal API endpoints in one
///     Roslyn walk of a solution, and diffs that extraction against the baseline solution at HEAD. The walk reads
///     syntax first and uses the semantic model only to confirm a referenced type's declaring file, so endpoints in a
///     project whose ASP.NET Core references are missing still index by attribute and invocation name instead of
///     disappearing. The walk, schema building, and diffing live in <see cref="AspNetSolutionWalker"/>,
///     <see cref="DtoSchemaBuilder"/>, and <see cref="SemanticContractDiffer"/>; this type keeps the entry points
///     callers already use and assembles the extraction from their results.
/// </summary>
internal sealed class AspNetEndpointExtractor
{
    private static readonly RouteNormalizer Routes = new();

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
    /// <param name="EndpointLocations">Declaring location of each endpoint, with the DTO files it accepts or returns.</param>
    internal sealed record Extraction(
        IReadOnlyList<ContractOperationKey> Operations,
        IReadOnlyList<ContractChange> Changes,
        IReadOnlyList<CrossStackEdge> Edges,
        IReadOnlyList<string> DtoPaths,
        IReadOnlyList<DtoSchema> Schemas,
        bool IsComplete,
        IReadOnlyList<EndpointLocation>? EndpointLocations = null)
    {
        /// <summary>Declaring location of each endpoint, with the DTO files it accepts or returns.</summary>
        public IReadOnlyList<EndpointLocation> EndpointLocations { get; init; } = EndpointLocations ?? [];
    }

    /// <summary>
    ///     Normalizes a route template for contract keys: literal segments lowercased, route constraints, optional
    ///     markers, catch-all markers, and defaults stripped from parameters, duplicate slashes collapsed, and no
    ///     trailing slash except the root.
    /// </summary>
    /// <param name="route">The route template as written.</param>
    /// <returns>The normalized route.</returns>
    internal static string NormalizeRoute(string route) => Routes.Normalize(route);

    /// <summary>Extracts endpoints and DTO schemas from <paramref name="current"/>, diffing against <paramref name="baseline"/> when given.</summary>
    /// <param name="current">The solution as it is on disk.</param>
    /// <param name="baseline">The solution at HEAD, or null for a current-only extraction.</param>
    /// <param name="root">The repository root, for repository-relative paths.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>The extraction.</returns>
    public static async Task<Extraction> ExtractAsync(Solution current, Solution? baseline, RepoRoot root, CancellationToken cancellationToken)
    {
        var syntax = new AspNetSyntaxReader();
        var types = new EndpointTypeNameCollector();
        var walker = new AspNetSolutionWalker(
            new ControllerEndpointWalker(syntax, Routes, types),
            new MinimalApiEndpointWalker(syntax, Routes, types),
            new DtoSchemaBuilder(syntax, types));
        var differ = new SemanticContractDiffer();
        var walk = await walker.WalkAsync(current, root, cancellationToken).ConfigureAwait(false);
        var changes = baseline is null
            ? []
            : differ.Diff(walk, await walker.WalkAsync(baseline, root, cancellationToken).ConfigureAwait(false));
        var operations = walk.Endpoints
            .Select(endpoint => new ContractOperationKey(endpoint.SourcePath, endpoint.Method, endpoint.Route, endpoint.OperationId))
            .Distinct()
            .OrderBy(operation => operation.Method, StringComparer.Ordinal)
            .ThenBy(operation => operation.NormalizedRoute, StringComparer.Ordinal)
            .ToArray();
        var edges = new List<CrossStackEdge>();
        var locations = new List<EndpointLocation>();
        foreach (var endpoint in walk.Endpoints)
        {
            var dtoPaths = new List<string>();
            foreach (var name in endpoint.ResponseDtoNames.Distinct(StringComparer.Ordinal))
            {
                if (walk.SchemasByName.TryGetValue(name, out var schema))
                {
                    edges.Add(new CrossStackEdge("endpoint", endpoint.SourcePath, "dto", schema.DocumentPath, "returns_dto", ContractProvenance.Semantic, 1.0));
                    if (!dtoPaths.Contains(schema.DocumentPath, StringComparer.Ordinal))
                        dtoPaths.Add(schema.DocumentPath);
                }
            }

            foreach (var name in endpoint.RequestDtoNames.Distinct(StringComparer.Ordinal))
            {
                if (walk.SchemasByName.TryGetValue(name, out var schema))
                {
                    edges.Add(new CrossStackEdge("endpoint", endpoint.SourcePath, "dto", schema.DocumentPath, "accepts_dto", ContractProvenance.Semantic, 1.0));
                    if (!dtoPaths.Contains(schema.DocumentPath, StringComparer.Ordinal))
                        dtoPaths.Add(schema.DocumentPath);
                }
            }

            locations.Add(new EndpointLocation
            {
                Path = endpoint.SourcePath,
                Line = endpoint.Line,
                Method = endpoint.Method,
                NormalizedRoute = endpoint.Route,
                OperationId = endpoint.OperationId,
                DtoPaths = dtoPaths,
            });
        }

        foreach (var schema in walk.SchemasByName.Values)
        {
            foreach (var derived in schema.DerivedTypes)
            {
                if (walk.SchemasByName.TryGetValue(derived.TypeName, out var derivedSchema))
                    edges.Add(new CrossStackEdge("dto", schema.DocumentPath, "dto", derivedSchema.DocumentPath, "polymorphic_derived", ContractProvenance.Semantic, 1.0));
            }
        }

        var dtoPathsAll = walk.SchemasByName.Values
            .Select(schema => schema.DocumentPath)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        return new Extraction(
            operations,
            changes,
            edges,
            dtoPathsAll,
            [.. walk.SchemasByName.Values.OrderBy(s => s.Name, StringComparer.Ordinal)],
            walk.IsComplete,
            locations
                .DistinctBy(location => location.Method + " " + location.NormalizedRoute + " " + location.Path + ":" + location.Line)
                .OrderBy(location => location.Path, StringComparer.Ordinal)
                .ThenBy(location => location.Line)
                .ThenBy(location => location.Method, StringComparer.Ordinal)
                .ToArray());
    }
}
