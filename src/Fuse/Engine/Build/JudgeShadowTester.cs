using System.Diagnostics;
using System.Text;
using Fuse.Dotnet.Processes;
using Fuse.Dotnet.Test;
using Fuse.Graph;
using Fuse.Judge.Model;
using Fuse.Paths;
using Fuse.Testing.Model;
using Fuse.Testing.Shadow;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Engine.Build;

/// <summary>
///     Shadow-tests a clean combined judge verdict: it prepares shadow assemblies from the verdict's combined
///     fork with <see cref="ShadowEmitter"/>, emits the fork's changed projects into the shadow copy, and runs
///     the affected test projects from that copy. It stays in the engine, beside the route that answers judge
///     requests, so <c>Fuse.Judge</c> never reads <c>Fuse.Testing</c> to score a candidate. The working tree and
///     its build output are never written: the shadow copy and the test results live under the state directory.
/// </summary>
internal sealed class JudgeShadowTester
{
    /// <summary>How long one shadow test process may write no output before it is killed and the run reads as failed.</summary>
    private static readonly TimeSpan RunInactivityTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The most affected test projects one shadow-test run prepares; the rest are named as not run.</summary>
    private const int MaxTestProjects = 16;

    /// <summary>The most test failures one shadow-test summary names; the counts still hold every failure.</summary>
    private const int MaxReportedFailures = 10;

    private readonly RepoWorkspace _workspace;

    /// <param name="workspace">The engine's workspace: its root, its graph inputs and its baseline.</param>
    internal JudgeShadowTester(RepoWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
    }

    /// <summary>What one shadow-test run found over the combined fork.</summary>
    /// <param name="TestOutput">The test summary: passed, failed and skipped counts, the duration, and one line per named failure, or why no test ran.</param>
    /// <param name="TestsPassed">True when every run test passed, false when a test failed, a run produced no results, or a prepared run ran no test, or null when no test ran.</param>
    /// <param name="Passed">How many tests passed.</param>
    /// <param name="Failed">How many tests failed.</param>
    /// <param name="Skipped">How many tests were skipped.</param>
    /// <param name="ElapsedMs">How long the shadow-test run took, in milliseconds.</param>
    /// <param name="Failures">One line per failed test or failed run, naming at most <see cref="MaxReportedFailures"/> test failures.</param>
    internal sealed record Outcome(
        string TestOutput,
        bool? TestsPassed,
        int Passed,
        int Failed,
        int Skipped,
        long ElapsedMs,
        IReadOnlyList<string> Failures);

