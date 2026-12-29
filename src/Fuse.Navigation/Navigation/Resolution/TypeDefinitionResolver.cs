using Fuse.Navigation.Abstractions;
using Fuse.Navigation.Abstractions.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Resolution;

/// <summary>
///     Resolves the type definition behind the symbol at a location: a property, field, local, parameter, or event
///     names its type, a method names its return type, and a type names itself. Source types answer from their
///     declaring file; external types answer from the decompiler's cached file.
/// </summary>
internal sealed class TypeDefinitionResolver
{
    private readonly ISymbolDecompiler _decompiler;

    /// <summary>Creates a type definition resolver over a symbol decompiler for external types.</summary>
    public TypeDefinitionResolver(ISymbolDecompiler decompiler)
    {
        ArgumentNullException.ThrowIfNull(decompiler);
        _decompiler = decompiler;
    }

    /// <summary>Resolves the type definition behind the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    internal async Task<TypeDefinitionResult?> ResolveAsync(Solution solution, RepoPath path, int line, int column, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line, column, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
            return null;
        var typeSymbol = TypeSymbolOf(resolved.Symbol);
        if (typeSymbol is null)
            return null;
        var displayName = typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        foreach (var location in typeSymbol.Locations)
        {
            if (!location.IsInSource || location.SourceTree?.FilePath is null)
                continue;
            var span = location.GetLineSpan();
            var project = solution.GetDocument(location.SourceTree)?.Project.Name ?? resolved.Document.Project.Name;
            return new TypeDefinitionResult
            {
                TypeDisplayName = displayName,
                IsDecompiled = false,
                Location = new NavigationSymbolLocation
                {
                    FilePath = location.SourceTree.FilePath,
                    Line = span.StartLinePosition.Line + 1,
                    Column = span.StartLinePosition.Character + 1,
                    Kind = "typeDefinition",
                    DisplayName = displayName,
                    Project = project,
                },
            };
        }

        var compilation = await resolved.Document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
            return null;
        var decompiled = await _decompiler.DecompileToCachedFileAsync(typeSymbol, compilation, cancellationToken).ConfigureAwait(false);
        if (decompiled is null)
            return null;
        return new TypeDefinitionResult
        {
            TypeDisplayName = displayName,
            IsDecompiled = true,
            Location = new NavigationSymbolLocation
            {
                FilePath = decompiled.FilePath,
                Line = decompiled.Line + 1,
                Column = decompiled.Column + 1,
                Kind = "typeDefinition",
                DisplayName = displayName,
                Project = null,
            },
        };
    }

    /// <summary>The type symbol <paramref name="symbol"/> carries: its own type, its return type for a method, or itself for a type.</summary>
    private static ISymbol? TypeSymbolOf(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol type => type,
        IPropertySymbol property => property.Type,
        IFieldSymbol field => field.Type,
        ILocalSymbol local => local.Type,
        IParameterSymbol parameter => parameter.Type,
        IEventSymbol evt => evt.Type,
        IMethodSymbol method => method.ReturnType,
        _ => null,
    };
}
