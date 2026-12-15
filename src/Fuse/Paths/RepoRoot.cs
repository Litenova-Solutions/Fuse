using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
namespace Fuse.Paths;

/// <summary>
///     The canonical root of a git repository: the nearest ancestor holding <c>.git</c>, resolved through
///     junctions, symlinks, <c>subst</c> drives and 8.3 short names so every spelling of a path maps to one engine. Every
///     <see cref="RepoPath"/> comes from it (<see cref="PathOf"/>), so one file has one value however it is spelled.
/// </summary>
internal sealed class RepoRoot
{
    /// <summary>Whether the volume holding each canonical root compares paths without regard to case, probed once per root path.</summary>
    private static readonly ConcurrentDictionary<string, bool> VolumeCaseInsensitiveByRoot = new(StringComparer.Ordinal);

    private RepoRoot(string path)
    {
        Path = path;
        VolumeIsCaseInsensitive = VolumeCaseInsensitiveByRoot.GetOrAdd(path, static p => ProbeVolumeIsCaseInsensitive(p));
        PathComparison = VolumeIsCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        GitCommonDirectory = CommonDirectory(path);
        SharedStateDirectory = GitCommonDirectory is null
            ? StateDirectory
            : System.IO.Path.Combine(LocalState.Repositories, "shared-" + Hash(KeyString(GitCommonDirectory)));
    }

    /// <summary>True when the volume holding this root compares file names without regard to case, as a Windows volume or a default macOS volume does.</summary>
    internal bool VolumeIsCaseInsensitive { get; }

    /// <summary>How the volume holding this root compares two spellings of a path. Every <see cref="RepoPath"/> of this root compares this way.</summary>
    internal StringComparison PathComparison { get; }

    /// <summary>Absolute canonical path without a trailing separator.</summary>
    public string Path { get; }

    /// <summary>
    ///     Name of the engine's pipe for this repository. Keyed by canonical <see cref="GitCommonDirectory"/> when
    ///     available so every worktree of one repository shares one hypervisor engine, and by <see cref="Path"/>
    ///     otherwise. Case-insensitive on Windows, where paths are.
    /// </summary>
    public string PipeName => "fuse-" + EngineKey;

    /// <summary>Alias for <see cref="PipeName"/>, naming the shared hypervisor pipe keyed by <see cref="GitCommonDirectory"/>.</summary>
    public string EnginePipeName => PipeName;

    /// <summary>Name of the engine's single-instance mutex, keyed alongside <see cref="EnginePipeName"/>.</summary>
    public string EngineMutexName => "fuse-engine-" + EnginePipeName;

    /// <summary>
    ///     Directory for Fuse's own per-worktree files (engine log, hook log, shadow test output, test results,
    ///     sessions, build locks). It lives in the user's local application data, so Fuse never writes inside the
    ///     repository.
    /// </summary>
    public string StateDirectory => System.IO.Path.Combine(LocalState.Repositories, WorktreeKey);

    private string WorktreeKey => Hash(KeyString(Path));

    private string EngineKey => GitCommonDirectory is null ? WorktreeKey : Hash(KeyString(GitCommonDirectory));

    private string KeyString(string path) => VolumeIsCaseInsensitive ? path.ToUpperInvariant() : path;

    /// <summary>
    ///     True when <paramref name="directory"/>'s volume answers to a name in a case no entry there has. The probe
    ///     flips the case of the first entry that has a letter to flip and asks for that spelling: an answer means the
    ///     volume ignores case, and no answer, for an entry that is there, means it does not. A directory with no such
    ///     entry falls back to the operating system's usual volume: case-insensitive on Windows and macOS, sensitive elsewhere.
    /// </summary>
    internal static bool ProbeVolumeIsCaseInsensitive(string directory)
    {
        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(directory))
                names.Add(System.IO.Path.GetFileName(entry));

            foreach (var name in names)
            {
                var flipped = FlipCase(name);
                if (string.Equals(flipped, name, StringComparison.Ordinal) || names.Contains(flipped))
                    continue;
                var spelled = System.IO.Path.Combine(directory, flipped);
                return File.Exists(spelled) || System.IO.Directory.Exists(spelled);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    }

    private static string FlipCase(string name)
    {
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            chars[i] = char.IsUpper(chars[i]) ? char.ToLowerInvariant(chars[i]) : char.ToUpperInvariant(chars[i]);
        return new string(chars);
    }

