using System.Diagnostics;
using System.Text;
namespace Fuse.Dotnet.Processes;

/// <summary>Runs child processes with argument lists (never a shell string) and kills the whole tree on cancellation.</summary>
internal sealed class ProcessRunner : IProcessRunner
{
    private ProcessRunner()
    {
    }

    /// <summary>The runner that starts real processes, for a type that takes an <see cref="IProcessRunner"/>.</summary>
    public static IProcessRunner Default { get; } = new ProcessRunner();

    /// <summary>The variables MSBuild Locator sets to point a process at one SDK's MSBuild.</summary>
    internal static readonly string[] MsBuildLocatorVariables = ["MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath"];

    /// <summary>Node.js environment variables scrubbed when <see cref="ProcessLaunchOptions.ScrubNodeVariables"/> is set.</summary>
    internal static readonly string[] NodeScrubVariables = ["NODE_OPTIONS", "NODE_PATH"];

    /// <summary>Default cap on captured child stdout and stderr, in UTF-8 bytes: 16 MB.</summary>
    internal const int DefaultMaxCapturedOutputBytes = 16 * 1024 * 1024;

    /// <summary>Truncation marker appended once when child output exceeds the capture limit.</summary>
    internal const string TruncationMarker = "[output truncated after capture limit]";

    /// <summary>How long a run waits for a process tree it killed on inactivity to exit before answering without it.</summary>
    private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(10);

    /// <inheritdoc/>
    Task<ProcessResult> IProcessRunner.RunAsync(string fileName, IEnumerable<string> arguments, string workingDirectory, TimeSpan? inactivityTimeout, CancellationToken cancellationToken) =>
        RunAsync(fileName, arguments, workingDirectory, cancellationToken, inactivityTimeout);

