using Fuse.Protocol.Requests;
namespace Fuse.Engine.Build;

/// <summary>
///     How an <see cref="EngineRequest.VerifyBuild"/> request is verified: in the warm Roslyn compilation, by one
///     coalesced MSBuild build shared with the callers that arrived in the same window, or not by the engine at all.
///     <see cref="VirtualBuildRunner"/> picks <see cref="RoslynVirtual"/> when the target closure has only C# source
///     changes and the caller did not force MSBuild; every other eligible request goes to
///     <see cref="CoalescedBuildCoordinator"/> as <see cref="CoalescedMsBuild"/>, and a request naming no
///     <c>.csproj</c> target goes nowhere as <see cref="Fallback"/>.
/// </summary>
internal enum BuildRoute
{
    /// <summary>Verify in the warm Roslyn compilation with no MSBuild process.</summary>
    RoslynVirtual,

    /// <summary>Verify with the one MSBuild build the coalesced build coordinator runs for its batch.</summary>
    CoalescedMsBuild,

    /// <summary>The engine does not verify the request; the client falls back to its own MSBuild build.</summary>
    Fallback,
}
