using Microsoft.CodeAnalysis;
namespace Fuse.Workspace.Indexing;

/// <summary>Computes the canonical id, kind label, and source location of a Roslyn symbol for the edge graph.</summary>
internal static class SymbolEdgeIdentity
{
    private static readonly SymbolDisplayFormat QualifiedDisplayFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>Returns the canonical symbol id of <paramref name="symbol"/> used across the edge graph.</summary>
    /// <param name="symbol">The Roslyn symbol.</param>
    /// <returns>The stable canonical id.</returns>
    internal static string CanonicalIdOf(ISymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        var original = symbol.OriginalDefinition;
        if (original is IMethodSymbol { ReducedFrom: { } reducedFrom })
            original = reducedFrom.OriginalDefinition;
        var docId = original.GetDocumentationCommentId();
        if (!string.IsNullOrWhiteSpace(docId))
            return docId;
        return $"{original.Kind}:{original.ToDisplayString(QualifiedDisplayFormat)}";
    }

    /// <summary>Returns the qualified display name recorded for <paramref name="symbol"/> in the graph.</summary>
    /// <param name="symbol">The Roslyn symbol.</param>
    internal static string DisplayNameOf(ISymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        return symbol.OriginalDefinition.ToDisplayString(QualifiedDisplayFormat);
    }

    /// <summary>Returns the 1-based source line and column of <paramref name="symbol"/>, or the fallback node's location.</summary>
    /// <param name="symbol">The Roslyn symbol.</param>
    /// <param name="fallback">Syntax node to use when the symbol has no source location.</param>
    internal static (int Line, int Column) LocationOf(ISymbol symbol, SyntaxNode? fallback)
    {
        var loc = symbol.Locations.FirstOrDefault(l => l.IsInSource) ?? fallback?.GetLocation();
        if (loc is null || !loc.IsInSource)
            return (0, 0);
        var span = loc.GetLineSpan();
        return (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
    }

    /// <summary>Returns the short kind label recorded for <paramref name="symbol"/> in the graph.</summary>
    /// <param name="symbol">The Roslyn symbol.</param>
    internal static string KindLabelOf(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Struct => "struct",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => "class",
        },
        IMethodSymbol { MethodKind: MethodKind.Constructor } => "constructor",
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        _ => "symbol",
    };
}