    /// <summary>
    ///     Runs the tests the combined fork affects, when <paramref name="verdict"/> is a clean combine verdict
    ///     that kept its fork. A verdict that is not clean, a race verdict, a verdict without a fork, and a fork
    ///     no test project is affected by each answer why no test ran, with <see cref="Outcome.TestsPassed"/>
    ///     null. A test project with no shadow run answers the same for that project, without stopping the rest.
    /// </summary>
    /// <param name="verdict">The judge verdict over the candidates, with its combined fork when the judge kept one.</param>
    /// <param name="generation">The generation whose graph names each project's tests and references.</param>
    /// <param name="cancellationToken">Cancels preparing and running the shadow tests.</param>
    public async Task<Outcome> RunAsync(JudgeVerdict verdict, Generation generation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        ArgumentNullException.ThrowIfNull(generation);
        var started = Stopwatch.StartNew();

        if (!string.Equals(verdict.Mode, "combine", StringComparison.Ordinal))
            return NotRun(started, "shadow tests were not run: they apply to a combined fork, not to a race verdict");
        if (!verdict.Clean)
            return NotRun(started, "shadow tests were not run: the combined fork does not compile cleanly");
        var combined = verdict.CombinedSolution;
        if (combined is null)
            return NotRun(started, "shadow tests were not run: the combined fork was not kept for shadow testing");

        IReadOnlyList<RepoPath> touched = verdict.CombinedTouched ?? [];
        var affected = AffectedTestProjects(generation.Graph, touched);
        if (affected.Count == 0)
            return NotRun(started, "shadow tests were not run: no test project is affected by the combined fork");
        var omitted = Math.Max(0, affected.Count - MaxTestProjects);
        var containerRunning = affected.Any(p => p.RequiresContainerRuntime) && ContainerRuntime.IsRunning();

        var root = _workspace.Root;
        var emitter = new ShadowEmitter(_workspace);
        var emitCache = new EmitCache();
        var emitting = new Stopwatch();
        var aggregate = TestRunSummary.Empty;
        var failureLines = new List<string>();
        var notes = new List<string>();
        var runFailures = 0;
        var prepared = 0;
        try
        {
            foreach (var node in affected.Take(MaxTestProjects))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node.RequiresContainerRuntime && !containerRunning)
                {
                    notes.Add($"{node.Name}: skipped (needs a container runtime)");
                    continue;
                }

                foreach (var variant in RepoWorkspace.ProjectsFor(combined, node))
                {
                    var refusals = new List<string>();
                    var preparation = await emitter.PrepareDetailedAsync(variant, generation.Graph, refusals.Add, emitting, cancellationToken).ConfigureAwait(false);
                    if (preparation.Mode is not RunMode.Shadow shadow)
                    {
                        notes.Add(refusals.Count == 0
                            ? $"{variant.Name}: no shadow run could be prepared"
                            : $"{variant.Name}: {string.Join("; ", refusals.Take(3))}");
                        continue;
                    }

                    var shadowDirectory = Path.GetDirectoryName(shadow.Assembly) ?? root.Path;
                    if (!await EmitForkAssembliesAsync(preparation, generation.Graph, touched, emitCache, shadowDirectory, notes, cancellationToken).ConfigureAwait(false))
                        continue;

                    prepared++;
                    var (summary, note) = await RunShadowAssemblyAsync(root, node, shadow.Assembly, cancellationToken).ConfigureAwait(false);
                    if (summary is null)
                    {
                        runFailures++;
                        failureLines.Add(note ?? $"{node.Name}: the shadow test run produced no results");
                        continue;
                    }

                    aggregate = aggregate.Add(summary);
                }
            }
        }
        finally
        {
            emitter.ReleaseCopies();
        }

        started.Stop();
        var named = new List<string>(failureLines);
        foreach (var failure in aggregate.Failures.Take(MaxReportedFailures))
            named.Add($"{failure.Name}: {FirstLine(failure.Message)}");

        if (prepared == 0)
        {
            var reason = notes.Count == 0 ? "no shadow run could be prepared" : string.Join("; ", notes);
            return new Outcome($"shadow tests were not run: {reason}", null, aggregate.Passed, aggregate.Failed, aggregate.Skipped, started.ElapsedMilliseconds, named);
        }

        var testsPassed = aggregate.Failed == 0 && runFailures == 0 && aggregate.Total > 0;
        var output = new StringBuilder();
        output.Append($"{aggregate.Passed} passed, {aggregate.Failed} failed, {aggregate.Skipped} skipped ({started.ElapsedMilliseconds} ms)");
        foreach (var note in notes)
            output.Append($"\nnot run: {note}");
        if (omitted > 0)
            output.Append($"\nnot run: {omitted} affected test project(s) past the {MaxTestProjects} project limit");
        foreach (var line in named)
            output.Append($"\nfailed: {line}");
        return new Outcome(output.ToString(), testsPassed, aggregate.Passed, aggregate.Failed, aggregate.Skipped, started.ElapsedMilliseconds, named);
    }

    /// <summary>The test projects a touched file reaches: the owners of <paramref name="touched"/> that hold tests, and every test project that depends on an owner.</summary>
    private static List<ProjectNode> AffectedTestProjects(RepoGraph graph, IReadOnlyList<RepoPath> touched)
    {
        var affected = new HashSet<RepoPath>();
        foreach (var owner in touched.SelectMany(graph.OwnersOf).DistinctBy(n => n.Path))
        {
            if (owner.IsTest)
                affected.Add(owner.Path);
            foreach (var dependent in graph.DependentsOf(owner))
            {
                if (dependent.IsTest)
                    affected.Add(dependent.Path);
            }
        }

        return [.. graph.Projects.Where(p => p.IsTest && affected.Contains(p.Path)).OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    ///     Emits the combined fork's projects into a prepared shadow copy. The emitter above decides staleness
    ///     from disk timestamps, which a fork does not move, so a project the fork changed would keep its build
    ///     output image without this: every closure project that owns a touched file, or references one that
    ///     does, is emitted from the fork and moved over its shadow file. False, with the reason in
    ///     <paramref name="notes"/>, when two variants would write one shadow file or a forced project does not compile.
    /// </summary>
    private async Task<bool> EmitForkAssembliesAsync(
        ShadowEmitter.PreparationResult preparation,
        RepoGraph graph,
        IReadOnlyList<RepoPath> touched,
        EmitCache emitCache,
        string shadowDirectory,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var owners = new HashSet<RepoPath>(touched.SelectMany(graph.OwnersOf).Select(p => p.Path));
        var forced = new List<Project>();
        foreach (var project in preparation.Closure)
        {
            if (project.FilePath is null || graph.Find(_workspace.Root.PathOf(project.FilePath)) is not { } node)
                continue;
            if (graph.ClosureOf(node).Any(p => owners.Contains(p.Path)))
                forced.Add(project);
        }

        if (forced.GroupBy(p => p.OutputFilePath is { } output ? Path.GetFileName(output) ?? p.Name : p.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } collision)
        {
            notes.Add($"{collision.Key}: two variants would write the same shadow file");
            return false;
        }

        foreach (var project in forced)
        {
            var image = await emitCache.GetAsync(project, cancellationToken).ConfigureAwait(false);
            if (image is null)
            {
                notes.Add($"{project.Name}: the combined fork does not compile");
                return false;
            }

            var target = Path.Combine(shadowDirectory, Path.GetFileName(project.OutputFilePath ?? throw new InvalidOperationException("project has no build output path.")));
            await WriteOverAsync(target, image.Pe, cancellationToken).ConfigureAwait(false);
            await WriteOverAsync(Path.ChangeExtension(target, ".pdb"), image.Pdb, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Runs one prepared shadow assembly and reads its counts: through <c>dotnet test</c> for a VSTest project, standing in the shadow folder so no MSBuild build writes the working tree.</summary>
    private static async Task<(TestRunSummary? Summary, string? Note)> RunShadowAssemblyAsync(RepoRoot root, ProjectNode node, string assembly, CancellationToken cancellationToken)
    {
        var shadowDirectory = Path.GetDirectoryName(assembly) ?? root.Path;
        if (node.UsesTestingPlatform)
            return await RunPlatformShadowAsync(root, node, assembly, shadowDirectory, cancellationToken).ConfigureAwait(false);

        var results = Path.Combine(root.StateDirectory, "results", Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var process = await ProcessRunner.RunAsync(
                "dotnet",
                ["test", assembly, "--logger", "trx;LogFilePrefix=fuse", "--results-directory", results],
                shadowDirectory,
                cancellationToken,
                RunInactivityTimeout).ConfigureAwait(false);
            var summary = TrxReader.ReadDirectory(results, root.Path);
            return summary is not null
                ? (summary, null)
                : (null, $"{node.Name}: the shadow test run produced no results (exit {process.ExitCode})");
        }
        finally
        {
            try
            {
                if (Directory.Exists(results))
                    Directory.Delete(results, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Runs one prepared Microsoft.Testing.Platform shadow assembly directly, as a test host runs it, and reads the counts it prints.</summary>
    private static async Task<(TestRunSummary? Summary, string? Note)> RunPlatformShadowAsync(RepoRoot root, ProjectNode node, string assembly, string shadowDirectory, CancellationToken cancellationToken)
    {
        if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !File.Exists(Path.ChangeExtension(assembly, ".runtimeconfig.json")))
            return (null, $"{node.Name}: the shadow test application has no runtimeconfig.json");

        var arguments = new List<string>();
        string file;
        var apphost = AppHostPath(assembly, shadowDirectory);
        if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(apphost))
        {
            file = apphost;
        }
        else if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            file = "dotnet";
            arguments.Add("exec");
            arguments.Add(assembly);
        }
        else
        {
            file = assembly;
        }

        var process = await ProcessRunner.RunAsync(file, arguments, shadowDirectory, cancellationToken, RunInactivityTimeout).ConfigureAwait(false);
        var summary = TestingPlatformOutput.Read(process.Output, root.Path) ?? XUnitOutput.Read(process.Output, root.Path);
        if (summary is null || (summary is { Failed: 0 } && process.ExitCode != 0))
            return (null, $"{node.Name}: the shadow test run produced no results (exit {process.ExitCode})");
        return (summary, null);
    }

    private static string AppHostPath(string assembly, string shadowDirectory) =>
        OperatingSystem.IsWindows()
            ? Path.ChangeExtension(assembly, ".exe")
            : Path.Combine(shadowDirectory, Path.GetFileNameWithoutExtension(assembly));

    /// <summary>
    ///     Writes <paramref name="bytes"/> over a shadow file through a temporary file moved into place, so a
    ///     hardlink into build output is replaced instead of written through.
    /// </summary>
    private static async Task WriteOverAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("shadow file path has no directory."));
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            File.Move(temp, path);
        }
        finally
        {
            ShadowCopyAllocator.TryDelete(temp);
        }
    }

    /// <summary>The first line of a test failure's message, or a plain stand-in when it holds none.</summary>
    private static string FirstLine(string message)
    {
        var trimmed = message.Trim();
        var end = trimmed.IndexOf('\n');
        var line = end < 0 ? trimmed : trimmed[..end].TrimEnd();
        return line.Length == 0 ? "no message" : line;
    }

    /// <summary>The answer for a verdict no shadow test ran over, naming why.</summary>
    private static Outcome NotRun(Stopwatch started, string testOutput)
    {
        started.Stop();
        return new Outcome(testOutput, null, 0, 0, 0, started.ElapsedMilliseconds, []);
    }
}
