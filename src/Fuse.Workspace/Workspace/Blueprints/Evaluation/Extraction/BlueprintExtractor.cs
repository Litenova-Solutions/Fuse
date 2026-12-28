using System.Collections.Concurrent;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Returns a valid <see cref="CompilationBlueprint"/> covering the requested projects and their closures from
///     the shared cache when one validates, or extracts the missing projects ephemerally under one lock per shared
///     state directory and updates the cache. An extraction that ran while a caller waited may already cover the
///     closure, so the cache is re-read after the lock and only what is still missing is extracted. A small set
///     opens sequentially in one workspace; a large one opens disjoint shares in bounded parallel workspaces.
/// </summary>
internal sealed class BlueprintExtractor
{
    /// <summary>
    ///     One extraction lock per shared state directory. Concurrent extractions for the same cache would run
    ///     duplicate MSBuild sessions over the same projects and contend on MSBuild's in-process state, so each
    ///     extraction waits here and re-reads the cache after it acquires the lock, extracting only what is still
    ///     missing instead of repeating the extraction it waited for. One entry per directory seen, never removed.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _extractionLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly BlueprintReuseValidator _validator;
    private readonly BlueprintExtractionRunner _runner;

    public BlueprintExtractor(BlueprintReuseValidator validator, BlueprintExtractionRunner runner)
    {
        _validator = validator;
        _runner = runner;
    }

    /// <summary>
    ///     Returns a valid <see cref="CompilationBlueprint"/> covering <paramref name="projects"/> and their closures
    ///     from the shared cache when available, or extracts missing projects ephemerally and updates the cache.
    /// </summary>
    internal async Task<BlueprintEvaluator.ExtractionOutcome> EnsureProjectsAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyCollection<ProjectNode> projects,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var closure = _validator.ExpandClosure(graph, projects);
        var inputs = CompilationBlueprint.ComputeInputs(root, graph);
        if (TryReadValid(root, inputs) is { } hit && _validator.EntriesValidate(root, graph, hit, closure, inputs?.InputHashes))
            return new BlueprintEvaluator.ExtractionOutcome(hit, new Dictionary<RepoPath, string>());

        var extraction = _extractionLocks.GetOrAdd(root.SharedStateDirectory, _ => new SemaphoreSlim(1, 1));
        await extraction.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // An extraction that ran while this call waited may have covered the closure already.
            var cached = TryReadValid(root, inputs);
            if (cached is not null && _validator.EntriesValidate(root, graph, cached, closure, inputs?.InputHashes))
                return new BlueprintEvaluator.ExtractionOutcome(cached, new Dictionary<RepoPath, string>());

            // Only evaluate projects whose per-project blueprint entry no longer validates: the entry under
            // the current whole-graph key when there is one, otherwise the newest stored blueprint as the
            // salvage base, whose still-valid entries are kept and merged under the new key.
            var salvage = cached ?? CompilationBlueprint.TryReadLatest(root.SharedStateDirectory);
            var toExtract = _validator.MissingOrStaleProjects(root, graph, salvage, closure, inputs?.InputHashes);
            var unrestored = toExtract.Where(p => !File.Exists(p.AssetsFile.Absolute)).Select(p => p.Path.Relative).Distinct(StringComparer.Ordinal).ToList();
            if (unrestored.Count > 0)
                throw RestoreNeeded(unrestored);

            var started = Environment.TickCount64;
            var outcome = await _runner.ExtractAsync(root, graph, toExtract, salvage, inputs, cancellationToken).ConfigureAwait(false);
            outcome = await RetryTransientAsync(root, graph, toExtract, outcome, inputs, log, cancellationToken).ConfigureAwait(false);
            if (outcome.Blueprint is not null && outcome.Failures.Count == 0 && outcome.TransientFailure is null && outcome.MissingVariantPaths is not { Count: > 0 } && inputs is not null)
            {
                if (outcome.Blueprint.TryWrite(CompilationBlueprint.FileFor(root.SharedStateDirectory, outcome.Blueprint.Key)))
                    CompilationBlueprint.Prune(root.SharedStateDirectory);
            }
            log($"blueprint evaluated {toExtract.Count} project(s) in {Environment.TickCount64 - started} ms ({outcome.Failures.Count} failed)");
            return outcome;
        }
        finally
        {
            extraction.Release();
        }
    }

    /// <summary>
    ///     Extracts again the projects a transient host failure kept out of <paramref name="outcome"/>, once, with a
    ///     fresh workspace and so a fresh BuildHost. A transient report with every project captured anyway clears
    ///     without extracting again. The retry merges into the first attempt's blueprint; a transient failure the
    ///     retry also hits stays on the outcome for the caller to answer without recording.
    /// </summary>
    private async Task<BlueprintEvaluator.ExtractionOutcome> RetryTransientAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> attempted,
        BlueprintEvaluator.ExtractionOutcome outcome,
        (string Key, Dictionary<string, string> InputHashes)? inputs,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var missingVariants = outcome.MissingVariantPaths is { } missing ? new HashSet<RepoPath>(missing) : [];
        if (outcome.TransientFailure is null && missingVariants.Count == 0)
            return outcome;
        // A project whose one target framework was captured counts as captured only for that variant: a
        // variant the extraction opened but did not capture retries the whole project, so the retry can
        // capture the rest alongside the one it has.
        var captured = outcome.Blueprint?.Projects.Select(p => p.Identity.ProjectPath).ToHashSet(StringComparer.Ordinal) ?? [];
        var retry = attempted.Where(p => (!captured.Contains(p.Path.Relative) || missingVariants.Contains(p.Path)) && !outcome.Failures.ContainsKey(p.Path)).ToList();
        if (retry.Count == 0)
            return outcome with { TransientFailure = null };
        cancellationToken.ThrowIfCancellationRequested();
        log($"blueprint extraction hit a transient failure, retrying {retry.Count} project(s): {FirstLine(outcome.TransientFailure ?? "a variant was not captured")}");
        var second = await _runner.ExtractAsync(root, graph, retry, outcome.Blueprint, inputs, cancellationToken).ConfigureAwait(false);
        var failures = new Dictionary<RepoPath, string>(outcome.Failures);
        foreach (var (failedPath, reason) in second.Failures)
            failures[failedPath] = reason;
        return new BlueprintEvaluator.ExtractionOutcome(second.Blueprint ?? outcome.Blueprint, failures, second.TransientFailure, second.MissingVariantPaths);
    }

    /// <summary>Returns the shared cache's blueprint when its key and input hashes match <paramref name="inputs"/>, or null.</summary>
    private CompilationBlueprint? TryReadValid(
        RepoRoot root,
        (string Key, Dictionary<string, string> InputHashes)? inputs)
    {
        if (inputs is not var (key, inputHashes))
            return null;
        var candidate = CompilationBlueprint.TryReadFile(CompilationBlueprint.FileFor(root.SharedStateDirectory, key));
        return candidate is not null && candidate.MatchesInputs(key, inputHashes) ? candidate : null;
    }

    private FuseException RestoreNeeded(List<string> unrestored) =>
    new(
        ErrorCode.RestoreNeeded,
        $"restore needed: run `dotnet restore {unrestored[0]}`{(unrestored.Count > 1 ? " and the same for each project listed" : "")} ({string.Join(", ", unrestored.Take(3))}{(unrestored.Count > 3 ? ", ..." : "")} not restored)");

    private string FirstLine(string message)
    {
        var end = message.IndexOfAny(['\r', '\n']);
        return end < 0 ? message : message[..end];
    }
}
