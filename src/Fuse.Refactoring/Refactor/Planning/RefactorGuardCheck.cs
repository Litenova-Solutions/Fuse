using Fuse.Check.Sessions;
using Fuse.Identity;
using Fuse.Paths;
using Fuse.Refactor.Model;
namespace Fuse.Refactor.Planning;

/// <summary>
/// The session ownership and frozen surface guard pre-checks every refactor plan runs after computing the
/// touched and referencing files: a file that belongs exclusively to another live session, and a declaration
/// change under a frozen guard pattern, each become a hard conflict that <c>--allow-errors</c> never bypasses.
/// </summary>
internal static class RefactorGuardCheck
{
    /// <summary>
    /// Reports one <see cref="RefactorConflict"/> per touched path that belongs exclusively to another live
    /// session and per planned declaration change under a frozen guard pattern, in repository-relative path
    /// order with the ownership conflict of a file before its guard conflicts.
    /// </summary>
    /// <param name="root">The repository the plan edits.</param>
    /// <param name="sessions">Which sessions wrote each changed file, and the live registrations.</param>
    /// <param name="findGuardViolations">Callback returning frozen surface guard violations for changed declarations.</param>
    /// <param name="activeSession">The session the request carries, or null when it carries none.</param>
    /// <param name="touchedPaths">Every file the plan would edit, move, or delete.</param>
    /// <param name="changedDeclarations">The changed declaration headers of each touched file.</param>
    /// <returns>The conflicts, in path order; empty when the plan touches nothing another session owns or froze.</returns>
    internal static IReadOnlyList<RefactorConflict> Check(
        RepoRoot root,
        SessionEdits sessions,
        Func<IReadOnlyList<RepoPath>, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>>, IReadOnlyList<RefactorGuardViolation>> findGuardViolations,
        string? activeSession,
        IReadOnlyCollection<RepoPath> touchedPaths,
        IReadOnlyDictionary<RepoPath, IReadOnlyList<string>> changedDeclarations)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(findGuardViolations);
        ArgumentNullException.ThrowIfNull(touchedPaths);
        ArgumentNullException.ThrowIfNull(changedDeclarations);

        var conflicts = new List<RefactorConflict>();
        var ordered = touchedPaths.Distinct().OrderBy(path => path.Relative, StringComparer.Ordinal).ToList();
        var writers = string.IsNullOrWhiteSpace(activeSession)
            ? new Dictionary<RepoPath, IReadOnlySet<string>>()
            : sessions.WritersOf(ordered);
        foreach (var path in ordered)
        {
            if (activeSession is not null
                && writers.TryGetValue(path, out var pathWriters)
                && pathWriters.Count > 0
                && !pathWriters.Any(writer => sessions.IsOwnEdit(writer, activeSession)))
            {
                var owner = SessionId.DisplayNameOf(pathWriters.Order(StringComparer.Ordinal).First());
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.SessionOwnership,
                    path,
                    $"{path.Relative} belongs to session {owner}; a refactor from session {activeSession} cannot edit, move, or delete it"));
            }

            if (changedDeclarations.TryGetValue(path, out var declarations) && declarations.Count > 0)
            {
                var single = new Dictionary<RepoPath, IReadOnlyList<string>> { [path] = declarations };
                foreach (var violation in findGuardViolations([path], single))
                {
                    conflicts.Add(new RefactorConflict(
                        RefactorConflictKind.SurfaceGuard,
                        path,
                        $"{violation.Declaration} in {path.Relative} changed under frozen pattern {violation.ViolatedPattern} of {violation.GuardName}"));
                }
            }
        }

        return conflicts;
    }
}
