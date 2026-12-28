using System.Text;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Contracts;

/// <summary>
///     Discovers committed OpenAPI artifacts for one generation: the graph's frontend-root artifacts plus a bounded disk scan for documents that declare OpenAPI or Swagger.
/// </summary>
internal sealed class OpenApiArtifactDiscovery
{
    private static readonly string[] SkippedDirectoryNames = [".git", "node_modules", "bin", "obj", "dist", ".svelte-kit", ".next", "out", "coverage"];

    /// <summary>Creates an OpenAPI artifact discovery.</summary>
    public OpenApiArtifactDiscovery()
    {
    }

    /// <summary>
    ///     Discovers OpenAPI artifacts for one generation: the graph's frontend-root artifacts plus a bounded disk
    ///     scan for JSON/YAML files whose name or leading text declares an OpenAPI/Swagger document.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <param name="generation">The generation whose graph names frontend artifacts.</param>
    /// <returns>Distinct repository-relative artifact paths in sorted order.</returns>
    public IReadOnlyList<string> Discover(RepoRoot root, Generation generation)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in generation.Graph.FrontendRoots.SelectMany(f => f.OpenApiArtifacts))
            found.Add(artifact.Relative);
        var scanned = 0;
        var pending = new Stack<string>();
        pending.Push(root.Path);
        while (pending.Count > 0 && scanned < 20000 && found.Count < OpenApiArtifactDiff.MaxArtifacts)
        {
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (Directory.Exists(entry))
                {
                    var name = Path.GetFileName(entry);
                    if (!SkippedDirectoryNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                        pending.Push(entry);
                    continue;
                }

                scanned++;
                var fileName = Path.GetFileName(entry);
                var extension = Path.GetExtension(fileName);
                if (!extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".yml", StringComparison.OrdinalIgnoreCase))
                    continue;
                var named = fileName.Contains("openapi", StringComparison.OrdinalIgnoreCase)
                    || fileName.Contains("swagger", StringComparison.OrdinalIgnoreCase);
                string relative;
                try
                {
                    relative = root.PathOf(entry).Relative;
                }
                catch (Exception exception) when (exception is ArgumentException or IOException)
                {
                    continue;
                }

                if (found.Contains(relative))
                    continue;
                if (!named && !DeclaresOpenApi(entry))
                    continue;
                found.Add(relative);
                if (found.Count >= OpenApiArtifactDiff.MaxArtifacts)
                    break;
            }
        }

        return [.. found.OrderBy(p => p, StringComparer.Ordinal)];
    }

    private bool DeclaresOpenApi(string absolute)
    {
        try
        {
            var info = new FileInfo(absolute);
            if (info.Length > OpenApiArtifactDiff.MaxArtifactBytes)
                return false;
            using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64 * 1024];
            var read = stream.Read(buffer, 0, buffer.Length);
            var prefix = Encoding.UTF8.GetString(buffer, 0, read);
            if (prefix.Contains("\"openapi\"", StringComparison.Ordinal) || prefix.Contains("\"swagger\"", StringComparison.Ordinal))
                return true;
            foreach (var line in prefix.Split('\n'))
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("openapi:", StringComparison.Ordinal) || trimmed.StartsWith("swagger:", StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}