    /// <summary>
    ///     The git common directory: what <c>git rev-parse --git-common-dir</c> answers, read from the <c>.git</c> file
    ///     and its <c>commondir</c> file instead of starting git. Every worktree of one repository has the same one, so
    ///     the state worktrees share is keyed by it. Null when it cannot be read, such as when the repository is damaged.
    /// </summary>
    public string? GitCommonDirectory { get; }

    /// <summary>
    ///     Directory for the state the worktrees of one repository share (stored baselines, analyzer copies), keyed by
    ///     <see cref="GitCommonDirectory"/>. Sessions, build locks and logs stay in <see cref="StateDirectory"/>, one per
    ///     worktree. When the common directory cannot be read this is the state directory, so nothing is shared but
    ///     everything still works.
    /// </summary>
    public string SharedStateDirectory { get; }

    /// <summary>Finds the repository containing <paramref name="start"/>, or null when there is none.</summary>
    public static RepoRoot? Find(string start)
    {
        var dir = new DirectoryInfo(Canonicalize(System.IO.Path.GetFullPath(start)));
        if (!dir.Exists && dir.Parent is not null)
            dir = dir.Parent;
        for (var d = dir; d is not null; d = d.Parent)
        {
            var git = System.IO.Path.Combine(d.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return new RepoRoot(d.FullName.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
        }

        return null;
    }

    /// <summary>The repository path <paramref name="path"/> names, given absolute or relative to the root.</summary>
    /// <remarks>
    ///     A path spelled under the root is only made absolute and normalized (separators, <c>.</c> and <c>..</c>
    ///     segments, and 8.3 short names, which <see cref="System.IO.Path.GetFullPath(string)"/> expands). Any other
    ///     spelling is canonicalized, so a path given through a junction, a symlink or a <c>subst</c> drive of the root is
    ///     the same value as the path spelled under the root. That costs a file system call, which the common case, a
    ///     path spelled under the root, does not pay.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or not a valid path, for example because it holds a NUL character.</exception>
    public RepoPath PathOf(string path)
    {
        var full = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(Path, path));
        if (Contains(full))
            return new RepoPath(this, full);
        // Only a spelling of the root is replaced. A path that stays outside the root keeps the spelling it was given,
        // because Roslyn and MSBuild name a linked file by that spelling, and the check looks the file up by it.
        var canonical = Canonicalize(full);
        return new RepoPath(this, Contains(canonical) ? canonical : full);
    }

    /// <summary>
    ///     The value for a path someone named, such as a file in a request, in the spelling the file system holds it
    ///     under. On a file system that ignores case, <c>lib/calc.cs</c> becomes <c>Lib/Calc.cs</c>, the spelling git
    ///     knows the file by, so it is read at HEAD and not taken for a file HEAD does not have. It costs a file system
    ///     call, so it is for the few paths a request names, not for every path the engine handles.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or not a valid path.</exception>
    public RepoPath PathOfNamed(string path)
    {
        var full = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(Path, path));
        var canonical = Canonicalize(full);
        return new RepoPath(this, Contains(canonical) ? canonical : full);
    }

    /// <summary>
    ///     True when <paramref name="absolute"/> is the root or a path under it in the root's own spelling, compared the
    ///     way the file system does. It canonicalizes nothing, so it costs no file system call, and a path under another
    ///     spelling of the root is not contained.
    /// </summary>
    public bool Contains(string absolute) =>
        absolute.StartsWith(Path, PathComparison)
        && (absolute.Length == Path.Length || absolute[Path.Length] == System.IO.Path.DirectorySeparatorChar || absolute[Path.Length] == System.IO.Path.AltDirectorySeparatorChar);

    /// <summary>
    ///     <paramref name="value"/> with every spelling of the root's path taken out, compared the way the file system
    ///     does, so a value that names a path under the root reads alike in every worktree of the repository.
    /// </summary>
    public string WithoutRoot(string value) => ReplaceRoot(value, "", "");

