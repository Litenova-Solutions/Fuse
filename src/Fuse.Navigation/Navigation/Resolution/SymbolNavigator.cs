using Fuse.Navigation.Abstractions;
using Fuse.Navigation.Abstractions.Model;
using Fuse.Navigation.Decompilation;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Resolution;

/// <summary>
///     Resolves definitions and type definitions against one loaded <see cref="Solution"/>, falling back to the
///     decompiler's cached files for external assembly symbols, and builds call hierarchies for methods.
/// </summary>
internal sealed class SymbolNavigator : ISymbolNavigator
{
    private readonly TypeDefinitionResolver _typeDefinitions;
    private readonly ISymbolDecompiler _decompiler;

    /// <summary>Creates a symbol navigator with the ILSpy decompiler for external symbols.</summary>
    public SymbolNavigator()
        : this(new IlSpySymbolDecompiler())
    {
    }

    /// <summary>Creates a symbol navigator over <paramref name="decompiler"/> for external assembly symbols.</summary>
    public SymbolNavigator(ISymbolDecompiler decompiler)
    {
        ArgumentNullException.ThrowIfNull(decompiler);
        _decompiler = decompiler;
        _typeDefinitions = new TypeDefinitionResolver(decompiler);
    }

    /// <summary>Resolves the definition of the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    public async Task<NavigationSymbolLocation?> ResolveDefinitionAsync(Solution solution, RepoPath path, int line, int column, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line, column, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
            return null;
        var symbol = resolved.Symbol;
        var displayName = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource || location.SourceTree?.FilePath is null)
                continue;
            var span = location.GetLineSpan();
            var project = solution.GetDocument(location.SourceTree)?.Project.Name ?? resolved.Document.Project.Name;
            return new NavigationSymbolLocation
            {
                FilePath = location.SourceTree.FilePath,
                Line = span.StartLinePosition.Line + 1,
                Column = span.StartLinePosition.Character + 1,
                Kind = "definition",
                DisplayName = displayName,
                Project = project,
            };
        }

        var compilation = await resolved.Document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
            return null;
        var decompiled = await _decompiler.DecompileToCachedFileAsync(symbol, compilation, cancellationToken).ConfigureAwait(false);
        if (decompiled is null)
            return null;
        return new NavigationSymbolLocation
        {
            FilePath = decompiled.FilePath,
            Line = decompiled.Line + 1,
            Column = decompiled.Column + 1,
            Kind = "definition",
            DisplayName = displayName,
            Project = null,
        };
    }

    /// <summary>Resolves the type definition behind the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    public Task<TypeDefinitionResult?> ResolveTypeDefinitionAsync(Solution solution, RepoPath path, int line, int column, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        return _typeDefinitions.ResolveAsync(solution, path, line, column, cancellationToken);
    }

    /// <summary>The incoming and outgoing calls of the method at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    public Task<CallHierarchyResult> FindCallHierarchyAsync(Solution solution, RepoPath path, int line, int column, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        return CallHierarchyFinder.FindAsync(solution, path, line, column, cancellationToken);
    }
}
