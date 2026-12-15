using System.Security.Cryptography;
using System.Text;
using Fuse.Harnesses.Setup;
using Fuse.Paths;
namespace Fuse.Hooks;

/// <summary>
///     The repository roots one session's post-edit hooks touched, kept in a file per session under Fuse's local
///     state folder. A session that edits in more than one repository is checked in each of them when it stops,
///     because its stop names only the repository of its working directory. The file holds one root per line, in the
///     order first recorded, and is rewritten through a uniquely named temporary beside it when a new root is
///     recorded, so concurrent hooks never append into one another; past <see cref="MaxRoots"/> roots the oldest are
///     dropped. The file is written best effort: a root that fails to record is checked only when a later post-edit
///     records it.
/// </summary>
internal static class SessionRoots
{
    /// <summary>How many roots one session's file keeps, dropping the oldest recorded past it.</summary>
    internal const int MaxRoots = 64;

    /// <summary>The file holding the roots <paramref name="session"/> touched, under <paramref name="baseDirectory"/>.</summary>
    internal static string FileFor(string baseDirectory, string session) =>
        Path.Combine(baseDirectory, "session-roots", Hash(session) + ".txt");

    /// <summary>
    ///     Records <paramref name="rootPath"/> among the roots <paramref name="session"/> touched, once however often it
    ///     is recorded: a root already held writes no file, and a new one replaces the file through a temporary beside
    ///     it, keeping at most <see cref="MaxRoots"/> roots.
    /// </summary>
    internal static void Record(string baseDirectory, string session, string rootPath)
    {
        try
        {
            var existing = Read(baseDirectory, session);
            if (existing.Contains(rootPath, StringComparer.Ordinal))
                return;
            string[] kept = existing.Count >= MaxRoots
                ? [.. existing.Skip(existing.Count - MaxRoots + 1), rootPath]
                : [.. existing, rootPath];
            WriteAtomic(FileFor(baseDirectory, session), string.Join(Environment.NewLine, kept) + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Records <paramref name="root"/> among the roots <paramref name="session"/> touched.</summary>
    internal static void Record(string session, RepoRoot root) => Record(LocalState.BaseDirectory, session, root.Path);

    /// <summary>The roots <paramref name="session"/> touched, as recorded under <paramref name="baseDirectory"/>, each once in the order first recorded.</summary>
    internal static IReadOnlyList<string> Read(string baseDirectory, string session)
    {
        try
        {
            var path = FileFor(baseDirectory, session);
            if (!File.Exists(path))
                return [];
            return [.. File.ReadAllLines(path).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    ///     The repositories a stop for <paramref name="session"/> checks: <paramref name="current"/> first, then each
    ///     recorded root that still holds a repository, each once. With no session, only <paramref name="current"/>.
    /// </summary>
    internal static IReadOnlyList<RepoRoot> RootsFor(string? session, RepoRoot current)
    {
        var roots = new List<RepoRoot> { current };
        if (session is null)
            return roots;
        foreach (var recorded in Read(LocalState.BaseDirectory, session))
        {
            if (RepoRoot.Find(recorded) is { } found && roots.All(r => r.Path != found.Path))
                roots.Add(found);
        }

        return roots;
    }

    /// <summary>
    ///     Writes <paramref name="content"/> to <paramref name="path"/> through a uniquely named temporary beside it,
    ///     moved onto the path as <see cref="SettingsFile.MoveWithRetry"/> moves a settings file. A concurrent reader
    ///     sees the file before or after, never half written; a failure deletes the temporary and throws.
    /// </summary>
    private static void WriteAtomic(string path, string content)
    {
        var folder = Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"the session roots path has no directory: {path}");
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid().ToString("N")}.tmp");
        try
        {
            File.WriteAllText(temp, content);
            SettingsFile.MoveWithRetry(() => File.Move(temp, path, overwrite: true), Thread.Sleep);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The write itself failed; the exception below is the one to show.
            }

            throw;
        }
    }

    // 128 bits of the session hash name the file: two sessions merge their roots only on a collision past any fleet size.
    private static string Hash(string session) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32];
}
