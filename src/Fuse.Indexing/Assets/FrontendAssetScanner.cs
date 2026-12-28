using System.Text.RegularExpressions;
namespace Fuse.Workspace.Indexing.Assets;

/// <summary>
///     Fast syntax-only scanner for TypeScript, JavaScript, and Svelte files (<c>.ts</c>, <c>.tsx</c>, <c>.mts</c>,
///     <c>.js</c>, <c>.jsx</c>, <c>.mjs</c>, <c>.svelte</c>), indexing exports, components, SvelteKit routes,
///     imports, and referenced type or DTO identifiers.
/// </summary>
internal sealed partial class FrontendAssetScanner : IAssetScanner
{
    private static readonly HashSet<string> SkipTokens = new(StringComparer.Ordinal)
    {
        "Array", "Boolean", "Date", "Error", "Function", "Map", "Number", "Object", "Promise",
        "Record", "RegExp", "Set", "String", "Symbol", "Partial", "Required", "Readonly", "Pick", "Omit",
    };

    [GeneratedRegex(@"^\s*export\s+(?:default\s+)?(?:declare\s+)?(?:async\s+)?(function|class|interface|type|enum|const|let|var)\s+([A-Za-z_$][A-Za-z0-9_$]*)", RegexOptions.CultureInvariant)]
    private static partial Regex ExportRegex();

    [GeneratedRegex(@"^\s*import\s+.*?\s+from\s+[""']([^""']+)[""']", RegexOptions.CultureInvariant)]
    private static partial Regex ImportFromRegex();

    [GeneratedRegex(@"\b([A-Z][A-Za-z0-9_]{2,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex TypeIdentifierRegex();

    /// <inheritdoc />
    public bool CanScan(string relativePath) =>
        relativePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".mts", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".svelte", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IAssetScanner.ScanResult Scan(string relativePath, string text)
    {
        var isSvelte = relativePath.EndsWith(".svelte", StringComparison.OrdinalIgnoreCase);
        var assetKind = isSvelte ? AssetKind.Svelte : AssetKind.TypeScript;
        var entries = new List<IAssetScanner.AssetEntry>();
        var references = new Dictionary<string, IAssetScanner.AssetReference>(StringComparer.Ordinal);
        var seen = new HashSet<(string Symbol, string Kind, int Line)>();

        var fileName = Path.GetFileName(relativePath);
        if (isSvelte)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var isRoute = stem.StartsWith('+');
            var label = isRoute ? RouteLabelOf(relativePath) : stem;
            var subKind = isRoute ? "svelte-route" : "svelte-component";
            if (!string.IsNullOrEmpty(label) && seen.Add((label, subKind, 1)))
                entries.Add(new IAssetScanner.AssetEntry(label, subKind, assetKind, relativePath, 1));
        }
        else if (fileName.StartsWith('+') && (fileName.Contains("page", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("layout", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("server", StringComparison.OrdinalIgnoreCase)))
        {
            var route = RouteLabelOf(relativePath);
            if (!string.IsNullOrEmpty(route) && seen.Add((route, "svelte-route", 1)))
                entries.Add(new IAssetScanner.AssetEntry(route, "svelte-route", assetKind, relativePath, 1));
        }

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var lineNumber = i + 1;
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var exportMatch = ExportRegex().Match(line);
            if (exportMatch.Success)
            {
                var declKind = exportMatch.Groups[1].Value;
                var name = exportMatch.Groups[2].Value;
                var subKind = isSvelte ? "svelte-export" : $"ts-{declKind}";
                if (seen.Add((name, subKind, lineNumber)))
                    entries.Add(new IAssetScanner.AssetEntry(name, subKind, assetKind, relativePath, lineNumber));
            }

            var importMatch = ImportFromRegex().Match(line);
            if (importMatch.Success)
            {
                var module = importMatch.Groups[1].Value.Trim();
                if (module.Length > 0 && !references.ContainsKey(module))
                    references[module] = new IAssetScanner.AssetReference(module, assetKind, relativePath, lineNumber);
            }

            foreach (Match idMatch in TypeIdentifierRegex().Matches(line))
            {
                var token = idMatch.Groups[1].Value;
                if (SkipTokens.Contains(token))
                    continue;
                if (!references.ContainsKey(token))
                    references[token] = new IAssetScanner.AssetReference(token, assetKind, relativePath, lineNumber);
            }
        }

        return new IAssetScanner.ScanResult(assetKind, [.. entries], [.. references.Values]);
    }

    private static string RouteLabelOf(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        var routesIdx = normalized.IndexOf("/routes/", StringComparison.OrdinalIgnoreCase);
        if (routesIdx >= 0)
            return normalized[(routesIdx + "/routes".Length)..];
        return Path.GetFileName(normalized);
    }
}
