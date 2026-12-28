using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     The file sets an evaluated project node carries beside its sources: the source files under its directory no
///     evaluation named, and the analyzer configuration files that set options for its sources. Both read the
///     evaluation result and the repository on disk; neither runs MSBuild.
/// </summary>
internal sealed class ProjectFileSets
{
    /// <summary>
    ///     The source files under <paramref name="directory"/> that no evaluation named as a Compile, Razor or
    ///     AdditionalFiles item, outside build output, taken from <paramref name="listedSources"/> (the one git
    ///     listing of the cold start) instead of a walk of the directory. A file a <c>Compile Remove</c> takes out
    ///     is one of them, so it never falls back to this project through its directory.
    /// </summary>
    internal List<RepoPath> ExcludedSourcesOf(RepoRoot root, string directory, HashSet<RepoPath> sources, HashSet<RepoPath> additionalFiles, IReadOnlyList<RepoPath> listedSources)
    {
        var directoryPath = root.PathOf(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var excluded = new List<RepoPath>();
        foreach (var path in listedSources)
        {
            if (!path.IsUnder(directoryPath) || PathRules.IsBuildOutput(directory, path.Absolute))
                continue;
            if (!sources.Contains(path) && !additionalFiles.Contains(path))
                excluded.Add(path);
        }

        excluded.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return excluded;
    }

    /// <summary>
    ///     The analyzer configuration files that set options for this project's sources: the ones an evaluation names,
    ///     the editorconfig and globalconfig files among its AdditionalFiles, and the <c>.editorconfig</c> and
    ///     <c>.globalconfig</c> files in the project directory, each source's directory and their ancestors up to the
    ///     repository root, which is where option lookup finds them.
    /// </summary>
    internal List<RepoPath> AnalyzerConfigFilesOf(RepoRoot root, string directory, HashSet<RepoPath> sources, HashSet<RepoPath> additionalFiles, HashSet<RepoPath> analyzerConfigItems)
    {
        var found = new HashSet<RepoPath>(analyzerConfigItems);
        foreach (var additional in additionalFiles)
        {
            var name = additional.FileName;
            if (name.Equals(".editorconfig", StringComparison.Ordinal) || name.EndsWith(".globalconfig", StringComparison.Ordinal))
                found.Add(additional);
        }

        var seenDirs = new HashSet<string>(StringComparer.Ordinal);
        void Collect(string start)
        {
            for (string? current = start; current is not null && root.Contains(current) && seenDirs.Add(current); current = Path.GetDirectoryName(current))
            {
                foreach (var name in new[] { ".editorconfig", ".globalconfig" })
                {
                    var candidate = Path.Combine(current, name);
                    if (File.Exists(candidate))
                        found.Add(root.PathOf(candidate));
                }
            }
        }

        Collect(directory);
        foreach (var source in sources)
        {
            if (Path.GetDirectoryName(source.Absolute) is { } sourceDir && root.Contains(sourceDir))
                Collect(sourceDir);
        }

        var result = found.ToList();
        result.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return result;
    }
}
