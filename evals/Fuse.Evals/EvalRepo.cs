using System.Diagnostics;
using System.Text.RegularExpressions;
using Fuse.Dotnet.Build;
using Fuse.Dotnet.Processes;
using Fuse.Paths;
namespace Fuse.Evals;

/// <summary>A git repository under evaluation: how to build it, how to run fuse in it, and how to put it back to HEAD.</summary>
internal sealed partial class EvalRepo
{
    public EvalRepo(string root, string fuse, string buildTarget)
    {
        Root = Path.GetFullPath(root);
        Fuse = fuse;
        BuildTarget = buildTarget;
    }

    public string Root { get; }

    /// <summary>Path of the fuse executable under test (the product entry point).</summary>
    public string Fuse { get; }

    /// <summary>Solution or project the truth build compiles.</summary>
    public string BuildTarget { get; }

    public string Name => Path.GetFileName(Root);

    public async Task<ProcessResult> GitAsync(params string[] args) =>
        await ProcessRunner.RunAsync("git", ["-c", "core.quotepath=off", .. args], Root, CancellationToken.None);

    /// <summary>Discards every working-tree change, including new untracked files, keeping ignored build output.</summary>
    public async Task ResetAsync()
    {
        await GitAsync("checkout", "--", ".");
        await GitAsync("clean", "-fdq");
    }

    public async Task<bool> IsCleanAsync() => (await GitAsync("status", "--porcelain")).Output.Trim().Length == 0;

    /// <summary>The commit the repository is measured at, so a result file names the tree behind its numbers.</summary>
    public async Task<string> HeadAsync()
    {
        var result = await GitAsync("rev-parse", "HEAD");
        return result.ExitCode == 0 ? result.Output.Trim() : "";
    }

    /// <summary>
    ///     The build under test, in the form the engine compares (<c>version/module id</c>), so two result files from two
    ///     builds of one version can be told apart. Falls back to the printed version when the assembly cannot be read.
    /// </summary>
    public async Task<string> VersionAsync()
    {
        var version = (await FuseAsync("--version")).Result.Output.Trim();
        var assembly = Path.ChangeExtension(Fuse, ".dll");
        try
        {
            using var stream = File.OpenRead(assembly);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            return $"{version}/{metadata.GetGuid(metadata.GetModuleDefinition().Mvid):N}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return version;
        }
    }

    /// <summary>
    ///     The engine log this repository's engine writes, read as lines with the leading timestamp stripped, so a caller
    ///     can match them against the formats in <see cref="Fuse.Telemetry.PhaseLine"/>. The engine also writes between
    ///     requests (a background load, the memory it returns once idle), so the file is opened to share it with that
    ///     writer, and a last line without its line break, which the writer has not finished, is left out.
    /// </summary>
    public IReadOnlyList<string> EngineLogLines()
    {
        var path = Path.Combine(StateDirectory, "engine.log");
        if (!File.Exists(path))
            return [];

        string text;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
            text = reader.ReadToEnd();
        var complete = text.EndsWith('\n') ? text : text[..(text.LastIndexOf('\n') + 1)];
        return [.. complete.Split('\n').Select(line => Timestamp().Replace(line.TrimEnd('\r'), "", 1).Trim()).Where(line => line.Length > 0)];
    }

    /// <summary>Where this repository's engine keeps its state, which is where its log is.</summary>
    public string StateDirectory => RepoRoot.Find(Root)?.StateDirectory ?? throw new InvalidOperationException($"{Root} is not in a git repository");

    /// <summary>
    ///     Runs <c>dotnet build</c> on the truth target and returns its error lines (relative paths, canonical form).
    ///     A warm engine must not hold a file this build writes; if the build fails to copy one (MSB3021, MSB3027), that is
    ///     a product defect a user would hit, so the suite stops and says so rather than measuring a broken truth build.
    /// </summary>
    public async Task<(List<string> Errors, int ExitCode, double Seconds)> BuildAsync()
    {
        var (errors, exitCode, seconds) = await BuildOnceAsync();
        ThrowIfLocked(errors, "the truth build");
        return (errors, exitCode, seconds);
    }

