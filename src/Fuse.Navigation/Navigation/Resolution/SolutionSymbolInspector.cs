using Fuse.Failures;
using Fuse.Navigation.Abstractions;
using Fuse.Navigation.Abstractions.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Resolution;

/// <summary>
///     Inspects the symbol at one location in a loaded <see cref="Solution"/>: its definitions, its
///     implementations, overrides, and derived types, and its semantic references capped at a requested count.
/// </summary>
internal sealed class SolutionSymbolInspector : ICodeInspector
{
    /// <summary>The whole-solution scope: an empty project set searches every loaded C# project.</summary>
    private static readonly HashSet<ProjectId> WholeSolution = [];

    /// <summary>Creates a solution symbol inspector. Inspecting holds no state, so one value serves every request.</summary>
    public SolutionSymbolInspector()
    {
    }

    /// <summary>Inspects the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    /// <exception cref="FuseException">No symbol is at the location.</exception>
    public async Task<SymbolInspectionResult> InspectAsync(Solution solution, RepoRoot root, RepoPath path, int line, int column, bool includeImplementations, int maxReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line, column, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
            throw new FuseException(ErrorCode.InvalidPath, $"No symbol is at {path.Relative}:{line}:{column}.");
        var symbol = resolved.Symbol;
        var displayName = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var take = Math.Clamp(maxReferences, 1, 10000);

        var definitionsTask = DefinitionsAsync(solution, symbol, resolved, displayName, cancellationToken);
        var implementationsTask = includeImplementations
            ? ImplementationsAsync(solution, symbol, displayName, cancellationToken)
            : Task.FromResult(new List<NavigationSymbolLocation>());
        var referencesTask = WorkingReferenceFinder.FindReferencesCappedAsync(solution, symbol, WholeSolution, null, take, cancellationToken);
        await Task.WhenAll(definitionsTask, implementationsTask, referencesTask).ConfigureAwait(false);

        var definitions = await definitionsTask.ConfigureAwait(false);
        var implementations = await implementationsTask.ConfigureAwait(false);
        var (hits, totalReferences) = await referencesTask.ConfigureAwait(false);
        var references = new List<NavigationSymbolLocation>(hits.Count);
        foreach (var hit in hits)
        {
            if (hit.Document.FilePath is null)
                continue;
            references.Add(new NavigationSymbolLocation
            {
                FilePath = hit.Document.FilePath,
                Line = hit.Line,
                Column = hit.Column,
                Kind = hit.Kind,
                DisplayName = displayName,
                Project = hit.Document.Project.Name,
            });
        }

        definitions.Sort(CompareLocations);
        implementations.Sort(CompareLocations);
        references.Sort(CompareLocations);
        return new SymbolInspectionResult
        {
            SymbolKind = SymbolInspector.SymbolKindOf(symbol),
            DisplayName = displayName,
            OwningProject = resolved.Document.Project.Name,
            DocSummary = SymbolInspector.DocSummaryOf(symbol),
            Definitions = definitions,
            Implementations = implementations,
            References = references,
            TotalReferenceCount = totalReferences,
        };
    }

    /// <summary>Every declaring location of the symbol, including partial parts.</summary>
    private static async Task<List<NavigationSymbolLocation>> DefinitionsAsync(Solution solution, ISymbol symbol, ResolvedLocationSymbol resolved, string displayName, CancellationToken cancellationToken)
    {
        var definitions = new List<NavigationSymbolLocation>();
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource || location.SourceTree?.FilePath is null)
                continue;
            var project = solution.GetDocument(location.SourceTree)?.Project.Name ?? resolved.Document.Project.Name;
            var text = await location.SourceTree.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var position = text.Lines.GetLinePosition(location.SourceSpan.Start);
            definitions.Add(new NavigationSymbolLocation
            {
                FilePath = location.SourceTree.FilePath,
                Line = position.Line + 1,
                Column = position.Character + 1,
                Kind = "definition",
                DisplayName = displayName,
                Project = project,
            });
        }

        return definitions;
    }

    /// <summary>Every implementation, override, and derived type of the symbol in the whole solution.</summary>
    private static async Task<List<NavigationSymbolLocation>> ImplementationsAsync(Solution solution, ISymbol symbol, string displayName, CancellationToken cancellationToken)
    {
        var hits = new List<WorkingReferenceFinder.ReferenceHit>();
        if (symbol is INamedTypeSymbol namedType)
        {
            hits.AddRange(await WorkingReferenceFinder.FindDerivedTypesAsync(solution, namedType, WholeSolution, cancellationToken).ConfigureAwait(false));
            if (namedType.TypeKind == TypeKind.Interface || namedType.IsAbstract)
                hits.AddRange(await WorkingReferenceFinder.FindImplementationsAsync(solution, namedType, WholeSolution, cancellationToken).ConfigureAwait(false));
        }
        else if (SymbolInspector.IsOverridable(symbol))
        {
            hits.AddRange(await WorkingReferenceFinder.FindImplementationsAsync(solution, symbol, WholeSolution, cancellationToken).ConfigureAwait(false));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<NavigationSymbolLocation>();
        foreach (var hit in hits)
        {
            if (hit.Document.FilePath is null)
                continue;
            var key = hit.Document.FilePath + ":" + hit.Span.Start + ":" + hit.Kind;
            if (!seen.Add(key))
                continue;
            results.Add(new NavigationSymbolLocation
            {
                FilePath = hit.Document.FilePath,
                Line = hit.Line,
                Column = hit.Column,
                Kind = hit.Kind,
                DisplayName = displayName,
                Project = hit.Document.Project.Name,
            });
        }

        return results;
    }

    /// <summary>Locations ordered by file path, line, and column.</summary>
    private static int CompareLocations(NavigationSymbolLocation left, NavigationSymbolLocation right)
    {
        var path = string.Compare(left.FilePath, right.FilePath, StringComparison.Ordinal);
        if (path != 0)
            return path;
        var line = left.Line.CompareTo(right.Line);
        return line != 0 ? line : left.Column.CompareTo(right.Column);
    }
}
