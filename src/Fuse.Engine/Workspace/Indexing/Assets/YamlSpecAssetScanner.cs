using System.Text.RegularExpressions;
namespace Fuse.Workspace.Indexing.Assets;

/// <summary>
///     Generic line-oriented scanner for YAML specification and record files (<c>.yaml</c>, <c>.yml</c>).
///     Indexes standard structural keys (<c>id</c>, <c>type</c>, <c>basedOn</c>, <c>implements</c>, <c>proves</c>,
///     <c>useCase</c>, <c>name</c>, <c>title</c>) and outbound C# or SQL identifier references with zero
///     repository-specific hardcoding.
/// </summary>
internal sealed partial class YamlSpecAssetScanner : IAssetScanner
{
    private static readonly HashSet<string> DeclarationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "type", "basedOn", "implements", "proves", "useCase", "name", "title",
    };

    private static readonly HashSet<string> SkipTokens = new(StringComparer.Ordinal)
    {
        "True", "False", "Null", "None", "String", "Int", "Bool", "Date", "Object", "Array",
        "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS",
    };

    [GeneratedRegex(@"^\s*(?:-\s+)?([A-Za-z][A-Za-z0-9_-]*)\s*:\s*(.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueRegex();

    [GeneratedRegex(@"\b([A-Z][A-Za-z0-9_]{2,}(?:\.[A-Z][A-Za-z0-9_]+)*|[a-z_][a-z0-9_]*\.[a-z_][a-z0-9_]+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierRefRegex();

    /// <inheritdoc />
    public bool CanScan(string relativePath) =>
        relativePath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IAssetScanner.ScanResult Scan(string relativePath, string text)
    {
        var entries = new List<IAssetScanner.AssetEntry>();
        var references = new Dictionary<string, IAssetScanner.AssetReference>(StringComparer.Ordinal);
        var seenEntries = new HashSet<(string Symbol, string Kind, int Line)>();

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var lineNumber = i + 1;
            var rawLine = lines[i].TrimEnd('\r');
            var comment = rawLine.IndexOf('#');
            var line = comment >= 0 ? rawLine[..comment] : rawLine;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var kv = KeyValueRegex().Match(line);
            if (kv.Success)
            {
                var key = kv.Groups[1].Value;
                var value = Unquote(kv.Groups[2].Value);
                if (DeclarationKeys.Contains(key) && value.Length > 0 && !value.StartsWith('|') && !value.StartsWith('>'))
                {
                    var subKind = key.Equals("id", StringComparison.OrdinalIgnoreCase) ? "yaml-id" : $"yaml-{key.ToLowerInvariant()}";
                    if (seenEntries.Add((value, subKind, lineNumber)))
                        entries.Add(new IAssetScanner.AssetEntry(value, subKind, AssetKind.YamlSpec, relativePath, lineNumber));
                }
            }

            foreach (Match tokenMatch in IdentifierRefRegex().Matches(line))
            {
                var token = tokenMatch.Groups[1].Value;
                if (token.Length < 3 || SkipTokens.Contains(token))
                    continue;
                if (!references.ContainsKey(token))
                    references[token] = new IAssetScanner.AssetReference(token, AssetKind.YamlSpec, relativePath, lineNumber);

                var dot = token.LastIndexOf('.');
                if (dot > 0 && dot + 1 < token.Length && char.IsUpper(token[dot + 1]))
                {
                    var simple = token[(dot + 1)..];
                    if (simple.Length >= 3 && !SkipTokens.Contains(simple) && !references.ContainsKey(simple))
                        references[simple] = new IAssetScanner.AssetReference(simple, AssetKind.YamlSpec, relativePath, lineNumber);
                }
            }
        }

        return new IAssetScanner.ScanResult(AssetKind.YamlSpec, [.. entries], [.. references.Values]);
    }

    private static string Unquote(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            return trimmed[1..^1].Trim();
        return trimmed;
    }
}
