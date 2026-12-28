using Fuse.Failures;
using Fuse.Navigation.Abstractions.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Abstractions;

/// <summary>
///     Inspects the C# symbol at one location in a loaded <see cref="Solution"/>: its definitions, its
///     implementations, overrides, and derived types, and its semantic references capped at a requested count.
/// </summary>
public interface ICodeInspector
{
    /// <summary>Inspects the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    /// <param name="solution">The loaded solution searched for definitions and references.</param>
    /// <param name="root">The repository owning the files, for canonical paths.</param>
    /// <param name="path">The repository file holding the location.</param>
    /// <param name="line">The 1-based line number of the location.</param>
    /// <param name="column">The 1-based column number of the location.</param>
    /// <param name="includeImplementations">True to include implementations, overrides, and derived types.</param>
    /// <param name="maxReferences">Maximum references returned, from 1 to 10000.</param>
    /// <param name="cancellationToken">Cancels resolving and searching.</param>
    /// <returns>The definitions, implementations, and capped references of the resolved symbol.</returns>
    /// <exception cref="FuseException">No symbol is at the location.</exception>
    Task<SymbolInspectionResult> InspectAsync(
        Solution solution,
        RepoRoot root,
        RepoPath path,
        int line,
        int column,
        bool includeImplementations,
        int maxReferences,
        CancellationToken cancellationToken);
}