    /// <summary>Stops the suite when <paramref name="errors"/> show a build could not replace a file something held open.</summary>
    internal static void ThrowIfLocked(IEnumerable<string> errors, string what)
    {
        var locked = errors.FirstOrDefault(e => e.Contains("MSB3021", StringComparison.Ordinal) || e.Contains("MSB3027", StringComparison.Ordinal));
        if (locked is not null)
            throw new InvalidOperationException($"{what} could not replace a file that another process holds open, which is a defect to fix, not a result: {locked}");
    }

    private async Task<(List<string> Errors, int ExitCode, double Seconds)> BuildOnceAsync()
    {
        var watch = Stopwatch.StartNew();
        List<string> args = ["build", BuildTarget, "--no-restore", "-nologo", "-tl:off", "-v:q", "-clp:ErrorsOnly;NoSummary"];
        if (Environment.GetEnvironmentVariable("FUSE_EVAL_MSBUILD_MT") == "1")
            args.Add("-mt");
        var result = await ProcessRunner.RunAsync(
            "dotnet",
            args,
            Root,
            CancellationToken.None);
        return (BuildOutputParser.Errors(result.Output, Root), result.ExitCode, watch.Elapsed.TotalSeconds);
    }

    /// <summary>The .NET SDK version <c>dotnet</c> resolves inside <see cref="Root"/>.</summary>
    public async Task<string> SdkVersionAsync()
    {
        var result = await ProcessRunner.RunAsync("dotnet", ["--version"], Root, CancellationToken.None);
        return result.ExitCode == 0 ? result.Output.Trim() : "";
    }

