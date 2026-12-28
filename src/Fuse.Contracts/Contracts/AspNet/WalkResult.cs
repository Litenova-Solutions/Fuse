namespace Fuse.Contracts;

/// <summary>The result of walking one solution for endpoints and DTO schemas.</summary>
/// <param name="Endpoints">Endpoints found in the solution.</param>
/// <param name="TypesByName">Type declarations by simple type name.</param>
/// <param name="SchemasByName">DTO schemas built for the types endpoints reference, by type name.</param>
/// <param name="IsComplete">True when every document was walked without a failed syntax or semantic read.</param>
internal sealed record WalkResult(
    IReadOnlyList<EndpointInfo> Endpoints,
    IReadOnlyDictionary<string, List<TypeDeclInfo>> TypesByName,
    IReadOnlyDictionary<string, AspNetEndpointExtractor.DtoSchema> SchemasByName,
    bool IsComplete);