    /// <summary>
    ///     Replaces every spelling of <see cref="Path"/> in <paramref name="value"/> using the file system's path
    ///     comparison: <paramref name="nativeReplacement"/> for native-separator spellings and
    ///     <paramref name="forwardReplacement"/> for forward-slash spellings.
    /// </summary>
    public string ReplaceRoot(string value, string nativeReplacement, string? forwardReplacement = null)
    {
        var result = value;
        var forwardSpelling = Path.Replace('\\', '/');
        var backSpelling = Path.Replace('/', '\\');
        var pairs = new List<(string Spelling, string Replacement)> { (Path, nativeReplacement) };
        if (!string.Equals(forwardSpelling, Path, StringComparison.Ordinal))
            pairs.Add((forwardSpelling, forwardReplacement ?? nativeReplacement));
        if (!string.Equals(backSpelling, Path, StringComparison.Ordinal) && !string.Equals(backSpelling, forwardSpelling, StringComparison.Ordinal))
            pairs.Add((backSpelling, nativeReplacement));

        foreach (var (spelling, replacement) in pairs)
        {
            var start = 0;
            int index;
            while (start <= result.Length - spelling.Length && (index = result.IndexOf(spelling, start, PathComparison)) >= 0)
            {
                result = result[..index] + replacement + result[(index + spelling.Length)..];
                start = index + replacement.Length;
            }
        }

        return result;
    }

    /// <summary>
    ///     The canonical git common directory of the repository <paramref name="root"/>: its <c>.git</c> directory, or
    ///     for a worktree or submodule the directory its <c>.git</c> file's <c>commondir</c> file names. Null when it
    ///     cannot be read.
    /// </summary>
    private static string? CommonDirectory(string root)
    {
        try
        {
            var dotGit = System.IO.Path.Combine(root, ".git");
            var gitDir = dotGit;
            if (File.Exists(dotGit))
            {
                var line = File.ReadAllText(dotGit).Trim();
                if (!line.StartsWith("gitdir:", StringComparison.Ordinal))
                    return null;
                var target = line["gitdir:".Length..].Trim();
                if (target.Length == 0)
                    return null;
                gitDir = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(target) ? target : System.IO.Path.Combine(root, target));
            }
            else if (!Directory.Exists(dotGit))
            {
                return null;
            }

            var common = gitDir;
            var commonFile = System.IO.Path.Combine(gitDir, "commondir");
            if (File.Exists(commonFile))
            {
                var text = File.ReadAllText(commonFile).Trim();
                if (text.Length == 0)
                    return null;
                common = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(text) ? text : System.IO.Path.Combine(gitDir, text));
            }

            return Canonicalize(common).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(bytes)[..16];
    }

    /// <summary>
    ///     Resolves a path to its final form. A path that does not exist, such as a deleted file, resolves through its
    ///     deepest folder that does, with the rest appended as given; a path none of whose folders resolves is returned
    ///     unchanged.
    /// </summary>
    internal static string Canonicalize(string path)
    {
        var rest = "";
        for (var current = path; !string.IsNullOrEmpty(current); current = System.IO.Path.GetDirectoryName(current))
        {
            if (FinalPath(current) is { } resolved)
                return rest.Length == 0 ? resolved : System.IO.Path.Join(resolved, rest);
            var name = System.IO.Path.GetFileName(current);
            if (name.Length == 0)
                break;
            rest = rest.Length == 0 ? name : System.IO.Path.Join(name, rest);
        }

        return path;
    }

    private static string? FinalPath(string path)
    {
        try
        {
            return OperatingSystem.IsWindows() ? WindowsFinalPath(path) : UnixRealPath(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static string? WindowsFinalPath(string path)
    {
        const uint fileReadAttributes = 0x80;
        const uint shareAll = 0x7;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var handle = Native.CreateFileW(path, fileReadAttributes, shareAll, 0, openExisting, backupSemantics, 0);
        if (handle.IsInvalid)
            return null;
        var buffer = new char[1024];
        uint length;
        while (true)
        {
            length = Native.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
                return null;
            if (length < (uint)buffer.Length)
                break;
            // The buffer was too small and length is the size the path needs, null included: grow to it and ask again.
            if (length > 32768)
                return null;
            buffer = new char[length];
        }

        var result = new string(buffer, 0, (int)length);
        if (result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + result[8..];
        if (result.StartsWith(@"\\?\", StringComparison.Ordinal))
            return result[4..];
        return result;
    }

    private static string? UnixRealPath(string path)
    {
        var ptr = Native.realpath(path, 0);
        if (ptr == 0)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            Native.free(ptr);
        }
    }

    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
            string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetFinalPathNameByHandleW(
            Microsoft.Win32.SafeHandles.SafeFileHandle handle, [Out] char[] buffer, uint length, uint flags);

        [DllImport("libc", EntryPoint = "realpath")]
#pragma warning disable CA2101, SYSLIB1054 // UTF-8 marshalling is what libc expects.
        public static extern nint realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint resolved);
#pragma warning restore CA2101, SYSLIB1054

        [DllImport("libc", EntryPoint = "free")]
        public static extern void free(nint ptr);
    }
}
