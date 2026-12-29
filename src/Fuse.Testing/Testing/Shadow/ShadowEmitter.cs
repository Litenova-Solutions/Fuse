using System.Diagnostics;
using System.Security.Cryptography;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Testing.Model;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Testing.Shadow;

/// <summary>
///     Prepares a shadow run of a test assembly: copies the test project's last build output into a shadow directory and
///     overwrites the assemblies whose sources changed, or whose copy there is not their project's last build, with ones
///     emitted from the warm compilations.
/// </summary>
/// <remarks>
///     <para>
///         A shadow run is prepared only when no project file, import, resource or content file in the involved project
///         directories has a timestamp newer than the build output (freshness is judged by timestamps, not content).
///         Otherwise <see cref="PrepareAsync"/> returns <see cref="RunMode.Build"/> and the client runs <c>dotnet test</c>
///         on the project, which builds it with MSBuild.
///     </para>
///     <para>
///         One emitter serves one plan, bound to the generation that plan pinned. Emitters share one state: the
///         emitted images in an <see cref="EmitCache"/>, and each shadow file an emitter wrote, up to a limit for
///         each map the state keeps, so an image that is already in place is not written again and the copy
///         from build output never overwrites a file it is about to emit. The state also remembers what a kept
///         dependent's referenced projects declared when its image was written, so the image is kept only while
///         they declare the same. Each plan holds the copy it writes until its preparation ends, so plans that
///         prepare at the same time write copies of their own. A copy a plan answered with is kept after its
///         preparation ends, while a plan that was already under way could still take it for its own answer and
///         no run has held it since; a later plan that starts after it may use it again, and an older copy goes
///         only at such a plan, once no run holds it and a run has held it since it was answered with.
///     </para>
///     <para>
///         A test run holds the copy it runs from until it ends, and a plan never writes a copy a run holds: it prepares a
///         new one instead (<see cref="ShadowCopyAllocator"/>). So the runs of several clients run at once, each from its own copy,
///         and none of them holds a file in the repository's build output open.
///     </para>
/// </remarks>
internal sealed class ShadowEmitter
{
    /// <summary>The most shadow files whose written bytes are remembered; past it the file written longest ago goes.</summary>
    internal const int MaxWrittenEntries = 512;

    /// <summary>The most dependents whose declaration fingerprints are remembered; past it the dependent written longest ago goes.</summary>
    internal const int MaxFingerprintEntries = 128;

    private readonly RepoWorkspace _workspace;
    private readonly RepoRoot _root;
    private readonly ShadowEmitCaches _shared;
    private readonly Solution? _baseline;

    /// <summary>The copies this plan claims while it prepares its shadow runs, released when its preparation ends.</summary>
    private readonly ShadowCopyAllocator _allocator;

    /// <summary>The declaration fingerprints this plan compares its kept dependents against.</summary>
    private readonly ShadowDeclarationFingerprints _fingerprints;

    public ShadowEmitter(RepoWorkspace workspace)
        : this(workspace, (Solution?)null, new ShadowEmitCaches())
    {
    }

    /// <summary>An emitter over <paramref name="shared"/> state whose declarations compare against the workspace's baseline.</summary>
    internal ShadowEmitter(RepoWorkspace workspace, ShadowEmitCaches shared)
        : this(workspace, (Solution?)null, shared)
    {
    }

    /// <summary>An emitter for one plan: it compares declarations against <paramref name="generation"/>'s baseline and shares <paramref name="shared"/> with the planner's other plans.</summary>
    internal ShadowEmitter(RepoWorkspace workspace, Generation generation, ShadowEmitCaches shared)
        : this(workspace, generation.Baseline, shared)
    {
    }

    private ShadowEmitter(RepoWorkspace workspace, Solution? baseline, ShadowEmitCaches shared)
    {
        _workspace = workspace;
        _root = workspace.Root;
        _baseline = baseline;
        _shared = shared;
        _allocator = new ShadowCopyAllocator(shared);
        _fingerprints = new ShadowDeclarationFingerprints(workspace, baseline, shared);
    }

    /// <summary>Releases the copies this plan held while it prepared them, so a later plan may write them again.</summary>
    internal void ReleaseCopies() => _allocator.ReleaseCopies();

    /// <summary>How many assemblies were emitted since the engine started, as opposed to taken from the cache.</summary>
    public int Emits => _shared.Cache.Emits;

    /// <summary>How many shadow files' written bytes are remembered.</summary>
    public int KeptWritten => _shared.Written.Count;

    /// <summary>How many dependents' declaration fingerprints are remembered.</summary>
    public int KeptFingerprints => _shared.Fingerprints.Count;

