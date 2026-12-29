using System.Collections.Concurrent;
using Fuse.Graph;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Opens projects in one short-lived <see cref="MSBuildWorkspace"/> and captures every project variant the
///     workspace holds, attributing each failure to the project that was opening when it struck. The workspace is
///     disposed before the captures are read, so only MSBuild's static caches stay resident.
/// </summary>
internal sealed class WorkspaceBlueprintExtractor
{
    // Global properties for the ephemeral extraction workspace. MSBuildWorkspace runs a CoreCompile execution
    // pass for the compiler command-line arguments, and MsCoverageReferencedPathMaps (Microsoft.CodeCoverage)
    // writes .msCoverageSourceRootsMapping_* into bin/ from it unless DisableMsCoverageReferencedPathMaps is set.
    private static readonly Dictionary<string, string> DesignTimeProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DesignTimeBuild"] = "true",
        ["BuildingProject"] = "false",
        ["SkipCompilerExecution"] = "true",
        ["ProvideCommandLineArgs"] = "true",
        ["DisableMsCoverageReferencedPathMaps"] = "true",
    };

    private readonly BlueprintProjectCapture _capture;
    private readonly TransientFailureClassifier _transientClassifier;

    public WorkspaceBlueprintExtractor(
        BlueprintProjectCapture capture,
        TransientFailureClassifier transientClassifier)
    {
        _capture = capture;
        _transientClassifier = transientClassifier;
    }

    /// <summary>One workspace extraction before merging: its captured projects and hashes, its failures, and its transient host failure.</summary>
    internal sealed class WorkspaceExtraction
    {
        public List<CompilationBlueprint.BlueprintProject> Projects { get; } = [];
        public Dictionary<string, string> AssetsHashes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> KnownSources { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RepoPath> ExpectedVariantPaths { get; } = new(StringComparer.Ordinal);
        public Dictionary<RepoPath, string> Failures { get; } = [];
        public string? TransientFailure { get; set; }
    }

    /// <summary>
    ///     Opens <paramref name="toOpen"/> in one ephemeral <see cref="MSBuildWorkspace"/> and captures every
    ///     project variant the workspace holds, attributing each failure to the project that was opening when
    ///     it struck. The workspace is disposed before the captures are read, so only MSBuild's static caches
    ///     stay resident.
    /// </summary>
    internal async Task<WorkspaceExtraction> ExtractInWorkspaceAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> toOpen,
        CancellationToken cancellationToken,
        IReadOnlyList<ProjectNode>? extractionSet = null)
    {
        var extracted = new WorkspaceExtraction();
        var extractionPaths = extractionSet is null ? null : new HashSet<RepoPath>(extractionSet.Select(node => node.Path));
        var failures = new ConcurrentDictionary<RepoPath, string>();
        string? transientFailure = null;
        RepoPath? currentProject = null;

        Solution? extractedSolution;
        using (var workspace = MSBuildWorkspace.Create(DesignTimeProperties))
        {
            workspace.LoadMetadataForReferencedProjects = false;
            workspace.SkipUnrecognizedProjects = true;
            workspace.RegisterWorkspaceFailedHandler(e =>
            {
                if (e.Diagnostic.Kind != WorkspaceDiagnosticKind.Failure)
                    return;
                if (LoadFailure.IsWarning(e.Diagnostic.Message))
                    return;
                if (_transientClassifier.IsTransient(e.Diagnostic.Message))
                {
                    Interlocked.CompareExchange(ref transientFailure, e.Diagnostic.Message, null);
                    return;
                }

                var matched = graph.Projects.FirstOrDefault(p => e.Diagnostic.Message.Contains(p.Path.Absolute, StringComparison.OrdinalIgnoreCase))?.Path
                    ?? currentProject;
                if (matched is { } failed)
                    failures.TryAdd(failed, e.Diagnostic.Message);
            });

            foreach (var project in toOpen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (workspace.CurrentSolution.Projects.Any(p => project.Path.Matches(p.FilePath)))
                    continue;
                currentProject = project.Path;
                try
                {
                    if (BlueprintEvaluator.TestOpenFault?.Invoke(project.Path.Absolute) is { } fault)
                        throw fault;
                    await workspace.OpenProjectAsync(project.Path.Absolute, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException or TimeoutException)
                {
                    if (e is TimeoutException || e is IOException || _transientClassifier.IsTransient(e.Message))
                        Interlocked.CompareExchange(ref transientFailure, e.Message, null);
                    else
                        failures.TryAdd(project.Path, e.Message);
                }
            }

            extractedSolution = workspace.CurrentSolution;
        }

        foreach (var (path, reason) in failures)
            extracted.Failures[path] = reason;
        extracted.TransientFailure = transientFailure;
        foreach (var roslynProject in extractedSolution.Projects)
        {
            if (roslynProject.FilePath is null)
                continue;
            var node = graph.Find(root.PathOf(roslynProject.FilePath));
            var bp = await _capture.CaptureAsync(root, extractedSolution, roslynProject, node, cancellationToken, extractionPaths).ConfigureAwait(false);
            var variantKey = CompilationBlueprint.VariantKey(
                CompilationBlueprint.StorePath(root, roslynProject.FilePath),
                bp?.Identity.TargetFramework ?? _capture.InferTargetFrameworkFromName(roslynProject.Name));
            extracted.ExpectedVariantPaths[variantKey] = node?.Path ?? root.PathOf(CompilationBlueprint.ResolvePath(root, CompilationBlueprint.StorePath(root, roslynProject.FilePath)));
            if (bp is not null)
                extracted.Projects.Add(bp);
            if (node is null)
                continue;
            if (File.Exists(node.AssetsFile.Absolute) && CompilationBlueprint.HashAssets(root, node.AssetsFile.Absolute) is { } hash)
                extracted.AssetsHashes[node.AssetsFile.Relative] = hash;
            extracted.KnownSources[variantKey] = [.. node.Sources.Select(s => s.Relative).Order(StringComparer.Ordinal)];
        }

        return extracted;
    }
}
