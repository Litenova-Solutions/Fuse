using System.Runtime.InteropServices;
namespace Fuse.Testing.Shadow;

/// <summary>Mirrors build output into a shadow copy without overwriting emitted files, hard-linking where possible.</summary>
internal sealed class ShadowFileMirror
{
    /// <summary>
    ///     Overlays <paramref name="source"/> onto <paramref name="target"/> for files whose size or time differ; files
    ///     only in the target stay, and so do the destinations in <paramref name="emitted"/>, which are about to be
    ///     emitted. Assemblies and program databases are linked where the operating system supports it, falling back to
    ///     <see cref="File.Copy(string, string)"/> when cross-volume or unsupported; every other file is copied, because
    ///     a test process writes data, configuration and log files next to its assembly, and through a link such a write
    ///     would land in build output. Each new entry is prepared under a temporary name and moved over its destination,
    ///     so a hardlink there is replaced instead of written through into build output.
    /// </summary>
    internal static void Mirror(string source, string target, IReadOnlyCollection<string> emitted)
    {
        var skipped = new HashSet<string>(emitted, StringComparer.OrdinalIgnoreCase);
        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hardlinksUnsupported = false;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            if (skipped.Contains(destination))
                continue;
            var from = new FileInfo(file);
            var to = new FileInfo(destination);
            if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc)
                continue;
            var directory = Path.GetDirectoryName(destination) ?? throw new InvalidOperationException("shadow destination path has no directory.");
            if (createdDirectories.Add(directory))
                Directory.CreateDirectory(directory);
            var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!hardlinksUnsupported && ShadowBuildFreshness.IsLinkable(file))
                {
                    var linkResult = TryCreateHardLink(file, temp);
                    if (linkResult == HardLinkResult.Created)
                    {
                        MoveOver(temp, destination);
                        continue;
                    }

                    if (linkResult == HardLinkResult.Unsupported)
                        hardlinksUnsupported = true;
                }

                // The link path moved its temporary into place and continued above, so this temporary holds the
                // fresh copy, never a link: setting the source write time on it cannot reach build output.
                File.Copy(file, temp);
                File.SetLastWriteTimeUtc(temp, from.LastWriteTimeUtc);
                MoveOver(temp, destination);
            }
            finally
            {
                ShadowCopyAllocator.TryDelete(temp);
            }
        }
    }

    /// <summary>
    ///     Replaces <paramref name="destination"/> with <paramref name="temp"/>, a file in the same folder. The move
    ///     replaces the directory entry, so a hardlink into build output that is still there keeps the file it shares
    ///     untouched, and a reader never sees the destination missing. A read-only entry is cleared first, because
    ///     Windows cannot replace one otherwise.
    /// </summary>
    internal static void MoveOver(string temp, string destination)
    {
        try
        {
            File.Move(temp, destination, overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            File.SetAttributes(destination, FileAttributes.Normal);
            File.Delete(destination);
            File.Move(temp, destination);
        }
    }

    private static HardLinkResult TryCreateHardLink(string existingSourcePath, string newLinkPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (Native.CreateHardLinkW(newLinkPath, existingSourcePath, 0))
                    return HardLinkResult.Created;
                var error = Marshal.GetLastPInvokeError();
                // 1: ERROR_INVALID_FUNCTION, 5: ERROR_ACCESS_DENIED, 17: ERROR_NOT_SAME_DEVICE, 50: ERROR_NOT_SUPPORTED.
                return error is 1 or 5 or 17 or 50 ? HardLinkResult.Unsupported : HardLinkResult.PerFileFallback;
            }

            if (Native.link(existingSourcePath, newLinkPath) == 0)
                return HardLinkResult.Created;
            var errno = Marshal.GetLastPInvokeError();
            // 1: EPERM, 13: EACCES, 18: EXDEV, 45/95/102: ENOTSUP/EOPNOTSUPP across Linux and macOS.
            return errno is 1 or 13 or 18 or 45 or 95 or 102 ? HardLinkResult.Unsupported : HardLinkResult.PerFileFallback;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return HardLinkResult.Unsupported;
        }
    }

    private enum HardLinkResult
    {
        Created,
        PerFileFallback,
        Unsupported,
    }

    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
#pragma warning disable CA2101, SYSLIB1054 // UTF-8 marshalling is what libc expects.
        public static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath, [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath);
#pragma warning restore CA2101, SYSLIB1054
    }
}
