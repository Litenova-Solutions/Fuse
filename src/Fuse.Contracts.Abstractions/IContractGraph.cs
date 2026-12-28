using Fuse.Paths;
namespace Fuse.Contracts.Abstractions;

/// <summary>Queries live cross-stack relationships between ASP.NET Core endpoints, OpenAPI specs, and frontend clients.</summary>
public interface IContractGraph
{
    /// <summary>Finds frontend client locations linked to a backend symbol or file.</summary>
    IReadOnlyList<CrossStackNavigationLink> FindFrontendConsumersForBackendFile(RepoPath backendPath, int line);

    /// <summary>Finds backend endpoint locations linked to a frontend client file.</summary>
    IReadOnlyList<CrossStackNavigationLink> FindBackendEndpointsForFrontendFile(RepoPath frontendPath, int line);
}
