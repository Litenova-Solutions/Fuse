using Fuse.Graph;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Testing.Shadow;

/// <summary>Judges whether build output is fresh enough to shadow from, by timestamps.</summary>
internal sealed class ShadowBuildFreshness
{
    /// <summary>
    ///     Whether the project's C# sources are newer than its build output, and the first non-source file
    ///     in the project directory that did (a resource or content file the emitted assembly would not include). A
    ///     directory newer than the output means its file set changed, which also makes the sources stale.
    /// </summary>
    /// <remarks>
    ///     The entries stay the strings the directory listing returns, because each only goes back to a file system
    ///     call; only the one entry named in the log becomes a <see cref="RepoPath"/>.
    /// </remarks>
    internal static (bool SourcesNewer, string? OtherNewer) Freshness(ProjectNode node, DateTime built)
    {
        var sourcesNewer = false;
        foreach (var entry in EnumerateProjectEntries(node.Directory.Absolute))
        {
            if (File.GetLastWriteTimeUtc(entry) <= built && Directory.GetLastWriteTimeUtc(entry) <= built)
                continue;
            if (Directory.Exists(entry) || PathRules.IsSource(entry))
                sourcesNewer = true;
            else if (!PathRules.IsProjectFile(entry))
                return (sourcesNewer, entry);
        }

        return (sourcesNewer, null);
    }

    /// <summary>
    ///     Whether <paramref name="testOutputDirectory"/> holds the same build of the assembly at <paramref name="built"/>:
    ///     a file of the same name, length and last write time. MSBuild keeps the write time when it copies a referenced
    ///     assembly into a test project's output, so a copy that is missing or differs is not that build.
    /// </summary>
    /// <remarks>An assembly can keep its length across a small edit, so the length alone does not tell two builds apart.</remarks>
    internal static bool HoldsBuildOf(string testOutputDirectory, string built)
    {
        var copy = new FileInfo(Path.Combine(testOutputDirectory, Path.GetFileName(built)));
        var original = new FileInfo(built);
        return copy.Exists && copy.Length == original.Length && copy.LastWriteTimeUtc == original.LastWriteTimeUtc;
    }

    /// <summary>Every directory and file under the project directory, skipping build output, hidden folders and nested projects.</summary>
    internal static IEnumerable<string> EnumerateProjectEntries(string directory)
    {
        var stack = new Stack<string>([directory]);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            yield return dir;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir).ToList();
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase) || name.Equals("TestResults", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')
                        || File.Exists(Path.Combine(sub, name + ".csproj")) || Directory.EnumerateFiles(sub, "*.csproj").Any())
                        continue;
                    stack.Push(sub);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
                yield return file;
        }
    }

    /// <summary>True when a shadow copy may link <paramref name="path"/> instead of copying it: an assembly or a program database, which no test process writes.</summary>
    internal static bool IsLinkable(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase);
    }
}
