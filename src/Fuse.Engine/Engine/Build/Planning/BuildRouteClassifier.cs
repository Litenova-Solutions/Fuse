using Fuse.Protocol.Swarm;
namespace Fuse.Engine.Build;

/// <summary>
///     Routes a build verification: the coalesced MSBuild route when the request names at least one
///     <c>.csproj</c> target, else the client fallback. A request the virtual build can verify routes
///     there instead; the coordinator only sees requests that fall back to MSBuild or force it. The
///     classification is pure.
/// </summary>
internal static class BuildRouteClassifier
{
    /// <summary>
    ///     The route this coordinator gives <paramref name="request"/>: <see cref="BuildRoute.CoalescedMsBuild"/>
    ///     when it names at least one <c>.csproj</c> target, else <see cref="BuildRoute.Fallback"/>. A request the
    ///     virtual build can verify routes there instead; this coordinator only sees the requests that fall back to
    ///     MSBuild or force it.
    /// </summary>
    /// <param name="request">The verification request to route.</param>
    internal static BuildRoute RouteFor(BuildVerifyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Projects.Any(project =>
            !string.IsNullOrWhiteSpace(project) && project.TrimEnd().EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            ? BuildRoute.CoalescedMsBuild
            : BuildRoute.Fallback;
    }
}
