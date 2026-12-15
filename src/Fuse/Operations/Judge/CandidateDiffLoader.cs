using System.Text;
using Fuse.Dotnet.Processes;
using Fuse.Protocol.Requests;
namespace Fuse.Operations.Judge;

/// <summary>Reads candidate diffs for the judge from patch files and worktree directories.</summary>
internal static class CandidateDiffLoader
{
    /// <summary>How many leading bytes of an untracked file decide whether it is binary, sniffed from a stream before the file is read.</summary>
    private const int BinarySniffBytes = 8000;

    internal static async Task<(JudgeRequest.Candidate? Candidate, string? Refusal)> LoadCandidateAsync(
        string spec,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        string full;
        try
        {
            full = Path.GetFullPath(spec, workingDirectory);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, $"fuse: '{spec}' is not a valid path");
        }

        if (Directory.Exists(full))
        {
            var diffResult = await ProcessRunner.RunAsync("git", ["-C", full, "diff", "--no-color", "--binary", "HEAD"], full, cancellationToken).ConfigureAwait(false);
            if (diffResult.ExitCode != 0)
                return (null, $"fuse: git diff failed for worktree '{spec}': {diffResult.Output.Trim()}");

            var sb = new StringBuilder(diffResult.Output);
            var untracked = await ProcessRunner.RunAsync("git", ["-C", full, "ls-files", "--others", "--exclude-standard"], full, cancellationToken).ConfigureAwait(false);
            if (untracked.ExitCode == 0)
            {
                foreach (var rel in untracked.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var normalized = rel.Replace('\\', '/');
                    var filePath = Path.Combine(full, rel);
                    if (!File.Exists(filePath))
                        continue;
                    var mode = FileModeOf(filePath);
                    if (await IsBinaryAsync(filePath, cancellationToken).ConfigureAwait(false))
                    {
                        AppendBinaryAddedDiff(sb, normalized, mode);
                        continue;
                    }

                    var content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
                    AppendAddedFileDiff(sb, normalized, content, mode);
                }
            }

            var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return (new JudgeRequest.Candidate(string.IsNullOrEmpty(name) ? spec : name, sb.ToString(), full), null);
        }

        if (File.Exists(full))
        {
            var diff = await File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false);
            return (new JudgeRequest.Candidate(Path.GetFileName(full), diff), null);
        }

        return (null, $"fuse: patch or worktree '{spec}' does not exist");
    }

    /// <summary>The git mode of <paramref name="filePath"/>: an executable file is 100755, every other file 100644.</summary>
    private static string FileModeOf(string filePath) =>
        !OperatingSystem.IsWindows() && File.GetUnixFileMode(filePath).HasFlag(UnixFileMode.UserExecute) ? "100755" : "100644";

    /// <summary>True when a NUL byte appears in the first <see cref="BinarySniffBytes"/> bytes of the file, read as a stream so a large binary is never loaded whole.</summary>
    private static async Task<bool> IsBinaryAsync(string filePath, CancellationToken cancellationToken)
    {
        var buffer = new byte[BinarySniffBytes];
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, BinarySniffBytes, useAsync: true);
        var read = 0;
        while (read < buffer.Length)
        {
            var chunk = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (chunk == 0)
                break;
            read += chunk;
        }

        return buffer.AsSpan(0, read).IndexOf((byte)0) >= 0;
    }

    private static void AppendAddedFileDiff(StringBuilder sb, string relativePath, string content, string mode)
    {
        var lines = content.Split('\n');
        var count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        if (sb.Length > 0 && sb[^1] != '\n')
            sb.Append('\n');
        sb.Append($"diff --git a/{relativePath} b/{relativePath}\n");
        sb.Append($"new file mode {mode}\n");
        sb.Append("--- /dev/null\n");
        sb.Append($"+++ b/{relativePath}\n");
        sb.Append($"@@ -0,0 +1,{count} @@\n");
        for (var i = 0; i < count; i++)
            sb.Append('+').Append(lines[i]).Append('\n');
        if (count > 0 && !content.EndsWith('\n'))
            sb.Append("\\ No newline at end of file\n");
    }

    /// <summary>Appends the binary-added stanza git itself prints for a binary file, so no text diff mangles its bytes.</summary>
    private static void AppendBinaryAddedDiff(StringBuilder sb, string relativePath, string mode)
    {
        if (sb.Length > 0 && sb[^1] != '\n')
            sb.Append('\n');
        sb.Append($"diff --git a/{relativePath} b/{relativePath}\n");
        sb.Append($"new file mode {mode}\n");
        sb.Append($"Binary files /dev/null and b/{relativePath} differ\n");
    }
}
