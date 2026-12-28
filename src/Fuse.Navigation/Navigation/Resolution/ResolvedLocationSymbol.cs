using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Resolution;

/// <summary>One symbol resolved at a source location, with the document its semantic model came from.</summary>
internal sealed class ResolvedLocationSymbol
{
    /// <summary>Creates a resolved location symbol.</summary>
    public ResolvedLocationSymbol(ISymbol symbol, Document document)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(document);
        Symbol = symbol;
        Document = document;
    }

    /// <summary>The symbol the location names, with using aliases already unwrapped.</summary>
    public ISymbol Symbol { get; }

    /// <summary>The document holding the location.</summary>
    public Document Document { get; }
}
