using Fuse.Navigation.Abstractions;
using Fuse.Paths;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Decompilation;

/// <summary>
///     Decompiles external metadata symbols (NuGet packages and .NET BCL types) with ILSpy into cached read-only
///     C# files under Fuse's local state directory, so navigation can answer definition locations inside assemblies
///     that carry no source. Symbols declared in source answer null; the caller already holds their file.
/// </summary>
internal sealed class IlSpySymbolDecompiler : ISymbolDecompiler
{
    private readonly DecompiledFileCache _cache;

    /// <summary>Creates a decompiler caching under <c>metadata-as-source</c> in Fuse's local application data folder.</summary>
    public IlSpySymbolDecompiler()
        : this(new DecompiledFileCache(Path.Combine(LocalState.BaseDirectory, "metadata-as-source")))
    {
    }

    /// <summary>Creates a decompiler caching under <paramref name="cacheDirectory"/>.</summary>
    public IlSpySymbolDecompiler(string cacheDirectory)
        : this(new DecompiledFileCache(cacheDirectory))
    {
        ArgumentNullException.ThrowIfNull(cacheDirectory);
    }

    /// <summary>Creates a decompiler over its file cache.</summary>
    public IlSpySymbolDecompiler(DecompiledFileCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        _cache = cache;
    }

    /// <summary>Decompiles the declaring type of <paramref name="symbol"/> and returns its cached file location, or null when unavailable.</summary>
    public async Task<DecompiledSymbolLocation?> DecompileToCachedFileAsync(ISymbol symbol, Compilation compilation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(compilation);
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null)
            return null;
        if (type.Locations.Any(location => location.IsInSource))
            return null;
        var assemblyPath = MetadataAssemblyPath(type, compilation);
        if (assemblyPath is null)
            return null;
        var fullTypeName = MetadataFullName(type);
        var filePath = _cache.FileFor(assemblyPath, fullTypeName, type.Name);
        string text;
        if (DecompiledFileCache.TryRead(filePath, out var cached))
        {
            text = cached;
        }
        else
        {
            var decompiled = await Task.Run(() => DecompileType(assemblyPath, fullTypeName), cancellationToken).ConfigureAwait(false);
            if (decompiled is null)
                return null;
            text = decompiled;
            try
            {
                DecompiledFileCache.Store(filePath, text);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        var memberName = symbol is INamedTypeSymbol ? null : symbol.Name;
        if (!DecompiledSymbolLocator.TryFind(text, type.Name, memberName, out var line, out var column))
            return null;
        return new DecompiledSymbolLocation
        {
            FilePath = filePath,
            Line = line,
            Column = column,
        };
    }

    /// <summary>
    ///     Resolves the on-disk PE assembly for a metadata type from <paramref name="compilation"/>'s metadata
    ///     references, preferring the runtime implementation assembly when the compilation references a .NET
    ///     targeting-pack reference assembly so ILSpy can emit full method bodies.
    /// </summary>
    private static string? MetadataAssemblyPath(INamedTypeSymbol type, Compilation compilation)
    {
        var containingAssembly = type.ContainingAssembly;
        if (containingAssembly is null)
            return null;

        string? referencePath = null;
        if (compilation.GetMetadataReference(containingAssembly) is PortableExecutableReference { FilePath: { Length: > 0 } pePath }
            && File.Exists(pePath))
        {
            referencePath = pePath;
        }

        if (referencePath is null)
        {
            foreach (var location in type.Locations)
            {
                if (!location.IsInMetadata)
                    continue;
                var path = location.GetMappedLineSpan().Path;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    referencePath = path;
                    break;
                }
            }
        }

        if (referencePath is null)
            return null;

        // Reference assemblies under packs/.../ref/ carry stub bodies; prefer the matching runtime assembly if available.
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeDir)
            && referencePath.Contains($"{Path.DirectorySeparatorChar}packs{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = Path.Combine(runtimeDir, Path.GetFileName(referencePath));
            if (File.Exists(candidate))
                return candidate;
        }

        return referencePath;
    }

    /// <summary>
    ///     The metadata full name ILSpy takes: the namespace, then the containing type chain joined with
    ///     <c>+</c>, each segment carrying its generic arity as in <c>System.Collections.Generic.List`1</c>.
    /// </summary>
    private static string MetadataFullName(INamedTypeSymbol type)
    {
        var parts = new List<string>();
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
            parts.Add(current.MetadataName);
        parts.Reverse();
        var joined = string.Join("+", parts);
        var space = type.ContainingNamespace;
        if (space is null || space.IsGlobalNamespace)
            return joined;
        return space.ToDisplayString() + "." + joined;
    }

    /// <summary>The decompiled C# text of one type, or null when the assembly or type cannot be decompiled.</summary>
    private static string? DecompileType(string assemblyPath, string fullTypeName)
    {
        var targetName = new ICSharpCode.Decompiler.TypeSystem.FullTypeName(fullTypeName);
        if (TryDecompileFromAssembly(assemblyPath, targetName) is { } primary)
            return primary;

        // Handle .NET type-forwarded BCL types (for example, System.DateOnly referenced via System.Runtime.dll
        // whose actual implementation lives in System.Private.CoreLib.dll).
        var coreLibPath = typeof(object).Assembly.Location;
        if (!string.IsNullOrEmpty(coreLibPath)
            && !string.Equals(coreLibPath, assemblyPath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(coreLibPath))
        {
            return TryDecompileFromAssembly(coreLibPath, targetName);
        }

        return null;
    }

    private static string? TryDecompileFromAssembly(string assemblyPath, ICSharpCode.Decompiler.TypeSystem.FullTypeName fullTypeName)
    {
        try
        {
            var settings = new DecompilerSettings { ThrowOnAssemblyResolveErrors = false };
            var decompiler = new CSharpDecompiler(assemblyPath, settings);
            return decompiler.DecompileTypeAsString(fullTypeName);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}
