using System.Collections.Concurrent;
using System.Xml;
using System.Xml.Linq;
using Fuse.Paths;
namespace Fuse.Engine.Build;

/// <summary>
///     Caches project-reference lists by project path, stamped by file write time and length so an edited
///     project file re-reads, and computes the transitive reference closure of a caller's targets.
/// </summary>
internal sealed class ProjectReferenceCache
{
    /// <summary>At most this many project-reference lists the cache keeps; past it the cache clears.</summary>
    private const int MaxCachedProjectReferences = 512;

    private const int MaxClosureProjects = 512;

    private static readonly StringComparer PathComparer = PathRules.FileSystemComparer;

    /// <summary>Cached <c>ProjectReference</c> includes by project path, stamped by file write time and length.</summary>
    private readonly ConcurrentDictionary<string, (long WriteTicksUtc, long Length, IReadOnlyList<string> References)> _references = new(StringComparer.Ordinal);

    /// <summary>How many project-reference lists the cache keeps now.</summary>
    internal int Count => _references.Count;

    /// <summary>Drops every cached project-reference list.</summary>
    internal void Clear() => _references.Clear();

    /// <summary>The requested projects with every project they reference, transitively, bounded.</summary>
    /// <param name="projects">The absolute normalized targets of one caller.</param>
    internal HashSet<string> ClosureOf(IReadOnlyList<string> projects)
    {
        var closure = new HashSet<string>(PathComparer);
        var queue = new Queue<string>(projects);
        while (queue.Count > 0 && closure.Count < MaxClosureProjects)
        {
            var project = queue.Dequeue();
            if (!closure.Add(project))
                continue;
            foreach (var reference in ProjectReferencesOf(project))
            {
                var resolved = ResolveReference(project, reference);
                if (resolved is not null && !closure.Contains(resolved))
                    queue.Enqueue(resolved);
            }
        }

        return closure;
    }

    /// <summary>One <c>ProjectReference</c> include resolved against its project, or null when it cannot be resolved statically.</summary>
    /// <param name="project">The project naming the reference.</param>
    /// <param name="include">The include attribute text.</param>
    private static string? ResolveReference(string project, string include)
    {
        if (include.Contains('$') || include.Contains('*'))
            return null;
        if (!include.TrimEnd().EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var combined = Path.IsPathRooted(include)
                ? include
                : (Path.GetDirectoryName(project) ?? "") + "/" + include.Replace('\\', '/');
            return Path.GetFullPath(combined).Replace('\\', '/');
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The <c>ProjectReference</c> includes of the project at <paramref name="projectPath"/>, or none when it
    ///     cannot be read. Successful reads are cached by path and stamped by the file's write time and length, so
    ///     a batch repeated over unchanged projects does not re-read them and an edited project file re-reads on
    ///     the next batch.
    /// </summary>
    /// <param name="projectPath">The absolute normalized project path.</param>
    internal IReadOnlyList<string> ProjectReferencesOf(string projectPath)
    {
        long writeTicks = 0;
        long length = 0;
        var stamped = false;
        try
        {
            var info = new FileInfo(projectPath);
            if (info.Exists)
            {
                writeTicks = info.LastWriteTimeUtc.Ticks;
                length = info.Length;
                stamped = true;
                if (_references.TryGetValue(projectPath, out var cached)
                    && cached.WriteTicksUtc == writeTicks && cached.Length == length)
                    return cached.References;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Unstamped: the read below answers what it can and nothing is cached.
        }

        var references = ReadProjectReferences(projectPath);
        if (stamped && references is not null)
        {
            if (_references.Count >= MaxCachedProjectReferences)
                _references.Clear();
            _references[projectPath] = (writeTicks, length, references);
        }

        return references ?? [];
    }

    /// <summary>The <c>ProjectReference</c> includes of one project file, or null when it cannot be read.</summary>
    /// <param name="projectPath">The absolute normalized project path.</param>
    private static IReadOnlyList<string>? ReadProjectReferences(string projectPath)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var stream = File.OpenRead(projectPath);
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader);
            return [.. document.Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)
                .OfType<string>()
                .Where(include => !string.IsNullOrWhiteSpace(include))
                .Select(include => include.Trim())];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }
}
