using Fuse.Graph;
using Fuse.Paths;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Decides whether a stored <see cref="CompilationBlueprint"/> may serve a project closure without extracting
///     again: coverage of every expected variant, and every entry's hash still matching this worktree's inputs. A
///     closure member with no restore output of its own is the zero-restore worktree case, decided through the
///     stored source root and the evaluated inputs instead.
/// </summary>
internal sealed class BlueprintReuseValidator
{
    /// <summary>
    ///     Returns a <see cref="CompilationBlueprint"/> covering <paramref name="projects"/> and their closures when
    ///     its compiler inputs still match this worktree's: the blueprint stored under the exact whole-graph key when
    ///     every project file of the repository is unchanged, otherwise the newest shared blueprint that still covers
    ///     and validates the closure alone. Null when neither serves the closure, so an entry a project file edit made
    ///     stale is never served.
    /// </summary>
    internal CompilationBlueprint? TryFindReusableBlueprint(RepoRoot root, RepoGraph graph, IReadOnlyCollection<ProjectNode> projects)
    {
        if (CompilationBlueprint.TryLoad(root, graph) is not { } exact)
            return TryFindPartialReusableBlueprint(root, graph, projects);
        var closure = ExpandClosure(graph, projects);
        var inputs = CompilationBlueprint.ComputeInputs(root, graph);
        return inputs is not null && EntriesValidate(root, graph, exact, closure, inputs.Value.InputHashes) ? exact : null;
    }

    /// <summary>
    ///     Returns the newest shared blueprint under <paramref name="root"/>'s state directory when its entries cover
    ///     <paramref name="projects"/> and their closures and still validate, whatever whole-graph key it was stored
    ///     under, or null. Only the closure's entries decide: a project file edited outside it, or an unrelated
    ///     project not restored in this worktree, changes no compiler input of the closure and so does not stop the
    ///     salvage.
    /// </summary>
    internal CompilationBlueprint? TryFindPartialReusableBlueprint(RepoRoot root, RepoGraph graph, IReadOnlyCollection<ProjectNode> projects)
    {
        if (CompilationBlueprint.TryReadLatest(root.SharedStateDirectory) is not { } latest)
            return null;
        var closure = ExpandClosure(graph, projects);
        if (CompilationBlueprint.ComputeInputs(root, graph) is not var (_, inputHashes))
            return null;
        return EntriesValidate(root, graph, latest, closure, inputHashes) ? latest : null;
    }

    internal List<ProjectNode> ExpandClosure(RepoGraph graph, IEnumerable<ProjectNode> projects)
    {
        var seen = new HashSet<RepoPath>();
        var list = new List<ProjectNode>();
        foreach (var root in projects)
        {
            foreach (var node in graph.ClosureOf(root))
            {
                if (seen.Add(node.Path))
                    list.Add(node);
            }
        }

        return list;
    }

    /// <summary>The (project path, target framework) variants <paramref name="closure"/> evaluates for: every framework a node names, and none for a node that names none.</summary>
    internal List<(string ProjectPath, string? TargetFramework)> ExpectedVariants(IEnumerable<ProjectNode> closure) =>
        [.. closure.SelectMany(node => node.TargetFrameworks.Select(framework => (node.Path.Relative, (string?)framework)))];

    /// <summary>
    ///     True when <paramref name="blueprint"/> covers <paramref name="closure"/> and every entry it would
    ///     serve still validates against <paramref name="inputs"/>. Coverage alone is not enough: a salvage
    ///     merge stores its blueprint under the current key while keeping the entries it did not capture,
    ///     so an entry one project file edit made stale can sit under a key that matches, and serving it
    ///     would answer from the pre-edit project. A closure member with no restore output of its own is
    ///     the zero-restore worktree case, whose entry hash names the missing assets; there coverage, which
    ///     judges the assets through the stored source root, decides them, and the project files and imports
    ///     the worktree itself evaluated are compared with the stored input hashes instead.
    /// </summary>
    internal bool EntriesValidate(RepoRoot root, RepoGraph graph, CompilationBlueprint blueprint, List<ProjectNode> closure, IReadOnlyDictionary<string, string>? inputs) =>
        blueprint.Covers(root, closure, allowZeroRestore: true, expectedVariants: ExpectedVariants(closure))
        && (closure.Any(p => !File.Exists(p.AssetsFile.Absolute))
            ? UnrestoredClosureInputsMatch(blueprint, closure, inputs)
            : MissingOrStaleProjects(root, graph, blueprint, closure, inputs).Count == 0);