    /// <summary>Runs <c>fuse</c> with arguments in the repository and returns its output and wall time.</summary>
    public async Task<(ProcessResult Result, double Milliseconds)> FuseAsync(params string[] args)
    {
        var watch = Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(Fuse, args, Root, CancellationToken.None);
        return (result, watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>Runs fuse with arguments and returns its output and wall time.</summary>
    public async Task<FuseRun> FuseTimedAsync(params string[] args)
    {
        var (result, milliseconds) = await FuseAsync(args);
        return new FuseRun(result, milliseconds);
    }

    /// <summary>Runs fuse in <paramref name="workingDirectory"/> (such as a secondary worktree) and returns its output and wall time.</summary>
    public async Task<FuseRun> FuseInAsync(string workingDirectory, params string[] args)
    {
        var watch = Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(Fuse, args, workingDirectory, CancellationToken.None);
        return new FuseRun(result, watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>Runs fuse in <paramref name="workingDirectory"/> with <paramref name="stdin"/> piped on standard input.</summary>
    public async Task<FuseRun> FuseStdinAsync(string workingDirectory, string stdin, params string[] args)
    {
        var watch = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(Fuse)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var argument in args)
            psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        return new FuseRun(new ProcessResult(process.ExitCode, await output + await error), watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>Reads the running engine PID and working set bytes from <c>fuse status --json</c> in <paramref name="workingDirectory"/>, or null when stopped.</summary>
    public async Task<(int Pid, long WorkingSetBytes, long PeakWorkingSetBytes)?> StatusEngineAsync(string? workingDirectory = null)
    {
        var run = await FuseInAsync(workingDirectory ?? Root, "status", "--json");
        if (run.ExitCode != 0)
            return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(run.Output.Trim());
            var root = document.RootElement;
            if (!root.TryGetProperty("pid", out var pidElement) || pidElement.ValueKind != System.Text.Json.JsonValueKind.Number)
                return null;
            var pid = pidElement.GetInt32();
            long ws = 0;
            if (root.TryGetProperty("memoryWorkingSetBytes", out var wsElement) && wsElement.ValueKind == System.Text.Json.JsonValueKind.Number)
                ws = wsElement.GetInt64();
            else
            {
                try
                {
                    ws = Process.GetProcessById(pid).WorkingSet64;
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }

            return (pid, ws, PeakOf(pid, ws));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Runs <c>fuse hook &lt;harness&gt; &lt;event&gt;</c> with <paramref name="payload"/> on standard input, the way a
    ///     harness runs a hook, and returns its exit code and its standard output and error together.
    /// </summary>
    public async Task<ProcessResult> FuseHookAsync(string harness, string hookEvent, string payload)
    {
        var psi = new ProcessStartInfo(Fuse)
        {
            WorkingDirectory = Root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var argument in new[] { "hook", harness, hookEvent })
            psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(payload);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await output + await error);
    }

    /// <summary>Stops every Fuse engine serving this repository so the next call starts cold.</summary>
    public async Task KillEngineAsync()
    {
        foreach (var process in await EngineProcessesAsync())
        {
            try
            {
                Process.GetProcessById(process.Pid).Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }

        await Task.Delay(500);
    }

    /// <summary>
    ///     The Fuse engine processes whose command line names this repository, with their working set and the largest
    ///     working set each has had since it started, in bytes.
    /// </summary>
    public async Task<List<(int Pid, long WorkingSet, long PeakWorkingSet)>> EngineProcessesAsync()
    {
        var result = new List<(int, long, long)>();
        if (OperatingSystem.IsWindows())
        {
            var query = await ProcessRunner.RunAsync(
                "powershell",
                // The engine is fuse.exe when a managed client starts it through its apphost, and dotnet.exe running
                // fuse.dll when the native client or the dotnet host starts it.
                ["-NoProfile", "-Command", "Get-CimInstance Win32_Process -Filter \"Name='fuse.exe' OR Name='dotnet.exe'\" | ForEach-Object { \"$($_.ProcessId)`t$($_.WorkingSetSize)`t$($_.CommandLine)\" }"],
                Root,
                CancellationToken.None);
            foreach (var line in query.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length == 3 && parts[2].Contains(" engine ", StringComparison.Ordinal) && parts[2].Contains(Root, StringComparison.OrdinalIgnoreCase)
                    && parts[2].Contains("fuse", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(parts[0], out var pid) && long.TryParse(parts[1], out var ws))
                    result.Add((pid, ws, PeakOf(pid, ws)));
            }
        }
        else
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid))
                    continue;
                try
                {
                    var cmd = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ');
                    if (cmd.Contains(" engine ", StringComparison.Ordinal) && cmd.Contains(Root, StringComparison.Ordinal))
                    {
                        var ws = Process.GetProcessById(pid).WorkingSet64;
                        result.Add((pid, ws, PeakOf(pid, ws)));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                }
            }
        }

        return result;
    }

    /// <summary>The largest working set <paramref name="pid"/> has had, or <paramref name="workingSet"/> when it cannot be read.</summary>
    private static long PeakOf(int pid, long workingSet)
    {
        try
        {
            return Math.Max(Process.GetProcessById(pid).PeakWorkingSet64, workingSet);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return workingSet;
        }
    }

    /// <summary>Error lines from fuse check output (canonical form).</summary>
    public static List<string> ParseFuseErrors(string output) =>
        [.. output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => FuseError().IsMatch(l))];

    /// <summary>The count in the "fuse: N error(s) introduced" summary line, or 0 when there is none.</summary>
    public static int ParseFuseCount(string output)
    {
        var match = FuseCount().Match(output);
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>Whether a stop-hook answer blocks, and the reason it gives, read from its JSON; an answer that is not JSON never blocks.</summary>
    public static (bool Blocked, string Reason) ParseStopBlock(string output)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(output.Trim());
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return (false, "");
            var root = document.RootElement;
            var blocked = root.TryGetProperty("decision", out var decision) && decision.GetString() == "block";
            var reason = root.TryGetProperty("reason", out var reasonProperty) && reasonProperty.ValueKind == System.Text.Json.JsonValueKind.String
                ? reasonProperty.GetString() ?? ""
                : "";
            return (blocked, reason);
        }
        catch (System.Text.Json.JsonException)
        {
            return (false, "");
        }
    }

    [GeneratedRegex(@"^[^\r\n]+\(\d+,\d+\): error [A-Za-z0-9_/@-]+: .*$")]
    private static partial Regex FuseError();
    [GeneratedRegex(@"fuse: (\d+) error\(s\) introduced")]
    private static partial Regex FuseCount();

    // The engine prefixes every line with "yyyy-MM-dd HH:mm:ss.fff ", two fields separated by a space.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d+ ")]
    private static partial Regex Timestamp();
}

/// <summary>One run of the fuse executable: what it printed, how long the client waited, and its exit code.</summary>
internal sealed record FuseRun(ProcessResult Result, double Milliseconds)
{
    public int ExitCode => Result.ExitCode;

    public string Output => Result.Output;
}
