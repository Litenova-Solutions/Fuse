using Fuse.Check.Model;
using Fuse.Diagnostics.Abstractions;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Check.Enrichment;

/// <summary>
///     The <see cref="IRepairEnricher"/> implementation: a stateless adapter over <see cref="RepairPackets"/>, so the
///     check pipeline attaches packets to its introduced errors (cause and generated file included) through the same
///     code the public interface exposes on plain compiler errors.
/// </summary>
internal sealed class RepairEnricher : IRepairEnricher
{
    /// <summary>Each error with its repair packet attached where one can be built, in the same order.</summary>
    /// <param name="solution">The solution the errors were bound in, read for the packet's candidates.</param>
    /// <param name="root">The repository, which turns an error's repository-relative path into its document.</param>
    /// <param name="errors">The errors to enrich.</param>
    /// <param name="cancellationToken">Cancels building the packets.</param>
    /// <returns>The errors with a repair packet where the error supports one.</returns>
    public async Task<IReadOnlyList<CompilerError>> AttachRepairPacketsAsync(Solution solution, RepoRoot root, IReadOnlyList<CompilerError> errors, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(errors);
        var wrapped = errors.Select(error => new IntroducedError(error)).ToList();
        var attached = await RepairPackets.AttachAsync(solution, root, wrapped, cancellationToken).ConfigureAwait(false);
        return [.. attached.Select(entry => entry.Error)];
    }

    /// <summary>
    ///     Each introduced error with its repair packet attached where one can be built, its cause and generated
    ///     file kept, in the same order.
    /// </summary>
    public Task<IReadOnlyList<IntroducedError>> AttachAsync(Solution solution, RepoRoot root, IReadOnlyList<IntroducedError> errors, CancellationToken cancellationToken) =>
        RepairPackets.AttachAsync(solution, root, errors, cancellationToken);
}