    /// <summary>
    ///     True when every project file, import and analyzer configuration file <paramref name="closure"/> evaluates
    ///     still hashes to what <paramref name="blueprint"/> stored for it. It decides a closure that holds an
    ///     unrestored project, whose entry hashes taken here would name its missing restore output: the restore
    ///     outputs the load serves come from the blueprint's source root, which
    ///     <see cref="CompilationBlueprint.Covers"/> already validated, so only the evaluated inputs are compared.
    /// </summary>
    private bool UnrestoredClosureInputsMatch(CompilationBlueprint blueprint, List<ProjectNode> closure, IReadOnlyDictionary<string, string>? inputs)
    {
        if (inputs is null)
            return false;
        foreach (var node in closure)
        {
            foreach (var input in node.EvaluationInputs.Concat(node.AnalyzerConfigFiles))
            {
                var current = inputs.TryGetValue(input.Relative, out var known)
                    ? known
                    : File.Exists(input.Absolute) ? BlueprintFiles.HashFile(input.Absolute) : "missing";
                if (!blueprint.InputHashes.TryGetValue(input.Relative, out var stored) || !string.Equals(stored, current, StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     The projects of <paramref name="closure"/> whose per-project blueprint entry in <paramref name="cached"/>
    ///     is missing or no longer validates. Coverage is keyed by variant, then each variant's entry hash is
    ///     recomputed from <paramref name="inputs"/> (the whole-graph hashes the caller already computed, with the
    ///     restore output taken from its stamp cache): a project whose own file, an import, a configuration file,
    ///     its restore output, or a referenced project's file changed re-evaluates, and no other project does, so
    ///     editing one project file costs only the affected entries. A blueprint whose entries carry no hash (one
    ///     written before entry hashes) validates nothing and re-evaluates its whole closure once. Merge keeps the
    ///     variants a later extraction did not capture, so a stale entry re-extracts its project without losing
    ///     the other target frameworks.
    /// </summary>
    internal List<ProjectNode> MissingOrStaleProjects(RepoRoot root, RepoGraph graph, CompilationBlueprint? cached, List<ProjectNode> closure, IReadOnlyDictionary<string, string>? inputs)
    {
        if (cached is null)
            return closure;
        var coveredVariants = cached.Projects
            .GroupBy(p => p.Identity.ProjectPath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new HashSet<string>(g.Select(p => CompilationBlueprint.VariantKey(p.Identity.ProjectPath, p.Identity.TargetFramework)), StringComparer.Ordinal), StringComparer.Ordinal);
        var coveredPaths = new HashSet<string>(coveredVariants.Keys, StringComparer.Ordinal);
        var expectedByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (projectPath, targetFramework) in ExpectedVariants(closure))
        {
            if (!expectedByPath.TryGetValue(projectPath, out var keys))
                expectedByPath[projectPath] = keys = new HashSet<string>(StringComparer.Ordinal);
            keys.Add(CompilationBlueprint.VariantKey(projectPath, targetFramework));
        }

        var stale = new List<ProjectNode>();
        foreach (var node in closure)
        {
            var relative = node.Path.Relative;
            if (!coveredPaths.Contains(relative)
                || (expectedByPath.TryGetValue(relative, out var expectedKeys) && !expectedKeys.IsSubsetOf(coveredVariants[relative])))
            {
                stale.Add(node);
                continue;
            }

            var variantsToCheck = expectedByPath.TryGetValue(relative, out var expected) ? expected : coveredVariants[relative];
            var entryStale = variantsToCheck.Any(variant =>
            {
                if (!cached.EntryHashes.TryGetValue(variant, out var storedHash))
                    return true;
                var separator = variant.IndexOf('|');
                var targetFramework = separator >= 0 && separator + 1 < variant.Length ? variant[(separator + 1)..] : null;
                var current = CompilationBlueprint.EntryHash(root, graph, node, targetFramework, inputs);
                return !string.Equals(current, storedHash, StringComparison.Ordinal);
            });
            if (entryStale)
                stale.Add(node);
        }

        return ExpandClosureFromList(stale, closure);
    }

    private List<ProjectNode> ExpandClosureFromList(List<ProjectNode> subset, List<ProjectNode> all)
    {
        if (subset.Count == 0)
            return [];
        var wanted = new HashSet<RepoPath>(subset.Select(p => p.Path));
        return [.. all.Where(p => wanted.Contains(p.Path))];
    }
}
