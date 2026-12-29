using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     Finds the artifact files a frontend package's checking reads beside its configurations: the OpenAPI documents
///     assigned to the package, and the configuration file names in its directory. Text reads here never fail the
///     discovery: an unreadable file reads as empty, as the defaults it leaves behind stay provable.
/// </summary>
internal sealed class FrontendArtifactDiscovery
{
    /// <summary>
    ///     The OpenAPI documents assigned to <paramref name="directory"/>: a file whose name says so, or a JSON or
    ///     YAML document whose leading text declares an <c>openapi</c> or <c>swagger</c> version.
    /// </summary>
    internal List<RepoPath> OpenApiArtifactsOf(RepoPath directory, IReadOnlyList<RepoPath> candidates, Func<RepoPath, RepoPath?> nearestPackageDirectory)
    {
        var result = new List<RepoPath>();
        foreach (var candidate in candidates)
        {
            if (nearestPackageDirectory(candidate) != directory)
                continue;
            var name = candidate.FileName;
            var named = name.Contains("openapi", StringComparison.OrdinalIgnoreCase) || name.Contains("swagger", StringComparison.OrdinalIgnoreCase);
            if (named || DeclaresOpenApi(ReadPrefixText(candidate.Absolute, 64 * 1024)))
                result.Add(candidate);
        }

        result.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return result;
    }

    private bool DeclaresOpenApi(string text)
    {
        if (text.Contains("\"openapi\"", StringComparison.Ordinal) || text.Contains("\"swagger\"", StringComparison.Ordinal))
            return true;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("openapi:", StringComparison.Ordinal) || trimmed.StartsWith("swagger:", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal string ReadTextSafe(string absolute)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(SharedRead.AllBytes(absolute));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    /// <summary>The first <paramref name="maxBytes"/> of a file as text, for a sniff that never reads a document whole.</summary>
    private string ReadPrefixText(string absolute, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[maxBytes];
            var read = stream.Read(buffer, 0, buffer.Length);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    internal string FileNameOf(string relative) =>
        relative[(relative.LastIndexOf('/') + 1)..];

    /// <summary>The file names directly in <paramref name="directory"/> among the listed files.</summary>
    internal List<string> ConfigFileNames(string[] listed, RepoPath directory)
    {
        var prefix = directory.Relative == "." ? "" : directory.Relative + "/";
        var names = new List<string>();
        foreach (var relative in listed)
        {
            if (!relative.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var rest = relative[prefix.Length..];
            if (!rest.Contains('/'))
                names.Add(rest);
        }

        return names;
    }
}
