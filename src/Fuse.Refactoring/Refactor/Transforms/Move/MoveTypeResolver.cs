using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Transforms;

/// <summary>Resolves the named type at a dotted full name in the project compiling one file.</summary>
internal sealed class MoveTypeResolver
{
    /// <summary>The named type at its new dotted name in the project compiling the file, or null.</summary>
    /// <param name="solution">The solution holding the relocated file.</param>
    /// <param name="file">The current repository path of the file.</param>
    /// <param name="newFullName">The dotted name after the namespace change.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The resolved top-level type, or null when it cannot be found.</returns>
    internal async Task<INamedTypeSymbol?> ResolveTypeAsync(
        Solution solution,
        RepoPath file,
        string newFullName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(newFullName);
        var ids = solution.GetDocumentIdsWithFilePath(file.Absolute);
        var document = ids.Length == 0 ? null : solution.GetDocument(ids[0]);
        if (document is null)
            return null;
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (model is null)
            return null;
        var direct = model.Compilation.Assembly.GetTypeByMetadataName(newFullName)
            ?? model.Compilation.GetTypeByMetadataName(newFullName);
        if (direct is not null)
            return direct;
        var dot = newFullName.LastIndexOf('.');
        var ns = dot < 0 ? string.Empty : newFullName[..dot];
        var name = dot < 0 ? newFullName : newFullName[(dot + 1)..];
        foreach (var candidate in model.Compilation.GetSymbolsWithName(name, SymbolFilter.Type, cancellationToken).OfType<INamedTypeSymbol>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate.ContainingType is not null)
                continue;
            var candidateNs = candidate.ContainingNamespace.IsGlobalNamespace ? string.Empty : candidate.ContainingNamespace.ToDisplayString();
            if (string.Equals(candidateNs, ns, StringComparison.Ordinal))
                return candidate;
        }

        return null;
    }
}
