namespace Fuse.Contracts.Model;

/// <summary>Document-scoped identity of one HTTP operation across ASP.NET Core and OpenAPI documents.</summary>
/// <param name="DocumentPath">Repository-relative OpenAPI document path (or synthetic <c>semantic</c> document key).</param>
/// <param name="Method">Uppercase HTTP method (for example, <c>GET</c>, <c>POST</c>).</param>
/// <param name="NormalizedRoute">Normalized route template with constraints stripped (for example, <c>/api/orders/{id}</c>).</param>
/// <param name="OperationId">Optional OpenAPI <c>operationId</c> or controller action name.</param>
internal sealed record ContractOperationKey(
    string DocumentPath,
    string Method,
    string NormalizedRoute,
    string? OperationId = null);
