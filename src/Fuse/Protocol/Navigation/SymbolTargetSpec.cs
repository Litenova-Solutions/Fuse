using System.Text.Json.Serialization;
namespace Fuse.Protocol.Navigation;

/// <summary>Identifies a C# symbol by source location, qualified symbol name, or declaring file.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "by")]
[JsonDerivedType(typeof(AtLocation), nameof(AtLocation))]
[JsonDerivedType(typeof(BySymbol), nameof(BySymbol))]
[JsonDerivedType(typeof(ByFile), nameof(ByFile))]
internal abstract record SymbolTargetSpec
{
    private SymbolTargetSpec()
    {
    }

    /// <summary>Addresses a symbol at a 1-based line and column inside <paramref name="Path"/>.</summary>
    public sealed record AtLocation(string Path, int Line, int Column) : SymbolTargetSpec;

    /// <summary>Addresses a type or member by its qualified metadata/source name.</summary>
    public sealed record BySymbol(string QualifiedName) : SymbolTargetSpec;

    /// <summary>Addresses the single top-level type matching the filename of <paramref name="Path"/>.</summary>
    public sealed record ByFile(string Path) : SymbolTargetSpec;
}
