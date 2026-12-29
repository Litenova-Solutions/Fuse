using Fuse.Paths;
using Fuse.Refactor.Model;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Transforms;

/// <summary>Resolves a move command into planned source to target file pairs, recording one conflict per refusal.</summary>
internal sealed class MovePairResolver
{
    /// <summary>The planned file moves with refusals recorded and duplicates dropped.</summary>
    /// <param name="solution">The solution whose documents enumerate folder moves.</param>
    /// <param name="root">The repository that owns the sources and destinations.</param>
    /// <param name="command">The sources, destination, and namespace flag of the move.</param>
    /// <param name="conflicts">Collects one conflict per refusal.</param>
    /// <returns>The source to target file pairs in request order.</returns>
    internal List<(RepoPath Source, RepoPath Target)> ResolveMovePairs(
        Solution solution,
        RepoRoot root,
        RefactorCommand.Move command,
        List<RefactorConflict> conflicts)
    {
        var pairs = new List<(RepoPath Source, RepoPath Target)>();
        var seen = new HashSet<(RepoPath Source, RepoPath Target)>();
        var singleFile = command.Sources.Count == 1 && IsFileSource(solution, command.Sources[0]);
        var fileDestination = singleFile
            && command.Destination.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            && !Directory.Exists(command.Destination.Absolute);
        foreach (var source in command.Sources)
        {
            if (!IsUnderRoot(root, source))
            {
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.OutOfRepository,
                    source,
                    "Path '" + source.Relative + "' lies outside the repository root, so it was not moved."));
                continue;
            }

            if (IsFileSource(solution, source))
            {
                var fileTarget = fileDestination
                    ? command.Destination
                    : root.PathOf(Path.Combine(command.Destination.Absolute, source.FileName));
                if (solution.GetDocumentIdsWithFilePath(source.Absolute).Length == 0 && !File.Exists(source.Absolute))
                    continue;
                AddMovePair(solution, root, source, fileTarget, pairs, seen, conflicts);
                continue;
            }

            var documented = solution.Projects
                .SelectMany(p => p.Documents)
                .Where(d => d.FilePath is not null
                    && d.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    && (source.Matches(d.FilePath) || source.Encloses(d.FilePath)))
                .Select(d => root.PathOf(d.FilePath ?? string.Empty))
                .Distinct()
                .ToList();
            if (documented.Count == 0 && !Directory.Exists(source.Absolute))
                continue;
            foreach (var file in documented)
            {
                var relative = Path.GetRelativePath(source.Absolute, file.Absolute);
                AddMovePair(solution, root, file, root.PathOf(Path.Combine(command.Destination.Absolute, relative)), pairs, seen, conflicts);
            }
        }

        return pairs;
    }

    /// <summary>True when the source names a single file rather than a directory of files.</summary>
    /// <param name="solution">The solution whose documents disambiguate missing paths.</param>
    /// <param name="source">The move source to classify.</param>
    /// <returns>True for a <c>.cs</c> file or an existing file on disk.</returns>
    private bool IsFileSource(Solution solution, RepoPath source)
    {
        if (File.Exists(source.Absolute))
            return true;
        if (Directory.Exists(source.Absolute))
            return false;
        if (source.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return true;
        return !solution.Projects
            .SelectMany(p => p.Documents)
            .Any(d => d.FilePath is not null && source.Encloses(d.FilePath));
    }

    /// <summary>True when the path is the root or a path under it in the root spelling.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="path">The path to test.</param>
    /// <returns>True for contained paths, which the transform may plan.</returns>
    private bool IsUnderRoot(RepoRoot root, RepoPath path) =>
        path.Matches(root.Path) || root.Contains(path.Absolute);

    /// <summary>Adds one planned move unless the destination is outside the root or already taken.</summary>
    /// <param name="solution">The solution whose documents detect an in-memory collision.</param>
    /// <param name="root">The repository owning the destination.</param>
    /// <param name="source">The file moving.</param>
    /// <param name="target">The file moving to.</param>
    /// <param name="pairs">Collects the planned pairs.</param>
    /// <param name="seen">Deduplicates repeated pairs.</param>
    /// <param name="conflicts">Collects one conflict per refused pair.</param>
    private void AddMovePair(
        Solution solution,
        RepoRoot root,
        RepoPath source,
        RepoPath target,
        List<(RepoPath Source, RepoPath Target)> pairs,
        HashSet<(RepoPath Source, RepoPath Target)> seen,
        List<RefactorConflict> conflicts)
    {
        if (!IsUnderRoot(root, target))
        {
            conflicts.Add(new RefactorConflict(
                RefactorConflictKind.OutOfRepository,
                target,
                "Destination '" + target.Relative + "' lies outside the repository root, so '" + source.Relative + "' was not moved there."));
            return;
        }

        if (!string.Equals(target.Absolute, source.Absolute, StringComparison.Ordinal)
            && (RenameTransform.DestinationExistsOnDisk(source, target)
                || HasDistinctDocumentAtPath(solution, source, target)))
        {
            conflicts.Add(new RefactorConflict(
                RefactorConflictKind.DestinationExists,
                target,
                "Destination '" + target.Relative + "' already exists, so '" + source.Relative + "' was not moved onto it."));
            return;
        }

        if (seen.Add((source, target)))
            pairs.Add((source, target));
    }

    /// <summary>True when <paramref name="solution"/> already holds a document at <paramref name="target"/> other than <paramref name="source"/>.</summary>
    private bool HasDistinctDocumentAtPath(Solution solution, RepoPath source, RepoPath target)
    {
        var docs = solution.GetDocumentIdsWithFilePath(target.Absolute);
        if (docs.Length == 0)
            return false;
        if (!string.Equals(source.Absolute, target.Absolute, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var id in docs)
        {
            if (string.Equals(solution.GetDocument(id)?.FilePath, target.Absolute, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
