using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Repo.Tracking;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
namespace Fuse.Engine.Build;

/// <summary>
///     Answers a verify-build request (<c>fuse build</c>) from the warm Roslyn solution when the target projects
///     and their transitive references changed only C# sources since HEAD. It compiles each project of the closure,
///     runs the project analyzers, and emits into a null stream, so a C#-only change is verified with no MSBuild
///     process. Anything else - a changed project file or non-C# build input, a changed frontend source or
///     frontend manifest that reaches the closure, a missing restore output or build output, or a request that
///     asks for MSBuild - is refused with <see cref="FallbackMode"/> and a reason, so the coordinator or the
///     client builds with real MSBuild instead. A frontend change outside every closure project's directory
///     does not refuse: the virtual compile proves nothing about it either way, and the frontend check owns it.
/// </summary>
internal sealed class VirtualBuildRunner
{
    /// <summary>The mode a virtual Roslyn verification reports.</summary>
    internal const string VirtualMode = "roslyn-virtual";

    /// <summary>The mode a refusal reports: the caller builds with MSBuild.</summary>
    internal const string FallbackMode = "fallback";

    private readonly RepoWorkspace _workspace;
    private readonly Func<int>? _innerParallelism;

    /// <param name="workspace">The warm solution the closure compiles in.</param>
    /// <param name="innerParallelism">The degree of parallelism the closure compilation runs at, read at every compile, or null for one loop per logical core. The engine passes its scheduler's inner parallelism here.</param>
    internal VirtualBuildRunner(RepoWorkspace workspace, Func<int>? innerParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _innerParallelism = innerParallelism;
    }

