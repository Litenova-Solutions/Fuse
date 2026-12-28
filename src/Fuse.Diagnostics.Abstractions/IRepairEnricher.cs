using Fuse.Check.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Diagnostics.Abstractions;

/// <summary>
///     Attaches a repair packet to each error that supports one: a small source window around the error and, for the
///     compiler errors agents fix most, the members, overloads, using directives or interface stub that fix it.
/// </summary>
public interface IRepairEnricher
{
    /// <summary>Each error in <paramref name="errors"/> with its repair packet attached where one can be built, in the same order.</summary>
    /// <param name="solution">The solution the errors were bound in, read for the packet's candidates.</param>
    /// <param name="root">The repository, which turns an error's repository-relative path into its document.</param>
    /// <param name="errors">The errors to enrich.</param>
    /// <param name="cancellationToken">Cancels building the packets.</param>
    /// <returns>The errors with a repair packet where the error supports one.</returns>
    Task<IReadOnlyList<CompilerError>> AttachRepairPacketsAsync(Solution solution, RepoRoot root, IReadOnlyList<CompilerError> errors, CancellationToken cancellationToken);
}