    /// <summary>Outcome of preparing a shadow run, including the closure projects and any newly or cached emitted images.</summary>
    internal sealed record PreparationResult(
        RunMode Mode,
        IReadOnlyList<Project> Closure,
        IReadOnlyDictionary<ProjectId, (EmittedImage Image, string PeHash, string PdbHash)> Emitted);

    /// <summary>Returns a shadow run of the prepared test assembly, or a build with MSBuild when a shadow run is not safe.</summary>
    /// <param name="testProject">The Roslyn project for one target framework of the test project, from the plan's generation.</param>
    /// <param name="graph">The project graph of the plan's generation.</param>
    /// <param name="log">Receives the reason when a shadow run is refused.</param>
    /// <param name="emitting">Runs while assemblies are emitted and written, so the caller can tell the emit from the rest.</param>
    /// <param name="cancellationToken">Cancels emitting.</param>
    public async Task<RunMode> PrepareAsync(Project testProject, RepoGraph graph, Action<string> log, Stopwatch emitting, CancellationToken cancellationToken)
    {
        var result = await PrepareDetailedAsync(testProject, graph, log, emitting, cancellationToken).ConfigureAwait(false);
        return result.Mode;
    }

    /// <summary>Prepares a shadow run and returns its mode alongside the closure and emitted images with SHA-256 hashes.</summary>
    internal async Task<PreparationResult> PrepareDetailedAsync(Project testProject, RepoGraph graph, Action<string> log, Stopwatch emitting, CancellationToken cancellationToken)
    {
        var solution = testProject.Solution;
        var testOutput = testProject.OutputFilePath;
        if (testOutput is null || !File.Exists(testOutput))
        {
            log($"{testProject.Name}: no build output yet");
            return new PreparationResult(new RunMode.Build(), [], new Dictionary<ProjectId, (EmittedImage, string, string)>());
        }

        // Every project the test assembly loads, with the build output it would be copied from.
        var (closure, refusal) = TryClosure(testProject, graph);
        if (refusal is not null)
        {
            log(refusal);
            return new PreparationResult(new RunMode.Build(), closure, new Dictionary<ProjectId, (EmittedImage, string, string)>());
        }

        // Two variants of one project in the closure mean two builds stand where the test project loads one;
        // the choice of which one emits is logged, so a wrong one can be told from the engine log.
        foreach (var group in closure.GroupBy(p => p.FilePath ?? p.Id.ToString(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            log($"test plan: {testProject.Name} closure holds {group.Count()} variants of {Path.GetFileName(group.Key)}: {string.Join(", ", group.Select(p => p.Name).Order(StringComparer.Ordinal))}");
        var testOutputDirectory = Path.GetDirectoryName(testOutput) ?? throw new InvalidOperationException("test output path has no directory.");
        var stale = new HashSet<ProjectId>();
        foreach (var project in closure)
        {
            if (project.OutputFilePath is null || !File.Exists(project.OutputFilePath))
            {
                log($"{project.Name}: no build output yet");
                return new PreparationResult(new RunMode.Build(), closure, new Dictionary<ProjectId, (EmittedImage, string, string)>());
            }

            var built = File.GetLastWriteTimeUtc(project.OutputFilePath);
            var node = project.FilePath is null ? null : graph.Find(_root.PathOf(project.FilePath));
            if (node is null)
                return new PreparationResult(new RunMode.Build(), closure, new Dictionary<ProjectId, (EmittedImage, string, string)>());
            if (node.EvaluationInputs.Any(i => File.Exists(i.Absolute) && File.GetLastWriteTimeUtc(i.Absolute) > built))
            {
                log($"{project.Name}: project file changed since the last build");
                return new PreparationResult(new RunMode.Build(), closure, new Dictionary<ProjectId, (EmittedImage, string, string)>());
            }

            var (sourcesNewer, otherNewer) = ShadowBuildFreshness.Freshness(node, built);
            if (otherNewer is not null)
            {
                log($"{project.Name}: {_root.PathOf(otherNewer).Relative} changed since the last build");
                return new PreparationResult(new RunMode.Build(), closure, new Dictionary<ProjectId, (EmittedImage, string, string)>());
            }

            // The shadow starts as a copy of the test project's output, which can hold an older build of a project that
            // was built on its own since; that copy is replaced with one emitted from the working tree.
            if (sourcesNewer || (project.Id != testProject.Id && !ShadowBuildFreshness.HoldsBuildOf(testOutputDirectory, project.OutputFilePath)))
                stale.Add(project.Id);
        }

        // A stale assembly's dependents inside the closure are re-emitted too, so none of them binds to a member that
        // moved, unless the assemblies they depend on declare the same as HEAD: their images would not change, so the
        // ones already in the shadow folder are kept.
        var emit = new HashSet<ProjectId>(stale);
        var declares = new Dictionary<ProjectId, bool>();
        bool grew;
        do
        {
            grew = false;
            foreach (var project in closure)
            {
                if (emit.Contains(project.Id))
                    continue;
                foreach (var reference in project.ProjectReferences.Where(r => emit.Contains(r.ProjectId)))
                {
                    if (!declares.TryGetValue(reference.ProjectId, out var changed))
                    {
                        changed = true;
                        if (solution.GetProject(reference.ProjectId) is { } referenced)
                            changed = await _fingerprints.DeclaresChangeAsync(referenced, cancellationToken).ConfigureAwait(false);
                        declares[reference.ProjectId] = changed;
                    }

                    if (changed)
                    {
                        grew = emit.Add(project.Id);
                        break;
                    }
                }
            }
        }
        while (grew);

        var shadow = _allocator.HoldCopy(Path.Combine(_root.StateDirectory, "shadow", $"{testProject.Name.Replace('(', '-').Replace(")", "")}"), log);
        // A kept dependent is emitted again when the shadow folder does not already hold the image this emitter wrote,
        // as on a fresh copy: the build output it would be copied from can predate HEAD. It is also emitted again when a
        // referenced project declares differently than when the kept image was written, even while it declares the same
        // as HEAD: the kept image was compiled against an intermediate state.
        var current = new Dictionary<ProjectId, string?>();
        var skipped = new List<Project>();
        foreach (var project in closure)
        {
            if (emit.Contains(project.Id))
                continue;
            var dependedOn = project.ProjectReferences.Select(r => r.ProjectId).Where(emit.Contains).ToList();
            if (dependedOn.Count == 0 || dependedOn.Any(id => !declares.TryGetValue(id, out var changed) || changed))
                continue;
            var kept = Path.Combine(shadow, ShadowVariantResolver.OutputFileName(project));
            if (HoldsWritten(kept) && HoldsWritten(Path.ChangeExtension(kept, ".pdb"))
                && await _fingerprints.FingerprintsMatchAsync(project, dependedOn, solution, current, cancellationToken).ConfigureAwait(false))
                skipped.Add(project);
            else
                emit.Add(project.Id);
        }

        foreach (var project in skipped)
        {
            var names = project.ProjectReferences
                .Where(r => emit.Contains(r.ProjectId) && declares.TryGetValue(r.ProjectId, out var changed) && !changed)
                .Select(r => solution.GetProject(r.ProjectId)?.Name)
                .OfType<string>()
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            if (names.Count > 0)
                log($"test plan: {project.Name}: not emitting {project.Name} again; {string.Join(", ", names)} {(names.Count == 1 ? "compiles" : "compile")} to the same declarations as HEAD");
        }

        // Two variants writing the same shadow file overwrite each other, and the loser can be a build for
        // another framework, which then crashes at runtime. When the closure holds two, no shadow run matches the
        // build, and the project builds with MSBuild instead.
        var outputs = emit.Select(id => ShadowVariantResolver.ProjectFor(solution, id)).Concat(skipped).ToList();
        if (outputs.GroupBy(p => ShadowVariantResolver.OutputFileName(p), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } collision)
        {
            log($"{testProject.Name}: two variants share the shadow file {collision.Key}; building with MSBuild");
            return new PreparationResult(new RunMode.Build(), closure, new Dictionary<ProjectId, (EmittedImage, string, string)>());
        }

        var targets = emit.Select(id => Path.Combine(shadow, ShadowVariantResolver.OutputFileName(ShadowVariantResolver.ProjectFor(solution, id)))).ToList();
        var keptTargets = skipped.Select(p => Path.Combine(shadow, ShadowVariantResolver.OutputFileName(p))).ToList();
        // The files about to be emitted are not copied first: the copy would only be overwritten, and when the emitted
        // image is already in place, it would make the image be written again. The kept images are not copied either.
        ShadowFileMirror.Mirror(testOutputDirectory, shadow, [.. targets, .. targets.Select(t => Path.ChangeExtension(t, ".pdb")), .. keptTargets, .. keptTargets.Select(t => Path.ChangeExtension(t, ".pdb"))]);
        var emittedImages = new Dictionary<ProjectId, (EmittedImage Image, string PeHash, string PdbHash)>();
        foreach (var id in emit)
        {
            var project = ShadowVariantResolver.ProjectFor(solution, id);
            emitting.Start();
            try
            {
                var (image, peHash, pdbHash) = await _shared.Cache.GetWithHashesAsync(project, cancellationToken).ConfigureAwait(false);
                if (image is null)
                {
                    log($"{project.Name}: does not compile; building with MSBuild to report the errors");
                    return new PreparationResult(new RunMode.Build(), closure, emittedImages);
                }

                emittedImages[id] = (image, peHash, pdbHash);
                var target = Path.Combine(shadow, ShadowVariantResolver.OutputFileName(project));
                await WriteAsync(target, image.Pe, cancellationToken).ConfigureAwait(false);
                await WriteAsync(Path.ChangeExtension(target, ".pdb"), image.Pdb, cancellationToken).ConfigureAwait(false);
                await _fingerprints.RecordFingerprintsAsync(project, solution, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                emitting.Stop();
            }
        }

        return new PreparationResult(new RunMode.Shadow(Path.Combine(shadow, Path.GetFileName(testOutput))), closure, emittedImages);
    }

    /// <summary>Whether an emitter wrote <paramref name="path"/> and the file still holds those bytes.</summary>
    private bool HoldsWritten(string path)
    {
        if (!_shared.Written.TryGetValue(path, out var written))
            return false;
        var file = new FileInfo(path);
        return file.Exists && file.Length == written.Length && file.LastWriteTimeUtc == written.WrittenUtc;
    }

    /// <summary>
    ///     Writes <paramref name="bytes"/> to a shadow file, unless an emitter already wrote the same content hash there
    ///     and the file still has the length and time it had after. The bytes go to a temporary file first, which is
    ///     moved over the target, so a hardlink there is replaced instead of written through into build output.
    /// </summary>
    private async Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var contentHash = SHA256.HashData(bytes);
        var file = new FileInfo(path);
        if (_shared.Written.TryGetValue(path, out var written)
            && written.ContentHash.AsSpan().SequenceEqual(contentHash)
            && file.Exists && file.Length == written.Length && file.LastWriteTimeUtc == written.WrittenUtc)
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("shadow file path has no directory."));
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            ShadowFileMirror.MoveOver(temp, path);
        }
        finally
        {
            ShadowCopyAllocator.TryDelete(temp);
        }

        file.Refresh();
        lock (_shared.WrittenGate)
        {
            _shared.Written[path] = new ShadowWritten(contentHash, file.Length, file.LastWriteTimeUtc);
            _shared.WrittenOrder.Remove(path);
            _shared.WrittenOrder.Add(path);
            while (_shared.Written.Count > MaxWrittenEntries && _shared.WrittenOrder.Count > 0)
            {
                var oldest = _shared.WrittenOrder[0];
                _shared.WrittenOrder.RemoveAt(0);
                _shared.Written.TryRemove(oldest, out _);
            }
        }
    }