    /// <summary>The degree of parallelism the closure compilation runs at now, clamped between 1 and the logical core count.</summary>
    private int InnerParallelism => Math.Clamp(_innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount));

    /// <summary>
    ///     Verifies the build <paramref name="verify"/> names, answered with
    ///     <see cref="EngineResponse.BuildVerified"/>. A project path that is empty or not a valid path is answered
    ///     with <see cref="ErrorCode.InvalidPath"/>, naming it, before anything is read. Every other refusal -
    ///     no project named, an MSBuild build requested, a project the repository does not hold, a non-C# build
    ///     input changed in the closure, a missing restore output or build output, or a load failure - answers
    ///     ineligible with the reason, so the caller falls back to MSBuild. An eligible verification compiles
    ///     the whole closure from source, so an error in a referenced project is reported against that project.
    /// </summary>
    /// <param name="verify">The verify-build request, with the target projects and whether warnings are listed.</param>
    /// <param name="cancellationToken">Cancels the sync, the load and the compilations.</param>
    /// <returns>The build verification, eligible or refused.</returns>
    internal async Task<EngineResponse> VerifyBuildAsync(EngineRequest.VerifyBuild verify, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(verify);
        var started = Stopwatch.StartNew();
        var spec = verify.Spec;
        var named = new List<RepoPath>(spec.Projects.Length);
        foreach (var project in spec.Projects)
        {
            if (string.IsNullOrWhiteSpace(project))
                return new EngineResponse.Unanswered(ErrorCode.InvalidPath, ErrorMessages.EmptyPath);
            try
            {
                named.Add(_workspace.Root.PathOfNamed(project));
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                return new EngineResponse.Unanswered(ErrorCode.InvalidPath, ErrorMessages.InvalidPath(project));
            }
        }

        var targetsNamed = named.Distinct().ToList();
        if (targetsNamed.Count == 0)
            return Fallback(started, "no target projects were named");
        if (spec.ForceMsBuild)
            return Fallback(started, "an MSBuild build was requested");

        Generation generation;
        try
        {
            // A build verification reads the tree as it is on disk, so the sync confirms the changed set against
            // git rather than trusting the watcher alone.
            generation = await _workspace.SyncAndPinAsync([], cancellationToken, confirmWithDisk: true).ConfigureAwait(false);
        }
        catch (FuseException e)
        {
            return Fallback(started, e.Message);
        }

        var graph = generation.Graph;
        var targets = new List<ProjectNode>(targetsNamed.Count);
        foreach (var path in targetsNamed)
        {
            var node = graph.Find(path);
            if (node is null)
                return Fallback(started, $"project not found in this repository: {path.Relative}", generation);
            if (!targets.Any(t => t.Path == node.Path))
                targets.Add(node);
        }

        var closure = targets.SelectMany(target => graph.ClosureOf(target))
            .DistinctBy(node => node.Path)
            .OrderBy(node => node.Path.Relative, StringComparer.Ordinal)
            .ToList();
        if (IneligibleReason(generation, closure) is { } reason)
            return Fallback(started, reason, generation);

        try
        {
            await _workspace.EnsureLoadedAsync(closure, cancellationToken).ConfigureAwait(false);
        }
        catch (FuseException e)
        {
            return Fallback(started, e.Message, generation);
        }

        // The load publishes a new generation, whose graph may hold fresh nodes for the same projects.
        generation = _workspace.PinGeneration();
        targets = targets.Select(target => generation.Graph.Find(target.Path) ?? target).ToList();
        closure = closure.Select(node => generation.Graph.Find(node.Path) ?? node).ToList();
        foreach (var node in closure)
        {
            if (_workspace.LoadFailureOf(node) is { } failure)
                return Fallback(started, $"project {node.Name} could not be loaded: {failure}", generation);
            if (ProjectsOf(generation, node).Count == 0)
                return Fallback(started, $"project {node.Name} is not loaded in the warm solution", generation);
        }

        var (errors, warnings, warningCount, refusal) = await CompileClosureAsync(generation, closure, spec.IncludeWarnings, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
            return Fallback(started, refusal, generation);

        var changed = AllChanged(generation);
        return new EngineResponse.BuildVerified(new BuildVerifyReport(
            Eligible: true,
            Mode: VirtualMode,
            Succeeded: errors.Count == 0,
            ElapsedMs: started.ElapsedMilliseconds,
            FallbackReason: "",
            TreeHash: TreeStamp.Of(changed.Select(path => (path.Relative, path.Absolute))),
            TreeFiles: changed.Count,
            WarningCount: warningCount,
            UpstreamDeclarationsUnchanged: UpstreamUnchanged(generation, targets, closure),
            Errors: [.. errors],
            Warnings: [.. warnings]));
    }

    /// <summary>
    ///     Why the closure cannot be verified virtually, or null when it can: a changed project file that applies
    ///     to a closure project, a changed Razor file, non-C# build input or analyzer additional file of a closure
    ///     project, a missing restore output, or a build output that is not on disk. Changed files are considered
    ///     in relative path order, so the reason names the first of them deterministically.
    /// </summary>
    private string? IneligibleReason(Generation generation, IReadOnlyList<ProjectNode> closure)
    {
        var graph = generation.Graph;
        var closurePaths = closure.Select(node => node.Path).ToHashSet();
        foreach (var file in AllChanged(generation).OrderBy(path => path.Relative, StringComparer.Ordinal))
        {
            if (PathRules.IsFrontendSource(file.Absolute)
                && (closure.Any(node => node.NonSources.Contains(file))
                    || closure.Any(node => file.IsUnder(node.Directory))
                    || graph.FrontendOwnersOf(file).Any(root => closure.Any(node => root.RootDirectory.IsUnder(node.Directory) || node.Directory.IsUnder(root.RootDirectory)))))
                return $"a frontend source file changed since HEAD: {file.Relative}";
            if (PathRules.IsFrontendProjectFile(file.Absolute) && AppliesToClosure(file, closure))
                return $"a frontend project file changed since HEAD: {file.Relative}";
            if (PathRules.IsProjectFile(file.Absolute) && AppliesToClosure(file, closure))
                return $"a project file changed since HEAD: {file.Relative}";
            if (PathRules.IsRazorSource(file.Absolute) && graph.OwnersOf(file).Any(owner => closurePaths.Contains(owner.Path)))
                return $"a Razor file changed since HEAD: {file.Relative}";
            if (closure.Any(node => node.NonSources.Contains(file)))
                return $"a non-C# build input changed since HEAD: {file.Relative}";
            if (graph.IsAdditionalFile(file) && graph.AdditionalFileOwnersOf(file).Any(owner => closurePaths.Contains(owner.Path)))
                return $"an analyzer AdditionalFile changed since HEAD: {file.Relative}";
            if ((file.Absolute.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)
                 || file.Absolute.EndsWith(".resx", StringComparison.OrdinalIgnoreCase))
                && graph.ContainingProject(file) is { } owner
                && closurePaths.Contains(owner.Path))
                return $"a non-C# build input changed since HEAD: {file.Relative}";
        }

        foreach (var node in closure)
        {
            if (!File.Exists(node.AssetsFile.Absolute))
                return $"project {node.Name} has not been restored: {node.AssetsFile.Relative} is missing";
        }

        foreach (var node in closure)
        {
            var outputs = node.TargetPaths.Where(path => path.Length > 0).ToList();
            if (outputs.Count > 0 && !outputs.Any(File.Exists))
                return $"build output is missing for project {node.Name}: {RelativeOf(outputs[0])}";
        }

        return null;
    }

    /// <summary>
    ///     True when the changed project file <paramref name="file"/> applies to a closure project: it is one of
    ///     the project's evaluation inputs, it sits in the project's directory, or it sits in a directory that
    ///     holds the project, as a <c>Directory.Build.props</c> at the repository root does.
    /// </summary>
    private bool AppliesToClosure(RepoPath file, IReadOnlyList<ProjectNode> closure)
    {
        var directory = _workspace.Root.PathOf(Path.GetDirectoryName(file.Absolute) ?? _workspace.Root.Path);
        foreach (var node in closure)
        {
            if (node.EvaluationInputs.Contains(file)
                || file.IsUnder(node.Directory)
                || node.Directory == directory
                || node.Directory.IsUnder(directory))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Compiles every project of <paramref name="closure"/> from source in the generation's source view, in
    ///     parallel at <see cref="InnerParallelism"/>, runs its analyzers, and emits into a null stream. Compiler,
    ///     analyzer and emit diagnostics are merged per project and framework in closure order, so one error a
    ///     multi-targeted project has in each framework is reported once and the refusal, when one project has
    ///     no compilation, is the first such project in that order. Warnings are counted always and listed only
    ///     when <paramref name="includeWarnings"/> is true.
    /// </summary>
    /// <returns>The errors, the listed warnings, the total warning count, and a refusal when a project has no compilation.</returns>
    private async Task<(List<BuildVerifyReport.DiagnosticItem> Errors, List<BuildVerifyReport.DiagnosticItem> Warnings, int WarningCount, string? Refusal)> CompileClosureAsync(
        Generation generation, IReadOnlyList<ProjectNode> closure, bool includeWarnings, CancellationToken cancellationToken)
    {
        var work = new List<(ProjectNode Node, Project Project)>();
        foreach (var node in closure)
        {
            foreach (var project in ProjectsOf(generation, node))
                work.Add((node, project));
        }

        var results = new CompileResult[work.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, work.Count),
            new ParallelOptions { MaxDegreeOfParallelism = InnerParallelism, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                var (node, project) = work[index];
                results[index] = await CompileOneAsync(node, project, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

        var errors = new List<BuildVerifyReport.DiagnosticItem>();
        var warnings = new List<BuildVerifyReport.DiagnosticItem>();
        var warningCount = 0;
        var seen = new HashSet<(string Project, string Id, string File, int Line, int Column, string Message)>();
        string? refusal = null;
        foreach (var result in results)
        {
            refusal ??= result.Refusal;
            foreach (var (item, isError) in result.Diagnostics)
            {
                if (!seen.Add((item.Project, item.Code, item.File, item.Line, item.Column, item.Message)))
                    continue;
                if (isError)
                {
                    errors.Add(item);
                }
                else
                {
                    warningCount++;
                    if (includeWarnings)
                        warnings.Add(item);
                }
            }
        }

        errors.Sort(CompareItems);
        warnings.Sort(CompareItems);
        return (errors, warnings, warningCount, refusal);
    }

    /// <summary>One compiled project-framework's diagnostics, deduplicated within it, or its refusal when it has no compilation.</summary>
    /// <param name="Diagnostics">The deduplicated diagnostics with the error flag each carries.</param>
    /// <param name="Refusal">Why the project cannot compile, or null when it compiled.</param>
    private sealed record CompileResult(IReadOnlyList<(BuildVerifyReport.DiagnosticItem Item, bool IsError)> Diagnostics, string? Refusal);

    /// <summary>Compiles one project-framework from source, runs its analyzers and emits into a null stream.</summary>
    /// <param name="node">The closure project the compilation belongs to, named on its diagnostics.</param>
    /// <param name="project">The Roslyn project-framework to compile.</param>
    /// <param name="cancellationToken">Cancels the compilation, the analyzers and the emit.</param>
    /// <returns>Its deduplicated error and warning diagnostics, or a refusal when it has no compilation.</returns>
    private async Task<CompileResult> CompileOneAsync(ProjectNode node, Project project, CancellationToken cancellationToken)
    {
        var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
            return new CompileResult([], $"project {node.Name} has no compilation in the warm solution");
        var analyzers = project.AnalyzerReferences
            .SelectMany(reference => reference.GetAnalyzers(LanguageNames.CSharp))
            .ToImmutableArray();
        var withAnalyzers = analyzers.IsEmpty
            ? null
            : compilation.WithAnalyzers(analyzers, new CompilationWithAnalyzersOptions(project.AnalyzerOptions, onAnalyzerException: null, concurrentAnalysis: true, logAnalyzerExecutionTime: false));
        var diagnostics = new List<(BuildVerifyReport.DiagnosticItem Item, bool IsError)>();
        var seen = new HashSet<(string Project, string Id, string File, int Line, int Column, string Message)>();
        void Add(Diagnostic diagnostic)
        {
            if (diagnostic.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
                return;
            var item = ToItem(diagnostic, node.Name);
            if (seen.Add((item.Project, item.Code, item.File, item.Line, item.Column, item.Message)))
                diagnostics.Add((item, diagnostic.Severity == DiagnosticSeverity.Error));
        }

        foreach (var diagnostic in compilation.GetDiagnostics(cancellationToken))
            Add(diagnostic);
        if (withAnalyzers is not null)
        {
            foreach (var diagnostic in await withAnalyzers.GetAnalyzerDiagnosticsAsync(cancellationToken).ConfigureAwait(false))
                Add(diagnostic);
        }

        // Emit reports the errors of the emit itself, such as a missing entry point, that a compilation's
        // own diagnostics do not carry; the ones it repeats are dropped by the same dedupe.
        var emit = (withAnalyzers?.Compilation ?? compilation).Emit(Stream.Null, cancellationToken: cancellationToken);
        foreach (var diagnostic in emit.Diagnostics)
            Add(diagnostic);
        return new CompileResult(diagnostics, null);
    }

    /// <summary>One diagnostic as the wire carries it: the file relative to the root, its one-based line and column, and the project that produced it.</summary>
    private BuildVerifyReport.DiagnosticItem ToItem(Diagnostic diagnostic, string projectName)
    {
        var span = diagnostic.Location.GetLineSpan();
        var inSource = diagnostic.Location.IsInSource;
        var path = span.Path;
        return new BuildVerifyReport.DiagnosticItem(
            File: string.IsNullOrEmpty(path) ? "" : PathRules.UnderRoot(_workspace.Root.Path, path) ?? path,
            Line: inSource ? span.StartLinePosition.Line + 1 : 0,
            Column: inSource ? span.StartLinePosition.Character + 1 : 0,
            Code: diagnostic.Id,
            Message: diagnostic.GetMessage(CultureInfo.InvariantCulture),
            Project: projectName);
    }

    /// <summary>The loaded Roslyn projects of <paramref name="node"/> in the source view, or in the current view when the source view holds none.</summary>
    private static List<Project> ProjectsOf(Generation generation, ProjectNode node)
    {
        var projects = RepoWorkspace.ProjectsFor(generation.SourceCurrent, node)
            .OrderBy(project => project.FilePath, StringComparer.Ordinal)
            .ToList();
        return projects.Count > 0
            ? projects
            : [.. RepoWorkspace.ProjectsFor(generation.Current, node).OrderBy(project => project.FilePath, StringComparer.Ordinal)];
    }

    /// <summary>
    ///     True when every referenced project that is not itself a target has no changed C# source since HEAD and
    ///     has a build output on disk, so its surface is the one HEAD declares.
    /// </summary>
    private static bool UpstreamUnchanged(Generation generation, IReadOnlyList<ProjectNode> targets, IReadOnlyList<ProjectNode> closure)
    {
        var targetPaths = targets.Select(target => target.Path).ToHashSet();
        var changed = generation.Changed.ToHashSet();
        foreach (var node in closure)
        {
            if (targetPaths.Contains(node.Path))
                continue;
            if (node.Sources.Any(changed.Contains))
                return false;
            if (node.TargetPaths.Count == 0 || !node.TargetPaths.Any(File.Exists))
                return false;
        }

        return true;
    }

    /// <summary>The refusal answer: ineligible, in fallback mode, with its reason and, when a generation was pinned, its tree stamp.</summary>
    private static EngineResponse.BuildVerified Fallback(Stopwatch started, string reason, Generation? generation = null)
    {
        string? tree = null;
        var files = 0;
        if (generation is not null)
        {
            var changed = AllChanged(generation);
            tree = TreeStamp.Of(changed.Select(path => (path.Relative, path.Absolute)));
            files = changed.Count;
        }

        return new EngineResponse.BuildVerified(new BuildVerifyReport(
            Eligible: false,
            Mode: FallbackMode,
            Succeeded: false,
            ElapsedMs: started.ElapsedMilliseconds,
            FallbackReason: reason,
            TreeHash: tree,
            TreeFiles: files));
    }

    /// <summary>Every file that differs from HEAD: the C# and Razor sources with the non-sources beside them.</summary>
    private static List<RepoPath> AllChanged(Generation generation) =>
        [.. generation.Changed.Concat(generation.NonSources).Distinct()];

    /// <summary>The path relative to the root in forward slashes, or the path itself when it lies outside the root.</summary>
    private string RelativeOf(string path) => PathRules.UnderRoot(_workspace.Root.Path, path) ?? path;

    /// <summary>Orders two diagnostics by file, line, column, code and project, so an answer reads in file order.</summary>
    private static int CompareItems(BuildVerifyReport.DiagnosticItem left, BuildVerifyReport.DiagnosticItem right)
    {
        var byFile = string.Compare(left.File, right.File, StringComparison.Ordinal);
        if (byFile != 0)
            return byFile;
        var byLine = left.Line.CompareTo(right.Line);
        if (byLine != 0)
            return byLine;
        var byColumn = left.Column.CompareTo(right.Column);
        if (byColumn != 0)
            return byColumn;
        var byCode = string.Compare(left.Code, right.Code, StringComparison.Ordinal);
        return byCode != 0 ? byCode : string.Compare(left.Project, right.Project, StringComparison.Ordinal);
    }
}
