using System.Text.RegularExpressions;
using Fuse.Identity;
namespace Fuse.Paths;

/// <summary>
///     Fuse's folders in the user's local application data: the engine copies, one per build, and a state directory per
///     repository (<see cref="RepoRoot.StateDirectory"/>) and a shared directory per git common directory
///     (<see cref="RepoRoot.SharedStateDirectory"/>). Each is removed once nothing uses it, because a new build and a
///     repository that is deleted, such as a temporary one, would otherwise each leave one behind for good.
/// </summary>
internal static partial class LocalState
{
    private const string InUsePrefix = ".in-use-";
    private const string RootFile = "root";
    private const string CleanupMarker = ".cleaned";

    /// <summary>A copy younger than this may be one a client has just made and whose engine has not started yet.</summary>
    private static readonly TimeSpan NewCopyGrace = TimeSpan.FromMinutes(10);

    /// <summary>A state directory written to within this time may still be in use, whatever its repository.</summary>
    private static readonly TimeSpan StateGrace = TimeSpan.FromDays(1);

    /// <summary>The folder holding Fuse's local state: <c>fuse</c> in the user's local application data.</summary>
    public static string BaseDirectory { get; } = Path.Combine(ResolveLocalApplicationData(), "fuse");

    private static string ResolveLocalApplicationData()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } localAppData && Path.IsPathRooted(localAppData))
            {
                System.IO.Directory.CreateDirectory(localAppData);
                return localAppData;
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdgDataHome && Path.IsPathRooted(xdgDataHome))
            {
                System.IO.Directory.CreateDirectory(xdgDataHome);
                return xdgDataHome;
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
    }

    /// <summary>The folder holding one engine copy per build.</summary>
    public static string EngineCopies => Path.Combine(BaseDirectory, "engine");

    /// <summary>The folder holding one state directory per repository.</summary>
    public static string Repositories => Path.Combine(BaseDirectory, "repos");

    /// <summary>The file an engine records its working set and idle time in, inside its state directory, for the machine budget.</summary>
    public const string EngineMemoryFile = "engine-memory.txt";

    /// <summary>The directory the stored project graphs are kept in, under a shared directory.</summary>
    public static string GraphDirectory(string sharedStateDirectory) => Path.Combine(sharedStateDirectory, "graph");

    /// <summary>
    ///     The file the engine keeps <paramref name="session"/>'s last answer in, under <c>sessions</c> in
    ///     <paramref name="stateDirectory"/>, named by <see cref="SessionId.FileKey"/>: a session registered as
    ///     <c>worker-1</c> reads at <c>sessions/worker-1.json</c>, the spelling <c>fuse watch</c> names it by.
    /// </summary>
    public static string SessionAnswerFile(string stateDirectory, SessionId session) =>
        Path.Combine(stateDirectory, "sessions", session.FileKey + ".json");

    /// <summary>
    ///     The folder a finished Microsoft.Testing.Platform run copies its test maps into for the engine's dynamic test
    ///     map to read, one subfolder per test project, under <paramref name="sharedStateDirectory"/>.
    /// </summary>
    public static string DynamicMapIncomingDirectory(string sharedStateDirectory) =>
        Path.Combine(sharedStateDirectory, "test-maps", "incoming");

    /// <summary>
    ///     Marks <paramref name="copy"/> as used by this process until the returned handle is disposed, with a lock file
    ///     that no other process can open while it is held, on Windows and on Unix alike.
    /// </summary>
    public static IDisposable HoldEngineCopy(string copy) =>
        new FileStream(Path.Combine(copy, InUsePrefix + Environment.ProcessId), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    /// <summary>
    ///     Marks <paramref name="folder"/>, a copy of build output that a test run runs from, as used by that run until the
    ///     returned handle is disposed, so the engine neither changes nor deletes it meanwhile. Each run holds a lock file of
    ///     its own, so runs in one process do not share one.
    /// </summary>
    public static IDisposable HoldTestCopy(string folder) =>
        new FileStream(Path.Combine(folder, $"{InUsePrefix}{Environment.ProcessId}-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    /// <summary>True while a process holds <paramref name="folder"/> through <see cref="HoldEngineCopy"/> or <see cref="HoldTestCopy"/>.</summary>
    public static bool IsInUse(string folder) => System.IO.Directory.Exists(folder) && IsHeld(folder);

    /// <summary>
    ///     Deletes each engine copy in <paramref name="engineCopies"/> other than <paramref name="keep"/> that no engine
    ///     holds and that is older than <see cref="NewCopyGrace"/>. A copy whose files cannot be deleted stays.
    /// </summary>
    public static void RemoveUnusedEngineCopies(string engineCopies, string keep, DateTime utcNow)
    {
        if (!System.IO.Directory.Exists(engineCopies))
            return;
        foreach (var copy in System.IO.Directory.EnumerateDirectories(engineCopies))
        {
            if (Path.GetFullPath(copy).TrimEnd(Path.DirectorySeparatorChar).Equals(Path.GetFullPath(keep).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || utcNow - System.IO.Directory.GetLastWriteTimeUtc(copy) < NewCopyGrace
                || IsHeld(copy))
                continue;
            TryDelete(copy);
        }
    }

    /// <summary>
    ///     Creates <paramref name="root"/>'s state directory and its shared directory if needed and records which
    ///     repository each belongs to, so a later cleanup can tell when the repository is gone. Every process that
    ///     creates a directory calls this: a client that only builds or a hook that only logs leaves a directory the
    ///     cleanup must be able to remove too.
    /// </summary>
    /// <remarks>
    ///     Each directory's name derives from what it records, so the recorded text never changes once written. Writing
    ///     effort: another process may be writing the same text, and a directory that cannot be written is reported by
    ///     whatever the caller writes next.
    /// </remarks>
    public static void RecordRoot(RepoRoot root)
    {
        Record(root.StateDirectory, root.Path);
        // The shared directory belongs to the common directory, so the cleanup removes it once the repository is
        // gone; every worktree records the same text.
        if (!root.SharedStateDirectory.Equals(root.StateDirectory, StringComparison.Ordinal))
            Record(root.SharedStateDirectory, root.GitCommonDirectory ?? root.Path);
    }

    private static void Record(string directory, string content)
    {
        System.IO.Directory.CreateDirectory(directory);
        var recorded = Path.Combine(directory, RootFile);
        if (File.Exists(recorded))
            return;
        try
        {
            File.WriteAllText(recorded, content);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    ///     At most once a day, deletes the state directories in <paramref name="repositories"/> whose repository no longer
    ///     exists and that nothing wrote to within <see cref="StateGrace"/>. Returns how many it deleted.
    /// </summary>
    public static int RemoveStateOfMissingRepositories(string repositories, DateTime utcNow)
    {
        var marker = Path.Combine(repositories, CleanupMarker);
        if (!System.IO.Directory.Exists(repositories) || (File.Exists(marker) && utcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromDays(1)))
            return 0;
        File.WriteAllText(marker, "");
        File.SetLastWriteTimeUtc(marker, utcNow);

        var removed = 0;
        foreach (var state in System.IO.Directory.EnumerateDirectories(repositories))
        {
            if (utcNow - LastWrite(state) < StateGrace || RootOf(state) is not { } root || System.IO.Directory.Exists(root))
                continue;
            if (TryDelete(state))
                removed++;
        }

        return removed;
    }

    /// <summary>
    ///     The repository a state directory belongs to: from its <see cref="RootFile"/>, or for a state directory an
    ///     earlier build wrote, from the engine log's start line. Null when neither says.
    /// </summary>
    internal static string? RootOf(string state)
    {
        var recorded = Path.Combine(state, RootFile);
        if (File.Exists(recorded))
            return File.ReadAllText(recorded).Trim();
        var log = Path.Combine(state, "engine.log");
        if (!File.Exists(log))
            return null;
        using var reader = new StreamReader(log);
        for (var i = 0; i < 20 && reader.ReadLine() is { } line; i++)
        {
            if (StartLine().Match(line) is { Success: true } match)
                return match.Groups["root"].Value;
        }

        return null;
    }

    private static DateTime LastWrite(string directory) =>
        System.IO.Directory.EnumerateFiles(directory).Select(File.GetLastWriteTimeUtc).Append(System.IO.Directory.GetLastWriteTimeUtc(directory)).Max();

    private static bool IsHeld(string copy)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(copy, InUsePrefix + "*"))
        {
            try
            {
                // The engine holds this file with FileShare.None; opening it succeeds only when that engine has exited.
                using var probe = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryDelete(string directory)
    {
        try
        {
            System.IO.Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    ///     The process id of the last engine that started for the state directory <paramref name="state"/>, from the engine
    ///     log's start line, or null when the log names none.
    /// </summary>
    public static int? LastEnginePid(string state)
    {
        var log = Path.Combine(state, "engine.log");
        if (!File.Exists(log))
            return null;
        int? pid = null;
        try
        {
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (StartLine().Match(line) is { Success: true } match)
                    pid = int.Parse(match.Groups["pid"].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return pid;
    }

    [GeneratedRegex(@" started for (?<root>.+) \(pid (?<pid>\d+)\)$")]
    private static partial Regex StartLine();
}
