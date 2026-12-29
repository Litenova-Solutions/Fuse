using Fuse.Navigation.Abstractions.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Abstractions;

/// <summary>
///     Resolves C# symbol locations against one loaded Roslyn <see cref="Solution"/>: the definition a symbol
///     reference points at, the type definition behind a property, field, local, parameter, or method return type,
///     and the incoming and outgoing calls of a method. Locations inside external assemblies resolve to decompiled
///     cached source files. Line and column positions are 1-based.
/// </summary>
public interface ISymbolNavigator
{
    /// <summary>Resolves the definition of the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    /// <param name="solution">The loaded solution whose semantic models resolve the location.</param>
    /// <param name="path">The repository file holding the location.</param>
    /// <param name="line">The 1-based line number of the location.</param>
    /// <param name="column">The 1-based column number of the location.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <returns>The definition location, or null when no symbol is at the location or it cannot be placed.</returns>
    Task<NavigationSymbolLocation?> ResolveDefinitionAsync(
        Solution solution,
        RepoPath path,
        int line,
        int column,
        CancellationToken cancellationToken);

    /// <summary>
    ///     Resolves the type definition behind the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>:
    ///     a property, field, local, parameter, or event names its type, a method names its return type, and a type
    ///     names itself.
    /// </summary>
    /// <param name="solution">The loaded solution whose semantic models resolve the location.</param>
    /// <param name="path">The repository file holding the location.</param>
    /// <param name="line">The 1-based line number of the location.</param>
    /// <param name="column">The 1-based column number of the location.</param>
    /// <param name="cancellationToken">Cancels the resolution and any decompilation.</param>
    /// <returns>The type definition location, or null when the symbol carries no resolvable type.</returns>
    Task<TypeDefinitionResult?> ResolveTypeDefinitionAsync(
        Solution solution,
        RepoPath path,
        int line,
        int column,
        CancellationToken cancellationToken);

    /// <summary>Lists the callers of and callees from the method at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    /// <param name="solution">The loaded solution searched for calls.</param>
    /// <param name="path">The repository file holding the method location.</param>
    /// <param name="line">The 1-based line number of the location.</param>
    /// <param name="column">The 1-based column number of the location.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <returns>The incoming calls and outgoing calls of the resolved method, both empty when no method is at the location.</returns>
    Task<CallHierarchyResult> FindCallHierarchyAsync(
        Solution solution,
        RepoPath path,
        int line,
        int column,
        CancellationToken cancellationToken);
}
