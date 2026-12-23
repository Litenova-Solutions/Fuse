using System.ComponentModel;
using System.Diagnostics;
using System.Text;
namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     Runs one worker attempt: starts the runner with an argument list (never a shell string), feeds it the prompt on
///     standard input when the runner reads it there, streams its standard output and error into log files under Fuse's
///     state directory, and kills the whole process tree when the attempt stalls, outlives its hard timeout, or is
///     cancelled. The executor is a plain delegate so a test injects a deterministic worker without starting a process.
/// </summary>
internal static class SwarmWorkerProcess
{
    /// <summary>How often the monitor checks the process, its output and the two timeouts.</summary>
    private const int PollMilliseconds = 200;

    /// <summary>How many bytes one log file keeps before it truncates, so a runaway worker cannot fill the disk.</summary>
    private const long MaxLogBytes = 64L * 1024 * 1024;

    /// <summary>How many trailing bytes of a log the quota and authentication check reads.</summary>
    private const int TailBytes = 64 * 1024;

    /// <summary>The line one log file gains once it reaches <see cref="MaxLogBytes"/>.</summary>
    private const string TruncationMarker = "[output truncated after the log limit]";

    /// <summary>
    ///     Lowercase phrases that mark a worker log as a quota or authentication failure, so the runner tries its next
    ///     runner instead of counting the attempt as the slice's work. The bare HTTP status codes match only as whole
    ///     numbers, so a compiler error such as CS0429 is not read as a <c>429</c>.
    /// </summary>
    internal static readonly string[] QuotaOrAuthMarkers =
    [
        "429",
        "401",
        "403",
        "quota",
        "insufficient_quota",
        "rate limit",
        "rate_limit",
        "rate-limit",
        "too many requests",
        "usage limit",
        "credit balance",
        "out of credits",
        "insufficient credit",
        "unauthorized",
        "unauthenticated",
        "not authenticated",
        "not logged in",
        "authentication failed",
        "invalid api key",
    ];

    /// <summary>Runs <paramref name="invocation"/>'s worker to completion, a stall, or its hard timeout.</summary>
    /// <param name="invocation">The worker attempt to run.</param>
    /// <param name="cancellationToken">Kills the worker's process tree when cancelled.</param>
    /// <returns>How the attempt ended, with its log and completion record paths.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal static async Task<SwarmWorkerOutcome> ExecuteAsync(SwarmWorkerInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var stdoutPath = invocation.LogPath;
        var stderrPath = invocation.LogPath + ".stderr";
        Directory.CreateDirectory(Path.GetDirectoryName(stdoutPath) ?? ".");
        var stopwatch = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(invocation.Executable)
        {
            WorkingDirectory = invocation.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in invocation.Arguments)
            psi.ArgumentList.Add(argument);
        foreach (var (key, value) in invocation.EnvironmentVariables)
            psi.Environment[key] = value;

        var lastOutput = Environment.TickCount64;
        using var process = new Process { StartInfo = psi };
        using var stdout = OpenLog(stdoutPath);
        using var stderr = OpenLog(stderrPath);
        try
        {
            if (!process.Start())
                return await StartFailureAsync(stdout, stderr, invocation, "the process did not start", stopwatch).ConfigureAwait(false);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return await StartFailureAsync(stdout, stderr, invocation, e.Message, stopwatch).ConfigureAwait(false);
        }

        var stdoutPump = PumpAsync(process.StandardOutput, stdout, () => Interlocked.Exchange(ref lastOutput, Environment.TickCount64));
        var stderrPump = PumpAsync(process.StandardError, stderr, () => Interlocked.Exchange(ref lastOutput, Environment.TickCount64));
        // The prompt write does not gate the timeouts: a worker that never reads its standard input would otherwise block
        // the monitor and outlive both timeouts and the caller's cancellation.
        var promptWrite = FeedPromptAsync(process, invocation);

