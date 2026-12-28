using System.Collections.Immutable;
using Fuse.Ide.Support;
using Fuse.Navigation;
using Fuse.Navigation.Abstractions;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
namespace Fuse.Ide.Navigation;

/// <summary>
///     Resolves upward (base classes, implemented interfaces, overridden/interface base members) and downward
///     (transitive derived classes, derived interfaces, concrete implementations, and member overrides) inheritance
///     relationships for LSP navigation, hover cards, and clickable Code Lenses.
/// </summary>
internal sealed class SymbolInheritanceResolver
{
    internal sealed record DerivedEntry(LspLocation Location, string DisplayName, string Kind);

    private readonly LspRangeMapper _rangeMapper;

    public SymbolInheritanceResolver(LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _rangeMapper = rangeMapper;
    }

    internal static HashSet<ProjectId> DependentProjectIds(Solution solution, ISymbol symbol, ProjectId fallbackProjectId)
    {
        var declaringIds = new HashSet<ProjectId>();
        foreach (var location in symbol.Locations)
        {
            if (location.IsInSource && location.SourceTree is { } tree && solution.GetDocument(tree) is { } doc)
                declaringIds.Add(doc.Project.Id);
        }

        if (declaringIds.Count == 0)
            declaringIds.Add(fallbackProjectId);

        var depGraph = solution.GetProjectDependencyGraph();
        var scope = new HashSet<ProjectId>(declaringIds);
        foreach (var declaringId in declaringIds)
            scope.UnionWith(depGraph.GetProjectsThatTransitivelyDependOnThisProject(declaringId));
        return scope;
    }

