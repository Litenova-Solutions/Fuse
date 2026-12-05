using Fuse.Graph;
using Fuse.Paths;
namespace Fuse.Refactor.Transforms;

/// <summary>
///     Computes the namespace a C# file should declare from its project's root namespace and the folders that hold the
///     file under the project directory. <c>.editorconfig</c> <c>root_namespace</c> replaces the root namespace when the
///     caller supplies it.
/// </summary>
internal static class NamespaceResolver
{
    /// <summary>
    ///     The namespace <paramref name="filePath"/> should declare: the base namespace, then one segment for each folder
    ///     from <paramref name="project"/>'s directory down to the file's folder.
    /// </summary>
    /// <param name="project">The project that compiles the file.</param>
    /// <param name="filePath">
    ///     The file, or the destination folder it would move into. A path ending in <c>.cs</c> names a file, whose folder
    ///     counts; any other path names the folder itself.
    /// </param>
    /// <param name="editorConfigRootNamespace">
    ///     The <c>root_namespace</c> the nearest <c>.editorconfig</c> sets for the file, or null when none does. When it
    ///     holds a value, it replaces <see cref="ProjectNode.RootNamespace"/> as the base namespace.
    /// </param>
    /// <returns>The expected namespace, without a trailing separator. Empty when the base and the folders are all empty.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="filePath"/> holds no path.</exception>
    public static string ExpectedNamespace(ProjectNode project, RepoPath filePath, string? editorConfigRootNamespace = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrEmpty(filePath.Absolute))
            throw new ArgumentException("The file path is empty.", nameof(filePath));

        var rootNamespace = string.IsNullOrWhiteSpace(editorConfigRootNamespace)
            ? project.RootNamespace
            : editorConfigRootNamespace;
        var folder = FolderOf(filePath);
        if (!project.Directory.Matches(folder) && !project.Directory.Encloses(folder))
            return SanitizeNamespace(rootNamespace);

        var segments = new List<string>();
        var root = SanitizeNamespace(rootNamespace);
        if (root.Length > 0)
            segments.Add(root);
        var relative = Path.GetRelativePath(project.Directory.Absolute, folder);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            segments.Add(SanitizeIdentifier(segment));
        }

        return string.Join('.', segments);
    }

    /// <summary>
    ///     The folder that gives <paramref name="path"/> its namespace: its parent folder when it names a <c>.cs</c>
    ///     file, and the path itself when it names a folder, including a move destination that does not exist yet.
    /// </summary>
    private static string FolderOf(RepoPath path)
    {
        var absolute = path.Absolute.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetExtension(absolute).Equals(".cs", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(absolute) ?? absolute
            : absolute;
    }

    /// <summary>
    ///     <paramref name="value"/> as a dotted C# namespace: every dot separates one identifier, and each identifier is
    ///     sanitized on its own. Empty segments are dropped.
    /// </summary>
    private static string SanitizeNamespace(string value)
    {
        var segments = value.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('.', segments.Select(SanitizeIdentifier));
    }

    /// <summary>
    ///     One C# identifier from a folder name or a namespace segment: every character that cannot appear in an
    ///     identifier becomes <c>_</c>, and an identifier that starts with a digit gains a leading <c>_</c>.
    /// </summary>
    private static string SanitizeIdentifier(string value)
    {
        var characters = value.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        var identifier = new string(characters);
        return identifier.Length > 0 && char.IsDigit(identifier[0]) ? "_" + identifier : identifier;
    }
}