        var timedOut = false;
        var stalled = false;
        var cancelled = false;
        try
        {
            while (!process.HasExited)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                if (stopwatch.Elapsed >= invocation.HardTimeout)
                {
                    timedOut = true;
                    break;
                }

                if (Environment.TickCount64 - Interlocked.Read(ref lastOutput) >= (long)invocation.StallTimeout.TotalMilliseconds)
                {
                    stalled = true;
                    break;
                }

                await Task.Delay(PollMilliseconds, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            KillProcessTree(process);
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
        await promptWrite.ConfigureAwait(false);
        stopwatch.Stop();
        if (cancelled)
            cancellationToken.ThrowIfCancellationRequested();
        var exitCode = ExitCodeOf(process);
        return new SwarmWorkerOutcome(
            exitCode,
            timedOut,
            stalled,
            exitCode != 0 && LooksLikeQuotaOrAuthFailure(stdoutPath, stderrPath),
            stdoutPath,
            invocation.DonePath,
            stopwatch.ElapsedMilliseconds);
    }

    /// <summary>Opens one log file for streaming, replacing an earlier attempt's log.</summary>
    /// <param name="path">The log file path.</param>
    /// <returns>The writer the log streams through.</returns>
    private static StreamWriter OpenLog(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };

    /// <summary>Writes the start failure into both logs and answers the outcome for it.</summary>
    /// <param name="stdout">The standard output log writer.</param>
    /// <param name="stderr">The standard error log writer.</param>
    /// <param name="invocation">The worker attempt that could not start.</param>
    /// <param name="message">Why the process could not start.</param>
    /// <param name="stopwatch">The attempt's running clock.</param>
    /// <returns>The failed outcome.</returns>
    private static async Task<SwarmWorkerOutcome> StartFailureAsync(
        StreamWriter stdout,
        StreamWriter stderr,
        SwarmWorkerInvocation invocation,
        string message,
        Stopwatch stopwatch)
    {
        await stderr.WriteLineAsync($"fuse: could not start {invocation.Executable}: {message}").ConfigureAwait(false);
        stopwatch.Stop();
        return new SwarmWorkerOutcome(-1, false, false, false, invocation.LogPath, invocation.DonePath, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>Copies one stream line by line into its log until the stream ends or the log reaches its limit.</summary>
    /// <param name="reader">The worker's redirected stream.</param>
    /// <param name="log">The log file the lines stream through.</param>
    /// <param name="touch">Marks that the worker wrote output, renewing the inactivity timeout.</param>
    /// <returns>A task that completes when the stream ends.</returns>
    private static async Task PumpAsync(StreamReader reader, StreamWriter log, Action touch)
    {
        long written = 0;
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            touch();
            if (written >= MaxLogBytes)
                continue;
            written += Encoding.UTF8.GetByteCount(line) + 1;
            await log.WriteLineAsync(line).ConfigureAwait(false);
            if (written >= MaxLogBytes)
                await log.WriteLineAsync(TruncationMarker).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the prompt to standard input when the runner reads it there, then closes the stream.</summary>
    /// <param name="process">The started worker.</param>
    /// <param name="invocation">The worker attempt whose prompt is fed.</param>
    /// <returns>A task to await; a worker that exits before reading its prompt is not an error.</returns>
    private static async Task FeedPromptAsync(Process process, SwarmWorkerInvocation invocation)
    {
        try
        {
            if (invocation.PromptViaStdin)
                await process.StandardInput.WriteAsync(invocation.PromptText).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>Kills the worker's whole process tree on a timeout, a stall or a cancellation, ignoring a process that already exited.</summary>
    /// <param name="process">The started worker.</param>
    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    /// <summary>The exit code of a worker that has exited, or -1 when it cannot be read.</summary>
    /// <param name="process">The exited worker.</param>
    /// <returns>The exit code.</returns>
    private static int ExitCodeOf(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return -1;
        }
    }

    /// <summary>True when either log's tail reads as a quota or authentication failure.</summary>
    /// <param name="stdoutPath">The standard output log.</param>
    /// <param name="stderrPath">The standard error log.</param>
    /// <returns>True when a known phrase appears in either tail.</returns>
    private static bool LooksLikeQuotaOrAuthFailure(string stdoutPath, string stderrPath) =>
        ReadsAsQuotaOrAuthFailure(ReadTail(stdoutPath)) || ReadsAsQuotaOrAuthFailure(ReadTail(stderrPath));

    /// <summary>True when <paramref name="text"/> holds one of <see cref="QuotaOrAuthMarkers"/>, ignoring case.</summary>
    /// <param name="text">The log tail to read; empty text never matches.</param>
    /// <returns>True when a marker appears.</returns>
    internal static bool ReadsAsQuotaOrAuthFailure(string text)
    {
        var lowered = text.ToLowerInvariant();
        return QuotaOrAuthMarkers.Any(marker => HoldsMarker(lowered, marker));
    }

    /// <summary>
    ///     True when <paramref name="lowered"/> holds <paramref name="marker"/>. A numeric status code counts only as a
    ///     whole number, so <c>CS0429</c> names no <c>429</c>.
    /// </summary>
    /// <param name="lowered">The lowercased log tail.</param>
    /// <param name="marker">The lowercase marker to find.</param>
    /// <returns>True when the marker appears.</returns>
    private static bool HoldsMarker(string lowered, string marker)
    {
        if (!char.IsAsciiDigit(marker[0]) && !char.IsAsciiDigit(marker[^1]))
            return lowered.Contains(marker, StringComparison.Ordinal);
        for (var index = lowered.IndexOf(marker, StringComparison.Ordinal); index >= 0; index = lowered.IndexOf(marker, index + marker.Length, StringComparison.Ordinal))
        {
            var startsToken = index == 0 || !char.IsAsciiLetterOrDigit(lowered[index - 1]);
            var endsToken = index + marker.Length == lowered.Length || !char.IsAsciiLetterOrDigit(lowered[index + marker.Length]);
            if (startsToken && endsToken)
                return true;
        }

        return false;
    }

    /// <summary>Reads the last <see cref="TailBytes"/> of a log, lowercased, or the empty string when it cannot be read.</summary>
    /// <param name="path">The log file path.</param>
    /// <returns>The tail text.</returns>
    private static string ReadTail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = (int)Math.Min(stream.Length, TailBytes);
            if (length == 0)
                return "";
            stream.Seek(-length, SeekOrigin.End);
            var buffer = new byte[length];
            stream.ReadExactly(buffer);
            return Encoding.UTF8.GetString(buffer).ToLowerInvariant();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "";
        }
    }
}
