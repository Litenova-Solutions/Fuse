using System.Collections.Immutable;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Indexing.Abstractions;

/// <summary>
///     Queries candidate documents from the persistent syntax-only token index without loading semantic models.
/// </summary>
public interface ISymbolTokenIndex
{
    /// <summary>How many document entries are currently held in memory.</summary>
    int DocumentCount { get; }

    /// <summary>Ensures every C# document in <paramref name="solution"/> is indexed and current.</summary>
    /// <param name="solution">The solution to index.</param>
    /// <param name="cancellationToken">Cancels indexing.</param>
    Task EnsureIndexedAsync(Solution solution, CancellationToken cancellationToken = default);

    /// <summary>Returns the documents mentioning any of <paramref name="identifiers"/> or deriving from any of <paramref name="baseTypeNames"/>.</summary>
    /// <param name="solution">The solution whose documents are filtered.</param>
    /// <param name="identifiers">Identifier token names to match.</param>
    /// <param name="baseTypeNames">Base type or interface simple names to expand transitively.</param>
    /// <param name="scopeProjects">Optional project filter restricting returned documents.</param>
    ImmutableHashSet<Document> CandidateDocuments(
        Solution solution,
        IEnumerable<string> identifiers,
        IEnumerable<string> baseTypeNames,
        IReadOnlySet<ProjectId>? scopeProjects = null);

    /// <summary>Queries candidates from the entries already held, without parsing or hashing any document.</summary>
    /// <param name="solution">The solution whose documents are filtered.</param>
    /// <param name="identifiers">Identifier token names to match.</param>
    /// <param name="baseTypeNames">Base type or interface simple names to expand transitively.</param>
    /// <param name="scopeProjects">Optional project filter restricting returned documents.</param>
    ImmutableHashSet<Document> CandidateDocumentsSnapshot(
        Solution solution,
        IEnumerable<string> identifiers,
        IEnumerable<string> baseTypeNames,
        IReadOnlySet<ProjectId>? scopeProjects = null);

    /// <summary>Indexes missing or stale documents first, then returns the candidate documents.</summary>
    /// <param name="solution">The solution whose documents are filtered.</param>
    /// <param name="identifiers">Identifier token names to match.</param>
    /// <param name="baseTypeNames">Base type or interface simple names to expand transitively.</param>
    /// <param name="scopeProjects">Optional project filter restricting returned documents.</param>
    /// <param name="cancellationToken">Cancels indexing and filtering.</param>
    Task<ImmutableHashSet<Document>> CandidateDocumentsAsync(
        Solution solution,
        IEnumerable<string> identifiers,
        IEnumerable<string> baseTypeNames,
        IReadOnlySet<ProjectId>? scopeProjects = null,
        CancellationToken cancellationToken = default);

    /// <summary>Returns candidate repository-relative paths mentioning any of <paramref name="identifiers"/> or <paramref name="baseTypeNames"/>.</summary>
    /// <param name="identifiers">Identifier token names to match.</param>
    /// <param name="baseTypeNames">Base type or interface simple names to expand transitively.</param>
    HashSet<string> CandidatePaths(IEnumerable<string> identifiers, IEnumerable<string> baseTypeNames);

    /// <summary>Returns the paths in <paramref name="universe"/> declaring a type that names <paramref name="baseTypeName"/> as a base type.</summary>
    /// <param name="baseTypeName">The base type or interface simple name to match directly.</param>
    /// <param name="universe">The candidate paths narrowing would restrict.</param>
    /// <returns>The matching paths, or null when the index does not cover the universe.</returns>
    IReadOnlyList<RepoPath>? DirectDerivedCandidates(string baseTypeName, IReadOnlyCollection<RepoPath> universe);
}
