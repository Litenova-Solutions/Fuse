using System.Text.RegularExpressions;
namespace Fuse.Workspace.Indexing.Assets;

/// <summary>
///     Scans SQL migration and schema files (<c>.sql</c>) for <c>CREATE TABLE</c>, <c>ALTER TABLE</c>,
///     <c>CREATE INDEX</c>, and <c>CREATE VIEW</c> statements, indexing both simple and schema-qualified names.
/// </summary>
internal sealed partial class SqlAssetScanner : IAssetScanner
{
    [GeneratedRegex(@"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:TEMP(?:ORARY)?\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?([""`\[\]A-Za-z_][""`\[\]A-Za-z0-9_.]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateTableRegex();

    [GeneratedRegex(@"\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?([""`\[\]A-Za-z_][""`\[\]A-Za-z0-9_.]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlterTableRegex();

    [GeneratedRegex(@"\bCREATE\s+(?:UNIQUE\s+)?INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?([""`\[\]A-Za-z_][""`\[\]A-Za-z0-9_.]*)\s+ON\s+(?:ONLY\s+)?([""`\[\]A-Za-z_][""`\[\]A-Za-z0-9_.]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateIndexRegex();

    [GeneratedRegex(@"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:MATERIALIZED\s+)?VIEW\s+(?:IF\s+NOT\s+EXISTS\s+)?([""`\[\]A-Za-z_][""`\[\]A-Za-z0-9_.]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateViewRegex();

    [GeneratedRegex(@"\b(?:FROM|JOIN|REFERENCES|INTO|UPDATE)\s+([""`\[\]A-Za-z_][""`\[\]A-Za-z0-9_.]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableRefRegex();

    /// <inheritdoc />
    public bool CanScan(string relativePath) =>
        relativePath.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IAssetScanner.ScanResult Scan(string relativePath, string text)
    {
        var entries = new List<IAssetScanner.AssetEntry>();
        var references = new Dictionary<string, IAssetScanner.AssetReference>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(string Symbol, string Kind, int Line)>();

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var lineNumber = i + 1;
            var rawLine = lines[i].TrimEnd('\r');
            var comment = rawLine.IndexOf("--", StringComparison.Ordinal);
            var line = comment >= 0 ? rawLine[..comment] : rawLine;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            AddMatches(CreateTableRegex(), line, "sql-table", relativePath, lineNumber, entries, references, seen);
            AddMatches(AlterTableRegex(), line, "sql-alter-table", relativePath, lineNumber, entries, references, seen);
            AddMatches(CreateViewRegex(), line, "sql-view", relativePath, lineNumber, entries, references, seen);

            foreach (Match idx in CreateIndexRegex().Matches(line))
            {
                var indexName = CleanIdentifier(idx.Groups[1].Value);
                var tableName = CleanIdentifier(idx.Groups[2].Value);
                if (indexName.Length > 0 && seen.Add((indexName, "sql-index", lineNumber)))
                    entries.Add(new IAssetScanner.AssetEntry(indexName, "sql-index", AssetKind.Sql, relativePath, lineNumber));
                if (tableName.Length > 0)
                    RecordRef(tableName, relativePath, lineNumber, references);
            }

            foreach (Match tableRef in TableRefRegex().Matches(line))
            {
                var target = CleanIdentifier(tableRef.Groups[1].Value);
                if (target.Length >= 2)
                    RecordRef(target, relativePath, lineNumber, references);
            }
        }

        return new IAssetScanner.ScanResult(AssetKind.Sql, [.. entries], [.. references.Values]);
    }

    private static void AddMatches(
        Regex regex,
        string line,
        string kind,
        string relativePath,
        int lineNumber,
        List<IAssetScanner.AssetEntry> entries,
        Dictionary<string, IAssetScanner.AssetReference> references,
        HashSet<(string Symbol, string Kind, int Line)> seen)
    {
        foreach (Match match in regex.Matches(line))
        {
            var name = CleanIdentifier(match.Groups[1].Value);
            if (name.Length == 0)
                continue;
            if (seen.Add((name, kind, lineNumber)))
                entries.Add(new IAssetScanner.AssetEntry(name, kind, AssetKind.Sql, relativePath, lineNumber));
            RecordRef(name, relativePath, lineNumber, references);
        }
    }

    private static void RecordRef(
        string name,
        string relativePath,
        int lineNumber,
        Dictionary<string, IAssetScanner.AssetReference> references)
    {
        if (!references.ContainsKey(name))
            references[name] = new IAssetScanner.AssetReference(name, AssetKind.Sql, relativePath, lineNumber);
        var dot = name.LastIndexOf('.');
        if (dot > 0 && dot + 1 < name.Length)
        {
            var unqualified = name[(dot + 1)..];
            if (unqualified.Length >= 2 && !references.ContainsKey(unqualified))
                references[unqualified] = new IAssetScanner.AssetReference(unqualified, AssetKind.Sql, relativePath, lineNumber);
        }
    }

    private static string CleanIdentifier(string raw) =>
        raw.Trim().Replace("\"", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal)
            .Replace("[", "", StringComparison.Ordinal)
            .Replace("]", "", StringComparison.Ordinal);
}
