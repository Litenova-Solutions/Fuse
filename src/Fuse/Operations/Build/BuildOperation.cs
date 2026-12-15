using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Fuse.Client;
using Fuse.Dotnet.Build;
using Fuse.Dotnet.Processes;
using Fuse.Failures;
using Fuse.Operations.Build.Admission;
using Fuse.Operations.Session;
using Fuse.Operations.Test;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Telemetry;
using Fuse.Repo.Tracking;
namespace Fuse.Operations.Build;

/// <summary>
///     Runs the real <c>dotnet build</c> and prints its errors, or the end of its output when no error line parses. Under
///     an error for a command that exited with a code other than 0, it prints the last lines the command printed, and a
///     build of 10 seconds or more says where its time went; both come from the file log it adds (<see cref="BuildLog"/>).
/// </summary>
internal static partial class BuildOperation
{
    private const int MaxShown = 20;

    /// <summary>At most this many warnings <c>--warnings</c> lists; the rest are only in the results file.</summary>
    internal const int MaxWarningsShown = 20;

    /// <summary>A build that takes at least this long says where its time went.</summary>
    internal const double TimesFromSeconds = 10;

    /// <summary>OS memory load fraction past which a build or test run sheds memory first and shuts down idle MSBuild servers after.</summary>
    private const double HighMemoryLoadRatio = 0.80;

    internal static readonly string[] QuietArguments = ["-nologo", "-tl:off", "-v:q", "-clp:ErrorsOnly;NoSummary"];

    /// <summary>The line printed above the answer when a source file moved during the build and it ran again.</summary>
    internal const string RanAgainLine = "fuse: a source file moved while the build ran, so it ran again";

    /// <summary>The line printed above the answer when a build output was missing and the build ran again without incremental state.</summary>
    internal const string RebuiltLine = "fuse: a build output was missing, so the build ran again without incremental state";

    /// <summary>At most this many lock files the refresh line names; the rest are only counted.</summary>
    internal const int MaxLockFilesShown = 10;

    /// <summary>The mode in a build verification report when the engine verified the build with warm Roslyn emit and no MSBuild ran.</summary>
    internal const string ModeRoslynVirtual = "roslyn-virtual";

    /// <summary>The mode in a build verification report when the engine coalesced concurrent builds into one real MSBuild invocation.</summary>
    internal const string ModeCoalescedMsBuild = "coalesced-msbuild";

    /// <summary>The stamp at the end of the summary when the engine verified the build without MSBuild.</summary>
    internal const string RoslynVirtualStamp = " (via Roslyn without MSBuild)";

    /// <summary>How long a build verification query waits for the engine, retries included; a coalesced build can take as long as a local one.</summary>
    internal static readonly TimeSpan VerifyBuildTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Sends one <see cref="EngineRequest.VerifyBuild"/> to the repository's engine; a test replaces it to answer without an engine.</summary>
    internal static Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> VerifyBuildTransport { get; set; } =
        (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken, BusyNotice.For());

