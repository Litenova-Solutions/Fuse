using System.Text.RegularExpressions;
namespace Fuse.Workspace.Indexing.Assets;

/// <summary>
///     Scans Markdown documentation, ADRs, and runbooks (<c>.md</c>, <c>.mdx</c>) for headings (<c>#</c> to <c>###</c>),
///     inline and fenced symbol mentions, and relative file links.
/// </summary>
internal sealed partial class MarkdownAssetScanner : IAssetScanner
{
    private static readonly HashSet<string> SkipTokens = new(StringComparer.Ordinal)
    {
        "True", "False", "Null", "None", "TODO", "NOTE", "IMPORTANT", "WARNING", "CAUTION", "TIP",
    };

    [GeneratedRegex(@"^(#{1,3})\s+(.+?)\s*#*\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"`([^`\r\n]{2,120})`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\]\(([^)#\s]+)(?:#[^)\s]*)?\)", RegexOptions.CultureInvariant)]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\b([A-Z][A-Za-z0-9_]{2,}(?:\.[A-Z][A-Za-z0-9_]+)*|[a-z_][a-z0-9_]*\.[a-z_][a-z0-9_]+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierRefRegex();

    /// <inheritdoc />
    public bool CanScan(string relativePath) =>
        relativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".mdx", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IAssetScanner.ScanResult Scan(string relativePath, string text)
    {
        var entries = new List<IAssetScanner.AssetEntry>();
        var references = new Dictionary<string, IAssetScanner.AssetReference>(StringComparer.Ordinal);
        var inFence = false;

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var lineNumber = i + 1;
            var line = lines[i].TrimEnd('\r');
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (!inFence)
            {
                var heading = HeadingRegex().Match(trimmed);
                if (heading.Success)
                {
                    var title = heading.Groups[2].Value.Trim();
                    if (title.Length > 0)
                        entries.Add(new IAssetScanner.AssetEntry(title, "heading", AssetKind.Markdown, relativePath, lineNumber));
                }

                foreach (Match code in InlineCodeRegex().Matches(line))
                    RecordIdentifiers(code.Groups[1].Value, relativePath, lineNumber, references);

                foreach (Match link in LinkRegex().Matches(line))
                {
                    var target = link.Groups[1].Value.Trim();
                    if (target.Length > 0 && !target.Contains("://", StringComparison.Ordinal) && !target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!references.ContainsKey(target))
                            references[target] = new IAssetScanner.AssetReference(target, AssetKind.Markdown, relativePath, lineNumber);
                    }
                }
            }
            else
            {
                RecordIdentifiers(line, relativePath, lineNumber, references);
            }
        }

        return new IAssetScanner.ScanResult(AssetKind.Markdown, [.. entries], [.. references.Values]);
    }

    private static void RecordIdentifiers(
        string fragment,
        string relativePath,
        int lineNumber,
        Dictionary<string, IAssetScanner.AssetReference> references)
    {
        foreach (Match match in IdentifierRefRegex().Matches(fragment))
        {
            var token = match.Groups[1].Value;
            if (token.Length < 3 || SkipTokens.Contains(token))
                continue;
            if (!references.ContainsKey(token))
                references[token] = new IAssetScanner.AssetReference(token, AssetKind.Markdown, relativePath, lineNumber);

            var dot = token.LastIndexOf('.');
            if (dot > 0 && dot + 1 < token.Length && char.IsUpper(token[dot + 1]))
            {
                var simple = token[(dot + 1)..];
                if (simple.Length >= 3 && !SkipTokens.Contains(simple) && !references.ContainsKey(simple))
                    references[simple] = new IAssetScanner.AssetReference(simple, AssetKind.Markdown, relativePath, lineNumber);
            }
        }
    }
}
