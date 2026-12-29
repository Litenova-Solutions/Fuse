using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Abstractions;

/// <summary>
///     Decompiles external metadata symbols (NuGet packages and .NET BCL types) into cached read-only
///     C# files so IDE clients can navigate into external assemblies with Go to Definition and Type Definition.
/// </summary>
public interface ISymbolDecompiler
{
    /// <summary>Decompiles the declaring type of <paramref name="symbol"/> and returns its cached file location, or null when unavailable.</summary>
    Task<DecompiledSymbolLocation?> DecompileToCachedFileAsync(ISymbol symbol, Compilation compilation, CancellationToken cancellationToken);
}
