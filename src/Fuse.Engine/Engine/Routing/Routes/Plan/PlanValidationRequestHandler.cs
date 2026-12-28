using Fuse.Paths;
using Fuse.Planning;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
namespace Fuse.Engine.Routing;

/// <summary>
///     Validates a stored plan without writing: slice ownership is disjoint, dependencies name earlier
///     waves, compressed patterns never overlap and never claim a file outside their slice, pattern counts
///     fit the decided maximum, and the plan's base still reads as the current HEAD.
/// </summary>
internal sealed class PlanValidationRequestHandler : IEngineRequestHandler
{
    private readonly PlanRouteContext _context;

    /// <summary>Creates the handler over the shared plan context.</summary>
    /// <param name="context">The shared plan context.</param>
    public PlanValidationRequestHandler(PlanRouteContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public bool CanHandle(EngineRequest request) => request is EngineRequest.PlanValidate;

    /// <inheritdoc />
    public async Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken) =>
        await ValidateAsync((EngineRequest.PlanValidate)request, cancellationToken).ConfigureAwait(false);

    /// <summary>
    ///     Validates a stored plan without writing: slice ownership is disjoint, dependencies name earlier
    ///     waves, compressed patterns of different slices never overlap under the filesystem case rule and
    ///     never claim a file outside their slice, pattern counts fit the decided maximum, and the plan's base
    ///     still reads as the current HEAD. A torn final ledger line is recovered, not an error.
    /// </summary>
    /// <param name="request">The validate request.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The validation report, or an unanswered refusal.</returns>
    internal async Task<EngineResponse> ValidateAsync(
        EngineRequest.PlanValidate request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _context.ReplayOrRefuseAsync(request.PlanId, cancellationToken).ConfigureAwait(false);
            if (replay is null)
                return PlanRouteContext.Refused(PlanRouteContext.PlanMissingMessage(request.PlanId));
            var plan = replay.Plan;
            var errors = new List<string>();
            var caseSensitive = !_context.Root.VolumeIsCaseInsensitive;
            var comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var ownedBy = new Dictionary<string, string>(comparer);
            foreach (var slice in plan.Slices)
            {
                foreach (var file in slice.OwnedFiles)
                {
                    if (ownedBy.TryGetValue(file, out var owner))
                        errors.Add($"file '{file}' is owned by both '{owner}' and '{slice.SliceId}'");
                    else
                        ownedBy[file] = slice.SliceId;
                }

                if (slice.CompressedPatterns.Count > PatternCompressor.MaxPatterns)
                    errors.Add($"slice '{slice.SliceId}' carries {slice.CompressedPatterns.Count} compressed patterns, more than the decided maximum of {PatternCompressor.MaxPatterns}");
            }

            var waveById = plan.Slices.ToDictionary(slice => slice.SliceId, slice => slice.Wave, StringComparer.Ordinal);
            foreach (var slice in plan.Slices)
            {
                foreach (var dependency in slice.Dependencies)
                {
                    if (!waveById.TryGetValue(dependency, out var dependencyWave))
                        errors.Add($"slice '{slice.SliceId}' depends on '{dependency}', which is not in the plan");
                    else if (dependencyWave >= slice.Wave)
                        errors.Add($"slice '{slice.SliceId}' in wave {slice.Wave} depends on '{dependency}' in wave {dependencyWave}, which is not an earlier wave");
                }
            }

            var universe = plan.Slices.SelectMany(slice => slice.OwnedFiles)
                .Concat(plan.UnownedFiles)
                .Distinct(comparer)
                .ToArray();
            foreach (var slice in plan.Slices)
            {
                foreach (var pattern in slice.CompressedPatterns)
                {
                    if (!GlobOverlapProver.Validate(pattern, out var patternError))
                    {
                        errors.Add($"slice '{slice.SliceId}': {patternError}");
                        continue;
                    }

                    foreach (var file in universe)
                    {
                        if (ownedBy.TryGetValue(file, out var owner)
                            && owner != slice.SliceId
                            && PathPattern.Matches(pattern, file))
                            errors.Add($"pattern '{pattern}' of slice '{slice.SliceId}' claims '{file}', which slice '{owner}' owns");
                    }
                }
            }

            for (var i = 0; i < plan.Slices.Count; i++)
            {
                for (var j = i + 1; j < plan.Slices.Count; j++)
                {
                    var overlap = GlobOverlapProver.FindOverlap(
                        plan.Slices[i].CompressedPatterns, plan.Slices[j].CompressedPatterns, caseSensitive);
                    if (overlap is { } pair)
                        errors.Add($"slices '{plan.Slices[i].SliceId}' and '{plan.Slices[j].SliceId}' overlap on patterns '{pair.First}' and '{pair.Second}'");
                }
            }

            if (_context.Workspace is not null
                && !string.IsNullOrEmpty(plan.BaseHeadOid)
                && _context.Workspace.PinGeneration().Head is { } head
                && !string.Equals(head, plan.BaseHeadOid, StringComparison.Ordinal))
                errors.Add($"plan '{plan.PlanId}' was compiled at {plan.BaseHeadOid} but HEAD is now {head}");

            var message = errors.Count == 0
                ? $"plan '{plan.PlanId}' is valid: {plan.Slices.Count} slice(s), {plan.UnownedFiles.Count} unowned file(s)"
                : $"plan '{plan.PlanId}' has {errors.Count} validation error(s)";
            if (replay.TornTailBytes > 0)
                message += "; recovered a torn final ledger line";
            return new EngineResponse.PlanReportAnswered(PlanReportMapper.Build(
                "validated", replay, message, valid: errors.Count == 0, errors: [.. errors]));
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan validate failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
    }
}
