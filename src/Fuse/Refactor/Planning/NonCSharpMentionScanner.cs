using Microsoft.CodeAnalysis;
using Fuse.Paths;
namespace Fuse.Refactor.Planning;

/// <summary>
/// Finds read-only advisory mentions of renamed symbols or namespaces in non-C# files. The refactor never edits
/// these files; it reports up to 50 repository-relative paths with their first matching line number in
/// <c>OtherFileMentions</c> so the caller can check them by hand.
/// </summary>
internal static class NonCSharpMentionScanner
{
    /// <summary>Files larger than this are never scanned.</summary>
    public const long MaxFileBytes = 512 * 1024;

    /// <summary>How many advisory mentions one scan returns at most.</summary>
    private const int MaxMentions = 50;

    /// <summary>Directory names the disk walk never descends into, in any casing.</summary>
    private static readonly string[] SkippedDirectoryNames = ["bin", "obj", ".git", "node_modules", ".vs", ".agents", "TestResults"];

    /// <summary>Binary file extensions skipped before opening or reading from disk.</summary>
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp",
        ".dll", ".exe", ".pdb", ".nupkg", ".zip", ".gz", ".tar", ".7z",
        ".woff", ".woff2", ".ttf", ".eot", ".pdf", ".mp4", ".mp3", ".wav",
        ".bin", ".dat", ".snk", ".pfx", ".cache", ".suo", ".sqlite", ".db",
    };

    /// <summary>
    /// Scans additional documents and non-C# text files for exact matches of the search terms. Each advisory reads
    /// as <c>relative/path:line</c> with the first matching one-based line number, ordered by ascending path.
    /// </summary>
    /// <param name="root">The repository root the advisories read relative to.</param>
    /// <param name="solution">The solution whose additional documents are scanned.</param>
    /// <param name="searchTerms">Old symbol names or namespaces to match exactly, case-sensitively.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>Up to 50 advisories, or an empty list when nothing matches.</returns>
    public static async Task<IReadOnlyList<string>> ScanAsync(RepoRoot root, Solution solution, IReadOnlyCollection<string> searchTerms, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(searchTerms);
        var terms = searchTerms.Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (terms.Count == 0)
            return [];
        var ignore = FuseIgnore.Read(root);
        var scanned = new HashSet<RepoPath>();
        var candidates = new List<(string Relative, string? Absolute, TextDocument? Document)>();
        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var document in project.AdditionalDocuments)
            {
                if (document.FilePath is null)
                    continue;
                var path = root.PathOf(document.FilePath);
                if (!root.Contains(path.Absolute) || IsSkippedLocation(path.Relative))
                    continue;
                if (ignore.Ignores(path))
                    continue;
                if (!scanned.Add(path))
                    continue;
                candidates.Add((path.Relative, path.Absolute, document));
            }
        }

        foreach (var absolute in EnumerateFiles(root, cancellationToken))
            candidates.Add((absolute.Relative, absolute.Absolute, null));
        candidates.Sort((left, right) => string.Compare(left.Relative, right.Relative, StringComparison.Ordinal));
        var deduped = new List<(string Relative, string? Absolute, TextDocument? Document)>(candidates.Count);
        foreach (var item in candidates)
        {
            if (item.Document is not null)
            {
                deduped.Add(item);
                continue;
            }

            if (item.Absolute is not null && scanned.Add(root.PathOf(item.Absolute)))
                deduped.Add(item);
        }

        const int chunkSize = 64;
        var mentions = new List<string>(MaxMentions);
        for (var offset = 0; offset < deduped.Count && mentions.Count < MaxMentions; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, deduped.Count - offset);
            var slots = new string?[count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, count),
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
                async (i, ct) =>
                {
                    var item = deduped[offset + i];
                    if (item.Document is not null)
                    {
                        var content = (await item.Document.GetTextAsync(ct).ConfigureAwait(false)).ToString();
                        if (content.Length * 2L > MaxFileBytes || ContainsNull(content))
                            return;
                        var line = FirstMatchingLine(content, terms);
                        if (line > 0)
                            slots[i] = item.Relative + ":" + line.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        return;
                    }

                    if (item.Absolute is null)
                        return;
                    var advisory = await ScanFileAsync(item.Absolute, terms, ct).ConfigureAwait(false);
                    if (advisory is not null)
                        slots[i] = item.Relative + ":" + advisory.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }).ConfigureAwait(false);

            for (var i = 0; i < count && mentions.Count < MaxMentions; i++)
            {
                if (slots[i] is { } hit)
                    mentions.Add(hit);
            }
        }

        return mentions;
    }

    /// <summary>True when the repository-relative path lies in a skipped directory or is a skipped entry itself.</summary>
    private static bool IsSkippedLocation(string relative)
    {
        foreach (var segment in relative.Split('/'))
        {
            if (SkippedDirectoryNames.Any(s => string.Equals(s, segment, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    /// <summary>Lists the scannable files under the root: no skipped directories, no C# files, no ignored or oversized files.</summary>
    private static List<(string Relative, string Absolute)> EnumerateFiles(RepoRoot root, CancellationToken cancellationToken)
    {
        var ignore = FuseIgnore.Read(root);
        var files = new List<(string Relative, string Absolute)>();
        var directories = new Stack<string>();
        directories.Push(root.Path);
        while (directories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = directories.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            Array.Sort(entries, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (SkippedDirectoryNames.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                bool isDirectory;
                try
                {
                    isDirectory = Directory.Exists(entry);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    continue;
                }

                if (isDirectory)
                {
                    directories.Push(entry);
                    continue;
                }

                try
                {
                    if (!File.Exists(entry))
                        continue;
                    if (entry.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var extension = Path.GetExtension(entry);
                    if (extension.Length > 0 && BinaryExtensions.Contains(extension))
                        continue;
                    var length = new FileInfo(entry).Length;
                    if (length == 0 || length > MaxFileBytes)
                        continue;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    continue;
                }

                RepoPath path;
                try
                {
                    path = root.PathOf(entry);
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException)
                {
                    continue;
                }

                if (!root.Contains(path.Absolute) || IsSkippedLocation(path.Relative) || ignore.Ignores(path))
                    continue;
                files.Add((path.Relative, path.Absolute));
            }
        }

        return files;
    }

    /// <summary>Scans one file for the first matching line, or null when the file is unreadable, binary, or clean.</summary>
    private static async Task<int?> ScanFileAsync(string absolute, List<string> terms, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(absolute, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        if (ContainsNull(text))
            return null;
        var line = FirstMatchingLine(text, terms);
        return line > 0 ? line : null;
    }

    /// <summary>True when the text holds a NUL character, marking it as binary rather than text.</summary>
    private static bool ContainsNull(string text) => text.Contains('\0');

    /// <summary>The one-based number of the first line holding any term, or -1 when no term matches.</summary>
    private static int FirstMatchingLine(string text, List<string> terms)
    {
        var match = -1;
        foreach (var term in terms)
        {
            var index = text.IndexOf(term, StringComparison.Ordinal);
            if (index >= 0 && (match < 0 || index < match))
                match = index;
        }

        if (match < 0)
            return -1;
        var line = 1;
        for (var i = 0; i < match; i++)
        {
            if (text[i] == '\n')
                line++;
        }

        return line;
    }
}