    internal static bool CanHaveDerivedOrImplementations(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Interface } => true,
        INamedTypeSymbol { IsAbstract: true } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: false } => true,
        IMethodSymbol { IsAbstract: true } or IMethodSymbol { IsVirtual: true } or IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } => true,
        IPropertySymbol { IsAbstract: true } or IPropertySymbol { IsVirtual: true } or IPropertySymbol { ContainingType.TypeKind: TypeKind.Interface } => true,
        IEventSymbol { IsAbstract: true } or IEventSymbol { IsVirtual: true } or IEventSymbol { ContainingType.TypeKind: TypeKind.Interface } => true,
        _ => false,
    };

    /// <summary>
    ///     Collects direct base symbols (base class + direct implemented interfaces for types; overridden base member
    ///     + implemented interface members for methods, properties, and events).
    /// </summary>
    internal static IReadOnlyList<ISymbol> FindBaseSymbols(ISymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        var results = new List<ISymbol>();

        switch (symbol)
        {
            case INamedTypeSymbol namedType:
                var target = namedType.OriginalDefinition;
                if (target.BaseType is { } baseType && !IsImplicitFrameworkRoot(baseType))
                    results.Add(baseType.OriginalDefinition);
                foreach (var iface in target.Interfaces)
                    results.Add(iface.OriginalDefinition);
                break;

            case IMethodSymbol method:
                if (method.OverriddenMethod is { } overriddenMethod)
                    results.Add(overriddenMethod.OriginalDefinition);
                foreach (var explicitImpl in method.ExplicitInterfaceImplementations)
                    results.Add(explicitImpl.OriginalDefinition);
                CollectImplicitInterfaceMembers(method, results);
                break;

            case IPropertySymbol property:
                if (property.OverriddenProperty is { } overriddenProp)
                    results.Add(overriddenProp.OriginalDefinition);
                foreach (var explicitImpl in property.ExplicitInterfaceImplementations)
                    results.Add(explicitImpl.OriginalDefinition);
                CollectImplicitInterfaceMembers(property, results);
                break;

            case IEventSymbol ev:
                if (ev.OverriddenEvent is { } overriddenEvent)
                    results.Add(overriddenEvent.OriginalDefinition);
                foreach (var explicitImpl in ev.ExplicitInterfaceImplementations)
                    results.Add(explicitImpl.OriginalDefinition);
                CollectImplicitInterfaceMembers(ev, results);
                break;
        }

        // Deduplicate by symbol equality while preserving declaration order.
        var unique = new List<ISymbol>(results.Count);
        foreach (var candidate in results)
        {
            if (!unique.Any(existing => SymbolEqualityComparer.Default.Equals(existing, candidate)))
                unique.Add(candidate);
        }

        return unique;
    }

    internal async Task<IReadOnlyList<LspLocation>> ResolveBaseLocationsAsync(
        Solution solution,
        ISymbol symbol,
        Project contextProject,
        ISymbolDecompiler? decompiler,
        CancellationToken cancellationToken)
    {
        var baseSymbols = FindBaseSymbols(symbol);
        if (baseSymbols.Count == 0)
            return [];

        var locations = new List<LspLocation>();
        Compilation? compilation = null;
        foreach (var baseSymbol in baseSymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var addedSource = false;
            foreach (var loc in baseSymbol.Locations)
            {
                if (_rangeMapper.ToLocation(loc) is { } mapped)
                {
                    locations.Add(mapped);
                    addedSource = true;
                }
            }

            if (!addedSource && decompiler is not null)
            {
                compilation ??= await contextProject.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                if (compilation is not null)
                {
                    var decompiled = await decompiler.DecompileToCachedFileAsync(baseSymbol, compilation, cancellationToken).ConfigureAwait(false);
                    if (decompiled is not null)
                    {
                        locations.Add(new LspLocation
                        {
                            FilePath = decompiled.FilePath,
                            Range = new LspRange
                            {
                                StartLine = Math.Max(0, decompiled.Line),
                                StartCharacter = Math.Max(0, decompiled.Column),
                                EndLine = Math.Max(0, decompiled.Line),
                                EndCharacter = Math.Max(0, decompiled.Column) + Math.Max(1, baseSymbol.Name.Length),
                            },
                        });
                    }
                }
            }
        }

        return DedupeLocations(locations);
    }

    /// <summary>
    ///     Finds all transitive derived classes, derived interfaces, concrete interface implementations,
    ///     and member overrides across <paramref name="scopeProjectIds"/>.
    /// </summary>
    internal async Task<IReadOnlyList<DerivedEntry>> FindDerivedAndImplementationsAsync(
        Solution solution,
        ISymbol symbol,
        IReadOnlySet<ProjectId> scopeProjectIds,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);

        var entries = new List<DerivedEntry>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (symbol is INamedTypeSymbol namedType)
        {
            var targetType = namedType.OriginalDefinition;
            var derivedHits = await WorkingReferenceFinder.FindDerivedTypesAsync(
                solution,
                targetType,
                scopeProjectIds,
                cancellationToken,
                tokenIndex).ConfigureAwait(false);

            foreach (var hit in derivedHits)
            {
                if (hit.Document.FilePath is not { Length: > 0 } hitPath)
                    continue;
                var hitText = await hit.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var range = _rangeMapper.FromSpan(hitText, hit.Span);
                var key = hitPath + "|" + range.StartLine + ":" + range.StartCharacter;
                if (seenKeys.Add(key))
                {
                    var name = hitText.GetSubText(hit.Span).ToString();
                    entries.Add(new DerivedEntry(
                        new LspLocation { FilePath = hitPath, Range = range },
                        name,
                        hit.Kind));
                }
            }

            if (targetType.TypeKind == TypeKind.Interface)
            {
                var scopeProjects = solution.Projects
                    .Where(p => scopeProjectIds.Contains(p.Id))
                    .ToImmutableHashSet();
                var derivedInterfaces = await SymbolFinder.FindDerivedInterfacesAsync(
                    targetType,
                    solution,
                    transitive: true,
                    scopeProjects,
                    cancellationToken).ConfigureAwait(false);

                foreach (var derivedIface in derivedInterfaces)
                {
                    foreach (var loc in derivedIface.Locations)
                    {
                        if (_rangeMapper.ToLocation(loc) is not { } mapped)
                            continue;
                        var key = mapped.FilePath + "|" + mapped.Range.StartLine + ":" + mapped.Range.StartCharacter;
                        if (seenKeys.Add(key))
                            entries.Add(new DerivedEntry(mapped, derivedIface.Name, "derived"));
                    }
                }
            }

            return entries;
        }

        var implHits = await WorkingReferenceFinder.FindImplementationsAsync(
            solution,
            symbol,
            scopeProjectIds,
            cancellationToken,
            tokenIndex).ConfigureAwait(false);

        foreach (var hit in implHits)
        {
            if (hit.Document.FilePath is not { Length: > 0 } hitPath)
                continue;
            var hitText = await hit.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var range = _rangeMapper.FromSpan(hitText, hit.Span);
            var key = hitPath + "|" + range.StartLine + ":" + range.StartCharacter;
            if (seenKeys.Add(key))
            {
                var name = hitText.GetSubText(hit.Span).ToString();
                entries.Add(new DerivedEntry(
                    new LspLocation { FilePath = hitPath, Range = range },
                    name,
                    hit.Kind));
            }
        }

        return entries;
    }

    internal static List<LspLocation> DedupeLocations(List<LspLocation> locations)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<LspLocation>(locations.Count);
        foreach (var loc in locations)
        {
            var key = loc.FilePath + "|" + loc.Range.StartLine + ":" + loc.Range.StartCharacter;
            if (seen.Add(key))
                unique.Add(loc);
        }

        return unique;
    }

    private static void CollectImplicitInterfaceMembers(ISymbol member, List<ISymbol> into)
    {
        if (member.ContainingType is not { TypeKind: TypeKind.Class or TypeKind.Struct } containingType)
            return;

        foreach (var iface in containingType.AllInterfaces)
        {
            foreach (var ifaceMember in iface.GetMembers(member.Name))
            {
                if (ifaceMember.Kind != member.Kind)
                    continue;
                var impl = containingType.FindImplementationForInterfaceMember(ifaceMember);
                if (impl is not null && SymbolEqualityComparer.Default.Equals(impl.OriginalDefinition, member.OriginalDefinition))
                    into.Add(ifaceMember.OriginalDefinition);
            }
        }
    }

    private static bool IsImplicitFrameworkRoot(INamedTypeSymbol baseType) =>
        baseType.SpecialType is SpecialType.System_Object
            or SpecialType.System_ValueType
            or SpecialType.System_Enum
            or SpecialType.System_Delegate
            or SpecialType.System_MulticastDelegate;
}