    /// <summary>Runs a process to completion and captures its output.</summary>
    /// <param name="arguments">Arguments, passed without shell interpretation.</param>
    /// <param name="cancellationToken">Kills the process tree when cancelled.</param>
    /// <param name="inactivityTimeout">
    ///     How long the process may write no output before its tree is killed and the result reads timed out, or null
    ///     to wait without a timeout. Every output line renews it.
    /// </param>
    public static Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        TimeSpan? inactivityTimeout = null) =>
        RunAsync(fileName, arguments, workingDirectory, inactivityTimeout, launchOptions: null, cancellationToken);

    /// <summary>Runs a process to completion with optional environment overrides and OS containment hooks, capturing its output.</summary>
    /// <param name="arguments">Arguments, passed without shell interpretation.</param>
    /// <param name="inactivityTimeout">
    ///     How long the process may write no output before its tree is killed and the result reads timed out, or null
    ///     to wait without a timeout. Every output line renews it.
    /// </param>
    /// <param name="launchOptions">Optional environment overrides, command wrapper, and containment attachment hooks.</param>
    /// <param name="cancellationToken">Kills the process tree when cancelled.</param>
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan? inactivityTimeout,
        ProcessLaunchOptions? launchOptions,
        CancellationToken cancellationToken)
    {
        var effectiveFile = fileName;
        IReadOnlyList<string> effectiveArgs = arguments as IReadOnlyList<string> ?? [.. arguments];
        if (launchOptions?.WrapCommand is { } wrap)
            (effectiveFile, effectiveArgs) = wrap(effectiveFile, effectiveArgs);

        var psi = new ProcessStartInfo(effectiveFile)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in effectiveArgs)
            psi.ArgumentList.Add(argument);
        // English output, so BuildOutputParser and TrxReader can parse it, and no telemetry notice or logo in the
        // captured output.
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        // MSBuild Locator points these at the SDK the engine loaded. A child dotnet must resolve its own SDK from the
        // global.json of the directory it runs in, which can name another SDK, for example in another worktree.
        foreach (var variable in MsBuildLocatorVariables)
            psi.Environment.Remove(variable);
        if (launchOptions?.EnvironmentOverrides is { } overrides)
        {
            foreach (var (key, value) in overrides)
                psi.Environment[key] = value;
        }
        if (launchOptions?.ScrubNodeVariables == true)
            ScrubVariables(psi.Environment, NodeScrubVariables);

        var maxBytes = launchOptions?.MaxCapturedOutputBytes is > 0
            ? launchOptions.MaxCapturedOutputBytes.Value
            : DefaultMaxCapturedOutputBytes;
        var capture = new OutputCapture(maxBytes);
        // When the last output line arrived, in Environment.TickCount64 milliseconds; every line renews the timeout.
        var lastOutput = Environment.TickCount64;
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => Append(capture, e.Data, ref lastOutput);
        process.ErrorDataReceived += (_, e) => Append(capture, e.Data, ref lastOutput);
        IDisposable? containment = null;
        try
        {
            if (!process.Start())
                return new ProcessResult(-1, $"could not start {effectiveFile}");
            containment = launchOptions?.AttachContainment?.Invoke(process);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            containment?.Dispose();
            return new ProcessResult(-1, $"could not start {effectiveFile}: {e.Message}");
        }

        try
        {
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var timedOut = false;
            while (true)
            {
                if (inactivityTimeout is null)
                {
                    try
                    {
                        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        KillProcessTree(process);
                        throw;
                    }

                    break;
                }

                var remaining = inactivityTimeout.Value - TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref lastOutput));
                if (remaining <= TimeSpan.Zero)
                {
                    // The process may have exited between its last line and now; only one that is still running is
                    // killed and reported as timed out.
                    if (process.HasExited)
                        break;
                    KillProcessTree(process);
                    timedOut = true;
                    break;
                }

                using var slice = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                slice.CancelAfter(remaining);
                try
                {
                    await process.WaitForExitAsync(slice.Token).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        KillProcessTree(process);
                        throw;
                    }
                    // The slice fired; output may have arrived since, so the loop recomputes instead of killing.
                }
            }

            if (timedOut)
            {
                try
                {
                    using var grace = new CancellationTokenSource(KillGrace);
                    await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The tree is killed; a process that still lingers is answered without its exit code.
                }
            }

            // WaitForExitAsync returns after the output streams reach end of file, so the buffer is complete.
            return new ProcessResult(process.HasExited ? process.ExitCode : -1, capture.Snapshot()) { TimedOut = timedOut };
        }
        finally
        {
            containment?.Dispose();
        }
    }

    /// <summary>
    ///     Kills <paramref name="process"/> with its tree, best effort. A process that already exited needs nothing; a
    ///     tree kill the platform does not cover falls back to the process alone; a kill the operating system refuses
    ///     is left as it is. It never throws.
    /// </summary>
    internal static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (NotSupportedException)
        {
            try
            {
                process.Kill();
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already exited, or killing is refused; the caller answers without it.
        }
    }

    private static void ScrubVariables(IDictionary<string, string?> environment, string[] names)
    {
        var keys = environment.Keys.ToList();
        foreach (var key in keys)
        {
            foreach (var name in names)
            {
                if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    environment.Remove(key);
                    break;
                }
            }
        }
    }

    private static void Append(OutputCapture capture, string? line, ref long lastOutput)
    {
        if (line is null)
            return;
        Volatile.Write(ref lastOutput, Environment.TickCount64);
        capture.AppendLine(line);
    }

    private sealed class OutputCapture(int maxBytes)
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _buffer = new();
        private int _bytes;
        private bool _truncated;

        public void AppendLine(string line)
        {
            lock (_gate)
            {
                if (_truncated)
                    return;
                var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
                if (_bytes + lineBytes > maxBytes)
                {
                    var remaining = maxBytes - _bytes;
                    if (remaining > 0 && line.Length > 0)
                    {
                        var take = PrefixLengthWithinBytes(line, remaining);
                        if (take > 0)
                            _buffer.Append(line, 0, take).Append('\n');
                    }

                    _buffer.Append(TruncationMarker).Append('\n');
                    _bytes = maxBytes;
                    _truncated = true;
                    return;
                }

                _buffer.Append(line).Append('\n');
                _bytes += lineBytes;
            }
        }

        public string Snapshot()
        {
            lock (_gate)
                return _buffer.ToString();
        }

        private static int PrefixLengthWithinBytes(string text, int maxByteCount)
        {
            var bytes = 0;
            var i = 0;
            while (i < text.Length)
            {
                var step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                var charBytes = Encoding.UTF8.GetByteCount(text.AsSpan(i, step));
                if (bytes + charBytes > maxByteCount)
                    break;
                bytes += charBytes;
                i += step;
            }

            return i;
        }
    }
}
