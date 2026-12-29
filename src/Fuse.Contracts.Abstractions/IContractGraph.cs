using Fuse.Paths;
namespace Fuse.Contracts.Abstractions;

/// <summary>Queries live cross-stack relationships between ASP.NET Core endpoints, OpenAPI specs, and frontend clients.</summary>
public interface IContractGraph
{
    /// <summary>Finds frontend client locations linked to a backend symbol or file.</summary>
    /// <param name="backendPath">Repository-relative backend file (endpoint, DTO, or OpenAPI artifact).</param>
    /// <param name="line">1-based endpoint declaration line in <paramref name="backendPath"/>, or 0 for the whole file. When the line names an endpoint, only that endpoint's DTO subgraph is followed.</param>
    /// <returns>Generated client and frontend caller links, ordered by path and line.</returns>
    IReadOnlyList<CrossStackNavigationLink> FindFrontendConsumersForBackendFile(RepoPath backendPath, int line);

    /// <summary>Finds backend endpoint locations linked to a frontend client file.</summary>
    /// <param name="frontendPath">Repository-relative frontend file that imports a generated client or a wrapper around one.</param>
    /// <param name="line">1-based import line in <paramref name="frontendPath"/>, or 0 when unknown. Links are file-level, so the line does not narrow the result.</param>
    /// <returns>Endpoint and OpenAPI operation links, ordered by path and line.</returns>
    IReadOnlyList<CrossStackNavigationLink> FindBackendEndpointsForFrontendFile(RepoPath frontendPath, int line);

    /// <summary>Finds frontend client locations linked to one HTTP operation, for an endpoint Code Lens count.</summary>
    /// <param name="method">Uppercase HTTP method (for example, <c>GET</c>).</param>
    /// <param name="normalizedRoute">Normalized route template (for example, <c>/api/orders/{id}</c>).</param>
    /// <returns>Generated client and frontend caller links for the operation, ordered by path and line.</returns>
    IReadOnlyList<CrossStackNavigationLink> FindFrontendConsumersForEndpoint(string method, string normalizedRoute);

    /// <summary>Finds backend endpoint locations for one HTTP operation, for navigation from a generated client.</summary>
    /// <param name="method">Uppercase HTTP method (for example, <c>GET</c>).</param>
    /// <param name="normalizedRoute">Normalized route template (for example, <c>/api/orders/{id}</c>).</param>
    /// <returns>Semantic endpoint links when the operation is declared in code, otherwise the OpenAPI artifact links that declare it.</returns>
    IReadOnlyList<CrossStackNavigationLink> FindBackendEndpointsForOperation(string method, string normalizedRoute);
}
