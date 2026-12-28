using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
namespace Fuse.Engine.Routing;

/// <summary>
///     One engine capability that answers the requests it can handle. The router dispatches a scheduled
///     request to the first handler whose <see cref="CanHandle"/> accepts it, in place of one route class
///     answering every request of a feature area.
/// </summary>
internal interface IEngineRequestHandler
{
    /// <summary>True when this handler answers <paramref name="request"/>.</summary>
    /// <param name="request">The request to test.</param>
    bool CanHandle(EngineRequest request);

    /// <summary>Answers <paramref name="request"/>, which <see cref="CanHandle"/> accepted.</summary>
    /// <param name="request">The request to answer.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels the answer.</param>
    Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken);
}