    public static Task<OperationResult> RunAsync(RepoRoot? root, string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        RunAsync(root, workingDirectory, arguments, BuildOptions.Default, cancellationToken);

    /// <param name="options">How many errors to print, in what form, and whether the warnings are listed.</param>
    /// <param name="includeTreeStamp">True to stamp the summary and the results file with the tree the build ended on, for <c>fuse build</c>; the MCP answer and the test build stay unstamped.</param>
    /// <param name="parallelArtifacts">True to isolate MSBuild output under the state directory via <c>--artifacts-path</c>.</param>
    public static async Task<OperationResult> RunAsync(RepoRoot? root, string workingDirectory, IReadOnlyList<string> arguments, BuildOptions options, CancellationToken cancellationToken, bool includeTreeStamp = false, bool parallelArtifacts = false)
    {
        var (filteredArgs, hasParallelFlag) = StripParallelArtifactsFlag(arguments);
        parallelArtifacts |= hasParallelFlag;
        // <c>--msbuild</c> normally arrives on the options from <see cref="BuildArguments.ToOptions"/>; a caller that
        // hands the raw tokens to this method gets the same reading, and the token never reaches dotnet build.
        var (buildArgs, hasMsBuildFlag) = StripMsBuildFlag(filteredArgs);
        var verifyOptions = options with { ForceMsBuild = options.ForceMsBuild || hasMsBuildFlag };

        // The arguments are the user's, unchanged, so an implicit restore still happens: an agent that has just added a
        // package reference and then builds needs it. Fuse adds the lock and leaves the command as it is.
        if (root is null)
        {
            using var unownedAdmission = await BuildAdmissionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
            if (unownedAdmission.RefusalResult is { } unownedRefusal)
                return unownedRefusal;
            if (unownedAdmission.Reason is { } unownedReason)
                Console.Error.WriteLine($"fuse: running without a machine-wide build admission slot: {unownedReason}");
            return await BuildAsync(workingDirectory, workingDirectory, Path.GetTempPath(), buildArgs, options, null, includeTreeStamp: false, buildArgs, cancellationToken, BuildAdmissionGate.ContainedLaunchOptions(unownedAdmission.Budget)).ConfigureAwait(false);
        }

        // A worker build the hook rewrote, or an isolated parallel build, over named projects with no custom MSBuild
        // switches asks the engine to verify it first. An answer it can print returns here, before any local lock or
        // admission slot; every other answer falls through to the local build below, keeping any fallback report so
        // an isolated leaf build can seed unchanged upstream outputs.
        var (verified, verifyReport) = await QueryVerifyBuildAsync(root, workingDirectory, buildArgs, verifyOptions, parallelArtifacts, includeTreeStamp, cancellationToken).ConfigureAwait(false);
        if (verified is not null)
            return verified;

        // Every build, isolated or not, takes the per-repository lock (or an isolated artifact slot) before a
        // machine-wide admission slot so queued builds in one repository never hold admission slots idle while
        // waiting on another build in the same repository; a refusal answers instead of building. An isolated build
        // also runs under the slot's node count, no-node-reuse, and disabled build servers; an ordinary build keeps
        // its build servers and runs only contained, with the slot's heap and memory bounds.
        using var buildLock = parallelArtifacts
            ? BuildLock.AcquireForProjectsForClient(root, [], parallelArtifacts: true)
            : BuildLock.AcquireForClient(root);
        using var admission = await BuildAdmissionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        if (admission.RefusalResult is { } refusal)
            return refusal;
        if (admission.Reason is { } admissionReason)
            Console.Error.WriteLine($"fuse: running without a machine-wide build admission slot: {admissionReason}");
        var effectiveArgs = WithArtifactsPath(buildArgs, buildLock.ArtifactsPath);
        if (buildLock.ArtifactsPath is not null)
        {
            var leafTargets = CsprojTargets(buildArgs, workingDirectory);
            if (leafTargets.Count == 1)
            {
                var upstream = ArtifactSeeder.DiscoverUpstreamProjects(leafTargets[0], buildLock.ArtifactsPath, effectiveArgs);
                var seed = ArtifactSeeder.TrySeedForVerifyReport(buildLock.ArtifactsPath, leafTargets, effectiveArgs, verifyReport, upstream);
                effectiveArgs = seed.Arguments;
            }
        }

        if (buildLock.ArtifactsPath is not null)
            effectiveArgs = BuildAdmissionGate.ApplyNodeArguments(effectiveArgs, admission.Budget);
        var launchOptions = buildLock.ArtifactsPath is not null
            ? BuildAdmissionGate.LaunchOptions(admission.Budget)
            : BuildAdmissionGate.ContainedLaunchOptions(admission.Budget);
        return await BuildAsync(workingDirectory, root.Path, root.StateDirectory, effectiveArgs, options, root, includeTreeStamp, buildArgs, cancellationToken, launchOptions).ConfigureAwait(false);
    }

    /// <summary>
    ///     Builds the projects owning the files changed since HEAD and their dependents, using one ephemeral MSBuild
    ///     traversal build when multiple projects are affected, under a DAG-aware closure lock. When nothing changed it
    ///     builds nothing; when the selection cannot be trusted it builds the whole solution instead.
    /// </summary>
    /// <param name="root">The repository to build the changed projects of.</param>
    /// <param name="workingDirectory">Where <c>dotnet build</c> runs.</param>
    /// <param name="arguments">The arguments for each <c>dotnet build</c>, unchanged.</param>
    /// <param name="options">How many errors to print, in what form, and whether the warnings are listed.</param>
    /// <param name="cancellationToken">Cancels the plan and the builds.</param>
    /// <param name="parallelArtifacts">True to isolate MSBuild output under the state directory via <c>--artifacts-path</c>.</param>
    public static Task<OperationResult> RunChangedAsync(RepoRoot root, string workingDirectory, IReadOnlyList<string> arguments, BuildOptions options, CancellationToken cancellationToken, bool parallelArtifacts = false) =>
        ChangedBuildRunner.RunChangedAsync(root, workingDirectory, arguments, options, cancellationToken, parallelArtifacts);

    /// <summary>
    ///     Builds multiple <paramref name="projects"/> in a single MSBuild invocation via an ephemeral traversal project
    ///     written under <paramref name="logDirectory"/> (never inside the repository).
    /// </summary>
    internal static async Task<(ProcessResult Result, string Log, double Seconds, string? RerunLine)> RunTraversalBuildAsync(
        RepoRoot root,
        IReadOnlyList<string> projects,
        IReadOnlyList<string> buildArguments,
        string workingDirectory,
        string logDirectory,
        bool continueOnError,
        CancellationToken cancellationToken,
        ProcessLaunchOptions? launchOptions = null)
    {
        Directory.CreateDirectory(logDirectory);
        var traversalPath = Path.Combine(logDirectory, $"traversal-{Guid.NewGuid():N}.proj");
        try
        {
            await File.WriteAllTextAsync(traversalPath, BuildTraversalProjectXml(projects, continueOnError), cancellationToken).ConfigureAwait(false);
            return await RunOneAsync(["build", traversalPath, .. buildArguments], workingDirectory, logDirectory, cancellationToken, launchOptions).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(traversalPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Creates an SDK-free inline MSBuild traversal project referencing <paramref name="projects"/>.</summary>
    internal static string BuildTraversalProjectXml(IReadOnlyList<string> projects, bool continueOnError = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");
        sb.AppendLine("  <ItemGroup>");
        foreach (var project in projects)
            sb.Append("    <ProjectReference Include=\"").Append(SecurityElement.Escape(project)).AppendLine("\" />");
        sb.AppendLine("  </ItemGroup>");
        var cont = continueOnError ? " ContinueOnError=\"ErrorAndContinue\"" : "";
        sb.AppendLine("  <Target Name=\"Build\">");
        sb.Append("    <MSBuild Projects=\"@(ProjectReference)\" BuildInParallel=\"true\" Targets=\"Build\"").Append(cont).AppendLine(" />");
        sb.AppendLine("  </Target>");
        sb.AppendLine("  <Target Name=\"Rebuild\">");
        sb.Append("    <MSBuild Projects=\"@(ProjectReference)\" BuildInParallel=\"true\" Targets=\"Rebuild\"").Append(cont).AppendLine(" />");
        sb.AppendLine("  </Target>");
        sb.AppendLine("  <Target Name=\"Clean\">");
        sb.Append("    <MSBuild Projects=\"@(ProjectReference)\" BuildInParallel=\"true\" Targets=\"Clean\"").Append(cont).AppendLine(" />");
        sb.AppendLine("  </Target>");
        sb.AppendLine("  <Target Name=\"Restore\">");
        sb.Append("    <MSBuild Projects=\"@(ProjectReference)\" BuildInParallel=\"true\" Targets=\"Restore\"").Append(cont).AppendLine(" />");
        sb.AppendLine("  </Target>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>True when the active .NET SDK in <paramref name="workingDirectory"/> is major version 11 or higher.</summary>
    internal static async Task<bool> IsNet11OrLaterAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var capabilities = await SdkCapabilities.DetectAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        return capabilities.SupportsMultithreadedBuild;
    }

    /// <summary>
    ///     True when live OS memory is tight: load is at or past <see cref="HighMemoryLoadRatio"/>, free memory is
    ///     under the reserve no build may consume, or tasks already stall on memory. Read from the operating system,
    ///     so a short-lived client process never trusts an uninitialized GC snapshot.
    /// </summary>
    internal static bool MemoryTight() => MemoryTight(OsMemoryReader.Read(), OsMemoryReader.ReadPressure());

    /// <summary>True when <paramref name="mem"/>'s load ratio is at or past <see cref="HighMemoryLoadRatio"/>, its available memory is under the reserve for its total, or <paramref name="pressure"/> shows elevated stalls.</summary>
    /// <param name="mem">An OS memory snapshot.</param>
    /// <param name="pressure">Kernel memory pressure.</param>
    internal static bool MemoryTight(OsMemorySnapshot mem, OsMemoryPressure pressure) =>
        mem.LoadRatio >= HighMemoryLoadRatio
        || mem.AvailableBytes < OsMemoryReader.ComputeReserveBytes(mem.TotalBytes)
        || pressure.SomeAvg10 >= 15.0
        || pressure.FullAvg10 >= 5.0;

    /// <summary>True when <paramref name="memoryLoadBytes"/> of <paramref name="totalAvailableMemoryBytes"/> is past <see cref="HighMemoryLoadRatio"/>.</summary>
    internal static bool MemoryTight(long memoryLoadBytes, long totalAvailableMemoryBytes) =>
        totalAvailableMemoryBytes > 0 && memoryLoadBytes >= (long)(totalAvailableMemoryBytes * HighMemoryLoadRatio);

    /// <summary>
    ///     Asks the engine to yield memory when it is tight, so a build or test run has room. Skipped otherwise: a
    ///     yield drops views the engine reloads while the build runs, which costs more than it frees.
    /// </summary>
    internal static async Task YieldMemoryIfTightAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        if (!MemoryTight())
            return;
        await EngineClient.TryYieldMemoryAsync(root, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Shuts down both idle build servers, MSBuild and the VBCSCompiler, when <see cref="MemoryTight()"/>
    ///     reports tight memory: either server holding gigabytes of warm compilation state is exactly the memory
    ///     a tight machine cannot spare, and shutting down only one leaves the other holding it.
    /// </summary>
    internal static async Task ShutdownBuildServerIfMemoryTightAsync(string workingDirectory)
    {
        if (!MemoryTight())
            return;
        foreach (var server in new[] { "--msbuild", "--vbcscompiler" })
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await ProcessRunner.RunAsync("dotnet", ["build-server", "shutdown", server], workingDirectory, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException)
            {
            }
        }
    }

    internal static (IReadOnlyList<string> Filtered, bool ParallelArtifacts) StripParallelArtifactsFlag(IReadOnlyList<string> arguments)
    {
        var parallel = false;
        var filtered = new List<string>(arguments.Count);
        foreach (var arg in arguments)
        {
            if (arg == "--parallel-artifacts")
                parallel = true;
            else
                filtered.Add(arg);
        }

        return (filtered, parallel);
    }

    internal static IReadOnlyList<string> WithArtifactsPath(IReadOnlyList<string> arguments, string? artifactsPath)
    {
        if (artifactsPath is null || arguments.Any(a => a == "--artifacts-path" || a.StartsWith("--artifacts-path=", StringComparison.Ordinal)))
            return arguments;
        return [.. arguments, "--artifacts-path", artifactsPath];
    }

    /// <summary><paramref name="arguments"/> without any <c>--msbuild</c> token, which is Fuse's own and never reaches <c>dotnet build</c>, and whether one was named.</summary>
    internal static (IReadOnlyList<string> Filtered, bool ForceMsBuild) StripMsBuildFlag(IReadOnlyList<string> arguments)
    {
        var forced = false;
        var filtered = new List<string>(arguments.Count);
        foreach (var arg in arguments)
        {
            if (arg == "--msbuild")
                forced = true;
            else
                filtered.Add(arg);
        }

        return (filtered, forced);
    }

    /// <summary>
    ///     The <c>.csproj</c> files <paramref name="arguments"/> names as targets, as absolute paths in first-named
    ///     order: every token that is not a switch, ends with <c>.csproj</c>, and comes before a <c>--</c> separator.
    ///     A switch value such as <c>-p:Out=App.csproj</c> is not a target because it starts with a dash.
    /// </summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, with Fuse's own flags already stripped.</param>
    /// <param name="workingDirectory">Where relative project paths resolve.</param>
    internal static IReadOnlyList<string> CsprojTargets(IReadOnlyList<string> arguments, string workingDirectory)
    {
        var targets = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in arguments)
        {
            if (token == "--")
                break;
            if (token.StartsWith('-') || !token.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                continue;
            string absolute;
            try
            {
                absolute = Path.GetFullPath(token, workingDirectory);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or PathTooLongException)
            {
                continue;
            }

            if (seen.Add(absolute))
                targets.Add(absolute);
        }

        return targets;
    }

    /// <summary>True when <paramref name="arguments"/> holds a switch that pins the build to a configuration, framework, target, property, or a non-incremental run, which warm Roslyn verification cannot honor.</summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, with Fuse's own flags already stripped.</param>
    internal static bool HasCustomMsBuildSwitch(IReadOnlyList<string> arguments) => arguments.Any(IsCustomMsBuildSwitch);

    /// <summary>
    ///     True when <paramref name="token"/> is one of those switches: <c>-p</c>, <c>-t</c>, <c>-c</c>, or <c>-f</c> in
    ///     single-dash form (alone, with a <c>:</c> value, or glued to its value as <c>-pProp=Val</c> and
    ///     <c>-tTarget</c>), with <c>-tl</c> the one exception because it only shapes terminal logger output, and
    ///     <c>--property</c>, <c>--target</c>, <c>--configuration</c>, <c>--framework</c>, or <c>--no-incremental</c> in
    ///     long form, with a value after <c>=</c> or <c>:</c> when it takes one. The logger-parameter switches
    ///     <c>-clp</c> and <c>-flp</c> are not custom: they only shape console output, which the compact answer replaces
    ///     anyway.
    /// </summary>
    private static bool IsCustomMsBuildSwitch(string token)
    {
        if (token.Length < 2 || token[0] != '-')
            return false;
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            var name = token[2..];
            var separator = name.IndexOfAny(['=', ':']);
            var bare = separator < 0 ? name : name[..separator];
            return bare.Equals("no-incremental", StringComparison.OrdinalIgnoreCase)
                || bare.Equals("configuration", StringComparison.OrdinalIgnoreCase)
                || bare.Equals("framework", StringComparison.OrdinalIgnoreCase)
                || bare.Equals("property", StringComparison.OrdinalIgnoreCase)
                || bare.Equals("target", StringComparison.OrdinalIgnoreCase);
        }

        if (token.StartsWith("-clp", StringComparison.OrdinalIgnoreCase) || token.StartsWith("-flp", StringComparison.OrdinalIgnoreCase))
            return false;
        var letter = char.ToLowerInvariant(token[1]);
        return letter switch
        {
            // -p stands alone before its value, carries it after a ':' (-p:Version=1), or glued (-pVersion=1);
            // -property is its single-dash long spelling, and every -p token is that switch.
            'p' => true,
            // -t likewise (-t:Rebuild, -tRebuild, -target), except -tl, the terminal logger switch that only
            // shapes console output: alone (-tl) or with a ':' value (-tl:off) it stays non-custom.
            't' => !(token.Length == 3 && char.ToLowerInvariant(token[2]) == 'l')
                && !token.StartsWith("-tl:", StringComparison.OrdinalIgnoreCase),
            // -c and -f stand alone before their value (-c Release) or carry it glued or after a ':' (-cRelease).
            'c' or 'f' => true,
            _ => false,
        };
    }

    /// <summary>
    ///     True when a build should ask the engine to verify it before any local <c>dotnet build</c>: the hook rewrote
    ///     the command (<paramref name="fromRewrite"/>) or the build is isolated for parallel workers
    ///     (<paramref name="parallelArtifacts"/>), <paramref name="arguments"/> names at least one <c>.csproj</c>
    ///     target, and no custom MSBuild switch pins the build. <c>--msbuild</c> does not change candidacy; it rides
    ///     on the request so the engine answers with coalesced MSBuild or not at all.
    /// </summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, with Fuse's own flags already stripped.</param>
    /// <param name="workingDirectory">Where relative project paths resolve.</param>
    /// <param name="fromRewrite">True when the pre-shell hook rewrote the command.</param>
    /// <param name="parallelArtifacts">True to isolate MSBuild output under the state directory.</param>
    internal static bool IsVerifyBuildCandidate(IReadOnlyList<string> arguments, string workingDirectory, bool fromRewrite, bool parallelArtifacts) =>
        (fromRewrite || parallelArtifacts) && !HasCustomMsBuildSwitch(arguments) && CsprojTargets(arguments, workingDirectory).Count > 0;

    /// <summary>
    ///     The engine-verified answer for a candidate build, or null when the build should run locally: not a
    ///     candidate, the engine did not answer with a build verification, the engine declined in its report, the
    ///     mode is neither warm Roslyn nor coalesced MSBuild, or <c>--msbuild</c> was forced and the engine answered
    ///     with Roslyn anyway. A transport that cannot reach the engine also falls through, so an engine outage
    ///     becomes a local build instead of a refusal.
    /// </summary>
    /// <param name="root">The repository whose engine verifies the build.</param>
    /// <param name="workingDirectory">Where relative project paths resolve.</param>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, with Fuse's own flags already stripped.</param>
    /// <param name="options">How many errors to print, in what form, and whether the warnings are listed; the invocation flags ride along.</param>
    /// <param name="parallelArtifacts">True to isolate MSBuild output under the state directory.</param>
    /// <param name="includeTreeStamp">True to stamp the summary and the results file with the tree the engine verified.</param>
    /// <param name="cancellationToken">Cancels the wait for the engine's answer.</param>
    internal static async Task<OperationResult?> TryVerifyBuildAsync(RepoRoot root, string workingDirectory, IReadOnlyList<string> arguments, BuildOptions options, bool parallelArtifacts, bool includeTreeStamp, CancellationToken cancellationToken) =>
        (await QueryVerifyBuildAsync(root, workingDirectory, arguments, options, parallelArtifacts, includeTreeStamp, cancellationToken).ConfigureAwait(false)).Result;

    internal static async Task<(OperationResult? Result, BuildVerifyReport? Report)> QueryVerifyBuildAsync(RepoRoot root, string workingDirectory, IReadOnlyList<string> arguments, BuildOptions options, bool parallelArtifacts, bool includeTreeStamp, CancellationToken cancellationToken)
    {
        if (!IsVerifyBuildCandidate(arguments, workingDirectory, options.FromRewrite, parallelArtifacts))
            return (null, null);
        var projects = CsprojTargets(arguments, workingDirectory);
        var request = new EngineRequest.VerifyBuild(new BuildVerifyRequest(
            [.. projects],
            SessionOperation.EnvironmentSession,
            IncludeWarnings: options.ListWarnings,
            ForceMsBuild: options.ForceMsBuild));
        EngineResponse response;
        try
        {
            response = await VerifyBuildTransport(root, request, VerifyBuildTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (null, null);
        }

        if (response is not EngineResponse.BuildVerified { Report: { } report })
            return (null, null);
        if (!report.Eligible)
            return (null, report);
        var isRoslynVirtual = string.Equals(report.Mode, ModeRoslynVirtual, StringComparison.Ordinal);
        var isCoalesced = string.Equals(report.Mode, ModeCoalescedMsBuild, StringComparison.Ordinal);
        if (!isRoslynVirtual && !isCoalesced)
            return (null, report);
        // A forced real build never takes a Roslyn answer: the coalesced answer is still real MSBuild, in the engine.
        if (isRoslynVirtual && options.ForceMsBuild)
            return (null, report);
        return (RenderVerified(root, report, options, includeTreeStamp, arguments), report);
    }

    /// <summary>
    ///     The standard compact build answer for a report the engine verified: the errors and listed warnings render
    ///     through the same core a local build renders through, the results file holds every error, the summary
    ///     carries the verified tree when the caller stamps, and a Roslyn answer ends with <see cref="RoslynVirtualStamp"/>.
    /// </summary>
    /// <param name="root">The repository the errors print relative to.</param>
    /// <param name="report">The engine's verification report.</param>
    /// <param name="options">How many errors to print, in what form, and whether the warnings are listed.</param>
    /// <param name="includeTreeStamp">True to stamp the summary and the results file with the tree the report names.</param>
    /// <param name="passthrough">The arguments for <c>dotnet build</c>, unchanged, for the <c>--all-errors</c> hint.</param>
    internal static OperationResult RenderVerified(RepoRoot root, BuildVerifyReport report, BuildOptions options, bool includeTreeStamp, IReadOnlyList<string> passthrough)
    {
        var diagnostics = report.Errors
            .Select(item => new BuildDiagnostic(
                item.File,
                item.Line > 0 ? item.Line : null,
                item.Line > 0 ? item.Column : null,
                item.Code,
                item.Message))
            .ToList();
        var warnings = report.Warnings
            .Select(item => new BuildWarning(item.File, item.Line, item.Column, item.Code, item.Message))
            .ToList();
        var listed = options.ListWarnings ? BuildRenderer.ListedWarnings(warnings, diagnostics) : [];
        var warningsCount = Math.Max(report.WarningCount, warnings.Count);
        var treeStamp = includeTreeStamp && report.TreeHash is { Length: > 0 } hash ? TreeStamp.SummaryPart(hash, report.TreeFiles) : null;
        var resultsPath = BuildResultsFile.WriteBuild(root, diagnostics, warnings, options.Json, treeStamp);
        var exitCode = report.Succeeded && diagnostics.Count == 0 ? 0 : 1;
        var rendered = BuildRenderer.RenderCore(
            root.Path, diagnostics, [], listed, warningsCount, null, exitCode, "", report.ElapsedMs / 1000.0, "build", options, resultsPath, treeStamp, diagnostics.Count, null, passthrough);
        return string.Equals(report.Mode, ModeRoslynVirtual, StringComparison.Ordinal)
            ? rendered with { Text = rendered.Text + RoslynVirtualStamp }
            : rendered;
    }

    /// <summary>
    ///     True when <paramref name="diagnostic"/> is a file lock error that names a build server process. It mirrors
    ///     the names <see cref="LockLine"/> decides by; its holder reports "name (pid n)".
    /// </summary>
    internal static bool NamesBuildServerLock(BuildDiagnostic diagnostic)
    {
        var holder = LockLine.Holder(diagnostic);
        if (holder is null)
            return false;
        var pid = holder.LastIndexOf(" (pid ", StringComparison.Ordinal);
        var name = pid < 0 ? holder : holder[..pid];
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return bare.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("msbuild", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("vbcscompiler", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("testhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The stamp for a finished build, or null when git cannot say what the tree holds, which leaves the build unstamped rather than failing it.</summary>
    internal static async Task<string?> StampAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        try
        {
            var (hash, count) = await TreeStamp.ForWorkingTreeAsync(root, cancellationToken).ConfigureAwait(false);
            return TreeStamp.SummaryPart(hash, count);
        }
        catch (FuseException)
        {
            return null;
        }
    }

    private static async Task<OperationResult> BuildAsync(string workingDirectory, string root, string logDirectory, IReadOnlyList<string> arguments, BuildOptions options, RepoRoot? resultsRoot, bool includeTreeStamp, IReadOnlyList<string> hintArguments, CancellationToken cancellationToken, ProcessLaunchOptions? launchOptions = null)
    {
        var stamp = resultsRoot is null ? null : await BuildResultsFile.StampForReuseAsync(resultsRoot, cancellationToken).ConfigureAwait(false);
        if (resultsRoot is not null && stamp is not null && !arguments.Contains("--artifacts-path") && ReusedBuild(resultsRoot, stamp.Value, BuildResultsFile.WholeScope, [], arguments, workingDirectory, options) is { } reused)
        {
            await ShutdownBuildServerIfMemoryTightAsync(workingDirectory).ConfigureAwait(false);
            return reused;
        }

        if (resultsRoot is not null)
            await YieldMemoryIfTightAsync(resultsRoot, cancellationToken).ConfigureAwait(false);
        var (result, log, seconds, rerunLine) = await RunOneAsync(["build", .. arguments, .. QuietArguments], workingDirectory, logDirectory, cancellationToken, launchOptions).ConfigureAwait(false);
        var treeStamp = includeTreeStamp && resultsRoot is not null ? await StampAsync(resultsRoot, cancellationToken).ConfigureAwait(false) : null;
        var diagnostics = BuildOutputParser.Diagnostics(result.Output, root);
        // A build server holding a locked file is shut down so the next build can copy; any other outcome leaves it running.
        if (result.ExitCode != 0 && diagnostics.Any(NamesBuildServerLock))
            await SdkCapabilities.ShutdownMsBuildServerAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        var warnings = log.Length == 0 ? [] : BuildLog.WarningsList(log, root);
        var resultsPath = resultsRoot is null ? null : BuildResultsFile.WriteBuild(resultsRoot, diagnostics, warnings, options.Json, treeStamp);
        var restoreTarget = resultsRoot is null ? null : RestoreTargetHint(arguments, workingDirectory, root);
        if (stamp is not null && resultsRoot is not null && !arguments.Contains("--artifacts-path") && ShouldRecord(diagnostics))
            BuildResultsFile.WriteReuse(resultsRoot, stamp.Value, BuildResultsFile.WholeScope, [], arguments, RelativeWorkingDirectory(resultsRoot, workingDirectory), DateTime.UtcNow, [BuildRun("build", result, log, seconds, diagnostics, warnings, restoreTarget)], treeStamp, null);
        var rendered = Render(result, root, seconds, "build", options, resultsPath, log, treeStamp, restoreTarget: restoreTarget, passthrough: hintArguments);
        await ShutdownBuildServerIfMemoryTightAsync(workingDirectory).ConfigureAwait(false);
        return rerunLine is not null ? rendered with { Text = rerunLine + "\n" + rendered.Text } : rendered;
    }

    /// <summary>
    ///     The last finished build's answer when it built the same tree, project set and arguments from the same
    ///     directory, or null. The answer prints the stored result with a line above each build saying it was reused
    ///     and how old it is, and the results file holds the stored errors and warnings again.
    /// </summary>
    /// <param name="scope">The whole solution, or the changed projects.</param>
    /// <param name="projects">The absolute project files a changed build builds, or none for the whole solution.</param>
    internal static OperationResult? ReusedBuild(RepoRoot root, (string TreeHash, string FullHash, string AssetsHash, int SourceCount) stamp, string scope, IReadOnlyList<string> projects, IReadOnlyList<string> arguments, string workingDirectory, BuildOptions options)
    {
        var stored = BuildResultsFile.ReadReuse(root);
        if (stored is null
            || stored.Value.TreeHash != stamp.TreeHash
            || stored.Value.FullHash != stamp.FullHash
            || stored.Value.AssetsHash != stamp.AssetsHash
            || stored.Value.Scope != scope
            || !stored.Value.Projects.SequenceEqual(projects)
            || !stored.Value.Arguments.SequenceEqual(arguments)
            || stored.Value.WorkingDirectory != RelativeWorkingDirectory(root, workingDirectory)
            || stored.Value.Runs.Count == 0)
            return null;
        var record = stored.Value;
        var resultsPath = BuildResultsFile.WriteBuild(root, [.. record.Runs.SelectMany(run => run.Errors)], [.. record.Runs.SelectMany(run => run.Warnings)], options.Json, record.TreeStamp);
        var text = new StringBuilder();
        var failed = 0;
        foreach (var run in record.Runs)
        {
            text.Append(ReusedLine(run.Label, record.FinishedUtc, record.TreeHash)).Append('\n');
            var rendered = BuildRenderer.RenderCore(root.Path, run.Errors, run.Commands, options.ListWarnings ? BuildRenderer.ListedWarnings(run.Warnings, run.Errors) : [], run.WarningsCount, run.Times, run.ExitCode, run.Tail, run.Seconds, run.Label, options, resultsPath, record.TreeStamp, record.FileTotal, run.RestoreTarget, record.Arguments, record.Scope == BuildResultsFile.ChangedScope);
            if (rendered.Outcome == Outcome.ProblemsFound)
                failed++;
            text.Append(rendered.Text).Append('\n');
        }

        if (scope == BuildResultsFile.ChangedScope && record.Runs.Count > 1)
            text.Append($"fuse: {failed} of {record.Runs.Count} project(s) failed");
        else
            text.Length -= 1;
        return new OperationResult(failed > 0 ? Outcome.ProblemsFound : Outcome.Clean, text.ToString());
    }

    /// <summary>True when the finished build is worth reusing: a package content hash failure reads inputs outside the tree, so the next build runs instead.</summary>
    internal static bool ShouldRecord(IReadOnlyList<BuildDiagnostic> diagnostics) =>
        diagnostics.All(diagnostic => !diagnostic.IsContentHashFailure);

    /// <summary>One finished build as the reuse record holds it.</summary>
    internal static (string Label, int ExitCode, double Seconds, IReadOnlyList<BuildDiagnostic> Errors, IReadOnlyList<BuildWarning> Warnings, int WarningsCount, IReadOnlyList<(string Command, List<string> Lines)> Commands, string? Times, string Tail, string? RestoreTarget) BuildRun(string label, ProcessResult result, string log, double seconds, IReadOnlyList<BuildDiagnostic> errors, IReadOnlyList<BuildWarning> warnings, string? restoreTarget) =>
        (label, result.ExitCode, seconds, errors, warnings, log.Length == 0 ? 0 : BuildLog.Warnings(log), log.Length == 0 ? [] : BuildLog.FailedCommands(log), seconds >= TimesFromSeconds && log.Length > 0 ? BuildLog.Times(log) : null, Tail(result.Output), restoreTarget);

    /// <summary>The line above a reused answer: what was reused and how old it is.</summary>
    private static string ReusedLine(string label, DateTime finishedUtc, string treeHash) =>
        $"fuse: {label} reused from {BuildResultsFile.AgeAgo(finishedUtc, DateTime.UtcNow)} ago; tree {treeHash}";

    /// <summary><paramref name="workingDirectory"/> as the reuse key holds it: relative to the root, or as given when it is not under it.</summary>
    internal static string RelativeWorkingDirectory(RepoRoot root, string workingDirectory)
    {
        try
        {
            var relative = Path.GetRelativePath(root.Path, workingDirectory).Replace('\\', '/');
            return relative.StartsWith("..", StringComparison.Ordinal) ? workingDirectory : relative;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return workingDirectory;
        }
    }

    /// <summary><paramref name="project"/> as an answer prints it: relative to <paramref name="root"/>.</summary>
    internal static string RelativeProject(string project, string root)
    {
        try
        {
            return Path.GetRelativePath(root, project).Replace('\\', '/');
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return project.Replace('\\', '/');
        }
    }

    /// <summary>
    ///     The <c>fuse build</c> command that prints every error of a finished build: the original arguments with
    ///     <c>--all-errors</c> last, so running it reuses the finished build through <see cref="ReusedBuild"/> instead of
    ///     building again. The reuse record keys on the arguments for <c>dotnet build</c>, which the flags Fuse adds
    ///     never join, so the same arguments with <c>--all-errors</c> print the stored result.
    /// </summary>
    /// <param name="passthrough">The arguments for <c>dotnet build</c>, unchanged.</param>
    /// <param name="changed">True when the build covers the changed projects, which the command keeps as <c>--changed</c>.</param>
    internal static string AllErrorsHint(IReadOnlyList<string> passthrough, bool changed)
    {
        var command = new StringBuilder("fuse build");
        foreach (var argument in passthrough)
            command.Append(' ').Append(QuoteForShell(argument));
        if (changed)
            command.Append(" --changed");
        return command.Append(" --all-errors").ToString();
    }

    /// <summary>One argument as a shell command carries it: quoted when it is empty or holds whitespace or a quote.</summary>
    internal static string QuoteForShell(string argument)
    {
        if (argument.Length > 0 && argument.All(character => !char.IsWhiteSpace(character) && character != '"' && character != '\''))
            return argument;
        return "\"" + argument.Replace("\"", "\\\"") + "\"";
    }

    /// <summary>What the user's build arguments already name to restore: the first project or solution among them, relative to the root, or null.</summary>
    internal static string? RestoreTargetHint(IReadOnlyList<string> arguments, string workingDirectory, string root)
    {
        foreach (var token in arguments)
        {
            if (token.StartsWith('-'))
                continue;
            if (!token.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                && !token.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                && !token.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                return Path.GetRelativePath(root, Path.GetFullPath(token, workingDirectory)).Replace('\\', '/');
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
            {
                return token.Replace('\\', '/');
            }
        }

        return null;
    }

    /// <summary>
    ///     The line under a package content hash failure: the one restore that refreshes the lock files and the files it
    ///     refreshes. The caller runs nothing; the user runs the command.
    /// </summary>
    /// <param name="root">The repository the lock files are listed relative to.</param>
    /// <param name="restoreTarget">What to restore, relative to the root, or null to derive it from the repository.</param>
    public static string LockRefreshLine(string root, string? restoreTarget) =>
        BuildRenderer.LockRefreshLine(root, restoreTarget);

    /// <summary>Runs one <c>dotnet</c> build with the file log, running again when a source file moved mid-build or a build output is missing.</summary>
    /// <returns>The process, the log's text, the seconds it took, and the line printed above the answer when it ran again, or null.</returns>
    internal static async Task<(ProcessResult Result, string Log, double Seconds, string? RerunLine)> RunOneAsync(string[] executableArguments, string workingDirectory, string logDirectory, CancellationToken cancellationToken, ProcessLaunchOptions? launchOptions = null)
    {
        var started = Environment.TickCount64;
        var (result, log, _) = await RunLoggedAsync(executableArguments, workingDirectory, logDirectory, cancellationToken, launchOptions: launchOptions).ConfigureAwait(false);
        // A source file that another agent moved while MSBuild compiled is missing from the file list it evaluated.
        // Evaluated again, the list is right, so the build runs once more.
        if (result.ExitCode != 0 && MovedSources(result.Output).Any(path => !File.Exists(path)))
        {
            (result, log, _) = await RunLoggedAsync(executableArguments, workingDirectory, logDirectory, cancellationToken, launchOptions: launchOptions).ConfigureAwait(false);
            return (result, log, (Environment.TickCount64 - started) / 1000.0, RanAgainLine);
        }

        // A build output is missing although MSBuild judged the project that writes it up to date, so it never
        // rewrote it. Without incremental state the project builds again and the output is there.
        if (result.ExitCode != 0 && !executableArguments.Contains("--no-incremental") && MissingOutputs(result.Output).Any(path => !File.Exists(path)))
        {
            (result, log, _) = await RunLoggedAsync([.. executableArguments, "--no-incremental"], workingDirectory, logDirectory, cancellationToken, launchOptions: launchOptions).ConfigureAwait(false);
            return (result, log, (Environment.TickCount64 - started) / 1000.0, RebuiltLine);
        }

        return (result, log, (Environment.TickCount64 - started) / 1000.0, null);
    }

    /// <summary>
    ///     Runs <c>dotnet</c> with <paramref name="arguments"/> and the file log, and returns the process, the log's text
    ///     (empty when MSBuild wrote none, as for a command line it refused), and the failures seen before an early stop.
    /// </summary>
    /// <param name="logDirectory">Where the log is written; it is deleted once read.</param>
    /// <param name="maxFailures">Maximum test failures before stopping early; 0 runs to the end. A build passes 0.</param>
    internal static async Task<(ProcessResult Result, string Log, List<string> EarlyFailures)> RunLoggedAsync(string[] arguments, string workingDirectory, string logDirectory, CancellationToken cancellationToken, int maxFailures = 0, ProcessLaunchOptions? launchOptions = null)
    {
        // The logged runner is the last gate every build passes through: a caller that arrives without launch
        // options (a test run's own build step, a traversal build) takes a machine-wide admission slot here and
        // runs contained, instead of falling through to an ungated, unbounded process. A refused build answers
        // with the refusal as its output, which the caller renders, rather than building.
        using var admission = launchOptions is null
            ? await BuildAdmissionGate.AcquireAsync(cancellationToken).ConfigureAwait(false)
            : null;
        if (admission?.RefusalResult is { } refusal)
            return (new ProcessResult(-1, refusal.Text), "", []);
        if (admission?.Reason is { } admissionReason)
            Console.Error.WriteLine($"fuse: running without a machine-wide build admission slot: {admissionReason}");
        var effectiveLaunchOptions = launchOptions ?? BuildAdmissionGate.ContainedLaunchOptions(admission!.Budget);
        var path = Path.Combine(logDirectory, $"build-{Guid.NewGuid():N}.log");
        try
        {
            try
            {
                Directory.CreateDirectory(logDirectory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Without a place for the log, the build runs as it did before the log existed.
                if (maxFailures <= 0)
                    return (await ProcessRunner.RunAsync("dotnet", arguments, workingDirectory, null, effectiveLaunchOptions, cancellationToken).ConfigureAwait(false), "", []);
                var (unlogged, unloggedFailures) = await DotnetTestRunner.RunWithEarlyStopAsync("dotnet", arguments, workingDirectory, maxFailures, cancellationToken, launchOptions: effectiveLaunchOptions).ConfigureAwait(false);
                return (unlogged, "", unloggedFailures);
            }

            if (maxFailures <= 0)
            {
                // An admitted build runs uncapped by early-stop failure watching, so it goes through the launcher
                // that honors its environment overrides and heap limit.
                var launched = await ProcessRunner.RunAsync("dotnet", [.. arguments, .. BuildLog.Arguments(path)], workingDirectory, null, effectiveLaunchOptions, cancellationToken).ConfigureAwait(false);
                return (launched, ReadLog(path), []);
            }

            var (result, failures) = await DotnetTestRunner.RunWithEarlyStopAsync("dotnet", [.. arguments, .. BuildLog.Arguments(path)], workingDirectory, maxFailures, cancellationToken, launchOptions: effectiveLaunchOptions).ConfigureAwait(false);
            return (result, ReadLog(path), failures);
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string ReadLog(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>The source files CS2001 says could not be found, as absolute paths.</summary>
    internal static IEnumerable<string> MovedSources(string output) =>
        MissingSource().Matches(output).Select(m => m.Groups["path"].Value).Where(Path.IsPathRooted);

    /// <summary>The build outputs CS0006 says are missing, as absolute paths under an <c>obj</c> or <c>bin</c> folder.</summary>
    internal static IEnumerable<string> MissingOutputs(string output) =>
        MissingMetadata().Matches(output).Select(m => m.Groups["path"].Value).Where(path => Path.IsPathRooted(path) && IsUnderBuildOutput(path));

    /// <summary>True when <paramref name="path"/> sits under an <c>obj</c> or <c>bin</c> folder, which holds what a build writes.</summary>
    private static bool IsUnderBuildOutput(string path) =>
        path.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
        || path.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase)
        || path.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase);

    /// <param name="log">The build's file log (<see cref="BuildLog"/>), or empty when it has none.</param>
    internal static OperationResult Render(ProcessResult result, string root, double seconds, string operation, string log = "") =>
        BuildRenderer.Render(new BuildRenderContext(result, root, seconds, operation, new BuildOptions(MaxShown, false, false), Log: log));

    /// <param name="options">How many errors to print, in what form, and whether the warnings are listed.</param>
    /// <param name="resultsPath">Where every error and warning was written, or null when it was not written.</param>
    /// <param name="log">The build's file log (<see cref="BuildLog"/>), or empty when it has none.</param>
    /// <param name="treeStamp">The stamp a <c>fuse build</c> summary carries, or null to print none.</param>
    /// <param name="fileTotal">How many errors the results file holds when it holds more than this build's, or null.</param>
    /// <param name="restoreTarget">What a lock refresh restores, relative to the root, or null to derive it from the repository.</param>
    /// <param name="passthrough">The arguments for <c>dotnet build</c>, unchanged, or null when the <c>--all-errors</c> hint names none.</param>
    /// <param name="changed">True when the build covers the changed projects, so the <c>--all-errors</c> hint keeps <c>--changed</c>.</param>
    internal static OperationResult Render(ProcessResult result, string root, double seconds, string operation, BuildOptions options, string? resultsPath = null, string log = "", string? treeStamp = null, int? fileTotal = null, string? restoreTarget = null, IReadOnlyList<string>? passthrough = null, bool changed = false) =>
        BuildRenderer.Render(new BuildRenderContext(result, root, seconds, operation, options, resultsPath, log, treeStamp, fileTotal, restoreTarget, passthrough, changed));

    /// <summary>The last 30 non-empty lines of a process's output, which is where a failure without an error line is described.</summary>
    internal static string Tail(string output) =>
        string.Join('\n', output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(30));

    [GeneratedRegex(@"error CS2001: Source file '(?<path>[^']+)' could not be found")]
    private static partial Regex MissingSource();

    [GeneratedRegex(@"error CS0006: Metadata file '(?<path>[^']+)' could not be found")]
    private static partial Regex MissingMetadata();
}