    /// <summary>
    ///     Every project <paramref name="project"/>'s assembly loads, through its project references and through
    ///     the references the graph names that this view supplies by a summary instead: a summarized reference is
    ///     no project reference in the view, but the test assembly still loads that project's build output, so
    ///     its freshness and its emitted image are the shadow's business as much as a live reference's are.
    ///     Without this, a non-C# file changed in a library the view supplies by summary was never judged
    ///     stale, and the plan ran from the build output the change had already left behind.
    /// </summary>
    /// <returns>The closure, or the reason a shadow run is refused when no single variant of a referenced project can be named.</returns>
    private (List<Project> Projects, string? Refusal) TryClosure(Project project, RepoGraph graph)
    {
        var seen = new HashSet<ProjectId>();
        var projects = new List<Project>();
        var stack = new Stack<Project>([project]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current.Id))
                continue;
            projects.Add(current);
            foreach (var reference in current.ProjectReferences)
            {
                if (current.Solution.GetProject(reference.ProjectId) is { } referenced)
                    stack.Push(referenced);
            }

            if (current.FilePath is null || graph.Find(_root.PathOf(current.FilePath)) is not { } node)
                continue;
            foreach (var referencePath in node.References)
            {
                if (graph.Find(referencePath) is not { } referencedNode)
                    continue;
                var candidates = RepoWorkspace.ProjectsFor(current.Solution, referencedNode).ToList();
                if (candidates.Count == 0)
                    continue;
                // One project per target framework of the referenced project stands in the solution; the one
                // this project loads is the one built for the same framework folder of build output.
                var folder = ShadowVariantResolver.FrameworkFolder(current);
                var loaded = folder is null
                    ? candidates
                    : candidates.Where(c => string.Equals(ShadowVariantResolver.FrameworkFolder(c), folder, StringComparison.OrdinalIgnoreCase)).ToList();
                if (loaded.Count == 0)
                {
                    // The referenced project builds for no such folder: MSBuild loads its nearest compatible
                    // build, so the shadow emits that variant. When no single variant can be named, no shadow
                    // run matches the build, and the project builds with MSBuild instead.
                    if (ShadowVariantResolver.NearestVariant(folder, candidates) is not { } nearest)
                        return ([], $"{referencedNode.Name}: none of its builds loads in the {folder} output; building with MSBuild");
                    loaded = [nearest];
                }

                foreach (var referenced in loaded)
                    stack.Push(referenced);
            }
        }

        return (projects, null);
    }
}
