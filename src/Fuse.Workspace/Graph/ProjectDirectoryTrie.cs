using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     The project a directory prefix names deepest: a sorted trie over directory segments, built once from the
///     project directories, so the deepest containing project is a walk down the segments of the path asked
///     about instead of a scan over every project.
/// </summary>
internal sealed class ProjectDirectoryTrie
{
    private sealed class Node
    {
        public Dictionary<string, Node> Children { get; } = new(PathRules.FileSystemComparer);

        public ProjectNode? Project { get; set; }
    }

    private readonly Node _root = new();

    public ProjectDirectoryTrie(IReadOnlyList<ProjectNode> projects)
    {
        foreach (var project in projects)
        {
            var node = _root;
            foreach (var segment in Segments(project.Directory.Absolute))
                node = node.Children.TryGetValue(segment, out var child) ? child : node.Children[segment] = new Node();
            // Two projects in one directory share the deepest node; the first in graph order answers for it,
            // as the scan over every project did.
            node.Project ??= project;
        }
    }

    /// <summary>The deepest project whose directory holds <paramref name="path"/>, or null when none does.</summary>
    public ProjectNode? DeepestContaining(RepoPath path)
    {
        var segments = Segments(path.Absolute);
        var node = _root;
        ProjectNode? best = null;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            if (!node.Children.TryGetValue(segments[i], out var child))
                break;
            node = child;
            best = node.Project ?? best;
        }

        return best;
    }

    private static List<string> Segments(string absolute) =>
        [.. absolute.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)];
}
