using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Inspection.Partition;

/// <summary>
///     Builds the type-and-file dependency graph of <c>fuse partition</c> and cuts it into conflict-free waves:
///     strongly connected components of the file-coupling graph are condensed into a DAG, shared contract files
///     are lifted into Wave 0, the remaining components are layered into topological generations, and each
///     generation is bin-packed greedily into at most the asked number of balanced worker slices.
/// </summary>
internal static class WavePartitioner
{
    /// <summary>The least parallel worker slices per wave <c>fuse partition --workers</c> takes.</summary>
    internal const int MinWorkers = 1;

    /// <summary>The most parallel worker slices per wave <c>fuse partition --workers</c> takes.</summary>
    internal const int MaxWorkers = 64;

    /// <summary>The name of the guarded rule every shared contract path is frozen under in the guards lines.</summary>
    internal const string ContractsGuardName = "contracts";

    /// <summary>The session name of the Wave 0 contracts slice.</summary>
    internal const string ContractsSliceName = "w0-contracts";

    /// <summary>
    ///     One C# file in the type-and-file dependency graph: the file, the project that owns it, whether it
    ///     declares a contract type, and the files whose declared types it references.
    /// </summary>
    /// <param name="Path">Repository-relative file path with forward slashes.</param>
    /// <param name="Project">The owning project name, or null when no project owns the file.</param>
    /// <param name="DeclaresContract">True when the file declares an interface, a record, a DTO-named type, or an abstract base class.</param>
    /// <param name="References">Repository-relative paths of the files this file references a declared type from.</param>
    internal sealed record FileNode(string Path, string? Project = null, bool DeclaresContract = false, string[]? References = null)
    {
        /// <summary>Repository-relative paths of the files this file references.</summary>
        public string[] References { get; init; } = References ?? [];
    }

    /// <summary>
    ///     Partitions <paramref name="files"/> into conflict-free waves and worker slices. A file that declares a
    ///     contract type and is referenced from at least two other components is a shared contract and joins
    ///     Wave 0; every other file joins the topological generation its dependencies allow, and each generation
    ///     is packed into at most <paramref name="workers"/> slices. The result is deterministic for any input
    ///     order: paths compare ordinally and ties break on the first path of a component.
    /// </summary>
    /// <param name="files">The files to partition, with the files each one references.</param>
    /// <param name="workers">Maximum parallel worker slices per wave (1 to 64).</param>
    /// <returns>The waves, slices, and the sessions and guards lines for the plan.</returns>
    public static PartitionPlan Build(IReadOnlyList<FileNode> files, int workers)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (workers < MinWorkers || workers > MaxWorkers)
            throw new ArgumentOutOfRangeException(nameof(workers), workers, $"workers must be between {MinWorkers} and {MaxWorkers}");

        var nodes = NormalizedNodes(files);
        var paths = nodes.Keys.OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var references = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var referrers = paths.ToDictionary(path => path, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var edges = nodes[path].References
                .Select(NormalizePath)
                .Where(reference => reference.Length > 0 && reference != path && nodes.ContainsKey(reference))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(reference => reference, StringComparer.Ordinal)
                .ToArray();
            references[path] = edges;
            foreach (var edge in edges)
                referrers[edge].Add(path);
        }

        var shared = SharedContracts(paths, nodes, references, referrers);
        var remaining = paths.Where(path => !shared.Contains(path)).ToArray();
        var waves = new List<PartitionWave>();
        if (shared.Count > 0)
            waves.Add(new PartitionWave(0, PartitionWave.ContractsRole, [Slice(ContractsSliceName, shared, nodes)]));

        var generations = Generations(remaining, references);
        var waveNumber = shared.Count > 0 ? 1 : 0;
        foreach (var generation in generations)
        {
            waves.Add(new PartitionWave(
                waveNumber,
                PartitionWave.ParallelRole,
                BinPack(generation, workers, waveNumber, nodes)));
            waveNumber++;
        }

        var sessions = waves
            .SelectMany(wave => wave.Partitions)
            .SelectMany(slice => slice.Patterns.Select(pattern => $"{slice.Name}\t{pattern}"))
            .ToArray();
        var guards = shared.Select(path => $"{ContractsGuardName}\t{path}").ToArray();
        var sliceCount = waves.Sum(wave => wave.Partitions.Length);
        return new PartitionPlan(
            $"{paths.Length} file(s) partitioned into {waves.Count} wave(s), {sliceCount} worker slice(s), {shared.Count} shared contract(s)",
            paths.Length,
            [.. shared],
            [.. waves],
            sessions,
            guards);
    }

    private static Dictionary<string, FileNode> NormalizedNodes(IReadOnlyList<FileNode> files)
    {
        var nodes = new Dictionary<string, FileNode>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Path))
                continue;
            var path = NormalizePath(file.Path);
            if (!nodes.TryGetValue(path, out var existing))
            {
                nodes[path] = file with { References = [.. file.References] };
                continue;
            }

            // A repeated path merges, so a duplicated listing partitions as one file either way round.
            var project = existing.Project is null ? file.Project
                : file.Project is null ? existing.Project
                : string.CompareOrdinal(existing.Project, file.Project) <= 0 ? existing.Project : file.Project;
            nodes[path] = existing with
            {
                Project = project,
                DeclaresContract = existing.DeclaresContract || file.DeclaresContract,
                References = [.. existing.References.Concat(file.References)],
            };
        }

        return nodes;
    }

    private static string NormalizePath(string path) => path.Trim().Replace('\\', '/');

    /// <summary>
    ///     The shared contracts among <paramref name="paths"/>: files that declare a contract type and are
    ///     referenced from at least two other strongly connected components, which is at least two clusters.
    /// </summary>
    private static SortedSet<string> SharedContracts(
        IReadOnlyList<string> paths,
        Dictionary<string, FileNode> nodes,
        IReadOnlyDictionary<string, string[]> references,
        Dictionary<string, List<string>> referrers)
    {
        var components = Components(paths, references, referrers);
        var componentOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < components.Count; i++)
            foreach (var path in components[i])
                componentOf[path] = i;

        var shared = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!nodes[path].DeclaresContract)
                continue;
            var referrerComponents = referrers[path]
                .Select(referrer => componentOf[referrer])
                .Where(component => component != componentOf[path])
                .Distinct()
                .Count();
            if (referrerComponents >= 2)
                shared.Add(path);
        }

        return shared;
    }

    /// <summary>One worker slice owning exactly <paramref name="files"/>, sorted, with its projects and patterns.</summary>
    private static WorkerPartition Slice(string name, IEnumerable<string> files, IReadOnlyDictionary<string, FileNode> nodes)
    {
        var owned = files.Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var projects = owned
            .Select(path => nodes[path].Project)
            .Where(project => !string.IsNullOrWhiteSpace(project))
            .Select(project => project!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(project => project, StringComparer.Ordinal)
            .ToArray();
        return new WorkerPartition(name, projects, owned, [.. owned]);
    }

    /// <summary>
    ///     Greedy balanced bin-packing of one generation: components go largest first, each to the slice holding
    ///     the fewest files (creating a slice while fewer than <paramref name="workers"/> exist), so no slice
    ///     exceeds the balance the greedy assignment achieves and a component is never split across slices.
    /// </summary>
    private static WorkerPartition[] BinPack(
        IReadOnlyList<string[]> components,
        int workers,
        int wave,
        IReadOnlyDictionary<string, FileNode> nodes)
    {
        var ordered = components
            .OrderByDescending(component => component.Length)
            .ThenBy(component => component[0], StringComparer.Ordinal);
        var slices = new List<List<string>>();
        var sliceComponents = new List<int>();
        foreach (var component in ordered)
        {
            var candidates = slices.Count + (slices.Count < workers ? 1 : 0);
            var best = 0;
            for (var i = 1; i < candidates; i++)
            {
                var filesHere = i < slices.Count ? slices[i].Count : 0;
                var filesBest = best < slices.Count ? slices[best].Count : 0;
                var componentsHere = i < slices.Count ? sliceComponents[i] : 0;
                var componentsBest = best < slices.Count ? sliceComponents[best] : 0;
                if (filesHere < filesBest || (filesHere == filesBest && componentsHere < componentsBest))
                    best = i;
            }

            if (best == slices.Count)
            {
                slices.Add([]);
                sliceComponents.Add(0);
            }

            slices[best].AddRange(component);
            sliceComponents[best]++;
        }

        return [.. slices.Select((sliceFiles, index) => Slice($"w{wave}-slice-{index + 1}", sliceFiles, nodes))];
    }

    /// <summary>
    ///     The topological generations of the remaining files: a generation holds every component whose remaining
    ///     dependencies all lie in earlier generations, so no two components of one generation depend on each other.
    /// </summary>
    private static List<string[][]> Generations(string[] remaining, Dictionary<string, string[]> references)
    {
        if (remaining.Length == 0)
            return [];

        var remainingSet = remaining.ToHashSet(StringComparer.Ordinal);
        var referencesOf = remaining.ToDictionary(
            path => path,
            path => references[path].Where(remainingSet.Contains).ToArray(),
            StringComparer.Ordinal);
        var referrersOf = remaining.ToDictionary(path => path, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var path in remaining)
            foreach (var dependency in referencesOf[path])
                referrersOf[dependency].Add(path);

        var components = Components(remaining, referencesOf, referrersOf);
        var componentOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < components.Count; i++)
            foreach (var path in components[i])
                componentOf[path] = i;

        var dependencies = components.Select(_ => new HashSet<int>()).ToArray();
        var dependents = components.Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < components.Count; i++)
        {
            foreach (var path in components[i])
            {
                foreach (var dependency in referencesOf[path])
                {
                    var target = componentOf[dependency];
                    if (target != i && dependencies[i].Add(target))
                        dependents[target].Add(i);
                }
            }
        }

        var pending = dependencies.Select(set => set.Count).ToArray();
        var ready = Enumerable.Range(0, components.Count)
            .Where(index => pending[index] == 0)
            .OrderBy(index => components[index][0], StringComparer.Ordinal)
            .ToList();
        var generations = new List<string[][]>();
        var placed = new bool[components.Count];
        while (ready.Count > 0)
        {
            generations.Add([.. ready.Select(index => components[index])]);
            var next = new List<int>();
            foreach (var index in ready)
            {
                placed[index] = true;
                foreach (var dependent in dependents[index])
                {
                    if (--pending[dependent] == 0)
                        next.Add(dependent);
                }
            }

            next.Sort((left, right) => StringComparer.Ordinal.Compare(components[left][0], components[right][0]));
            ready = next;
        }

        // A condensed graph is acyclic, so nothing is left; grouping any remainder keeps every file partitioned.
        var leftover = Enumerable.Range(0, components.Count).Where(index => !placed[index]).ToArray();
        if (leftover.Length > 0)
            generations.Add([.. leftover.Select(index => components[index])]);
        return generations;
    }

    /// <summary>
    ///     The strongly connected components of the graph, each sorted, ordered by first path. Kosaraju's two
    ///     passes run on explicit stacks, so a dependency chain longer than the call stack still partitions.
    /// </summary>
    private static List<string[]> Components(
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, string[]> references,
        Dictionary<string, List<string>> referrers)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var finished = new List<string>(paths.Count);
        foreach (var start in paths)
        {
            if (visited.Contains(start))
                continue;
            var stack = new Stack<(string Path, bool Expanded)>([(start, false)]);
            while (stack.Count > 0)
            {
                var (path, expanded) = stack.Pop();
                if (expanded)
                {
                    finished.Add(path);
                    continue;
                }

                if (!visited.Add(path))
                    continue;
                stack.Push((path, true));
                foreach (var dependency in references[path])
                    stack.Push((dependency, false));
            }
        }

        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var components = new List<string[]>();
        for (var i = finished.Count - 1; i >= 0; i--)
        {
            var root = finished[i];
            if (assigned.Contains(root))
                continue;
            var component = new List<string>();
            var stack = new Stack<string>([root]);
            assigned.Add(root);
            while (stack.Count > 0)
            {
                var path = stack.Pop();
                component.Add(path);
                foreach (var referrer in referrers[path])
                {
                    if (assigned.Add(referrer))
                        stack.Push(referrer);
                }
            }

            component.Sort(StringComparer.Ordinal);
            components.Add([.. component]);
        }

        components.Sort((left, right) => StringComparer.Ordinal.Compare(left[0], right[0]));
        return components;
    }

    /// <summary>
    ///     Partitions the C# files of <paramref name="generation"/> that the scope names, or every C# file when
    ///     the scope is empty. The type-and-file graph comes from the warm workspace in the generation: each file
    ///     contributes the files whose declared types its semantic model resolves, with a syntax name pass for a
    ///     file whose project yields no semantic reference. The generation is read only; nothing is written.
    /// </summary>
    /// <param name="generation">The pinned generation whose source solution and project graph are partitioned.</param>
    /// <param name="scopedPaths">Files, directories, or glob patterns to partition, or null or empty for the full repository.</param>
    /// <param name="workers">Maximum parallel worker slices per wave (1 to 64).</param>
    /// <param name="cancellationToken">Cancels the semantic walk.</param>
    /// <returns>The waves, slices, and the sessions and guards lines for the scoped files.</returns>
    public static async Task<PartitionPlan> BuildAsync(
        Generation generation,
        IReadOnlyList<string>? scopedPaths,
        int workers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var graph = generation.Graph;
        var all = graph.Projects
            .SelectMany(project => project.Sources)
            .Where(path => path.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .OrderBy(path => path.Relative, StringComparer.Ordinal)
            .ToArray();
        var scoped = scopedPaths is null || scopedPaths.Count == 0
            ? all
            : [.. all.Where(path => scopedPaths.Any(spec => MatchesScope(path, spec)))];
        var nodes = await FileNodesAsync(generation.SourceCurrent, scoped, graph, cancellationToken).ConfigureAwait(false);
        return Build(nodes, workers);
    }

    /// <summary>
    ///     True when <paramref name="spec"/> names <paramref name="file"/>: as its repository-relative file or
    ///     directory, as a glob over repository-relative paths, or as an absolute file or directory path.
    /// </summary>
    /// <param name="file">The candidate file.</param>
    /// <param name="spec">The path specification as named.</param>
    /// <returns>True when the specification covers the file.</returns>
    private static bool MatchesScope(RepoPath file, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return false;
        var text = spec.Trim().Replace('\\', '/');
        if (text is "." or "./")
            return true;
        var rooted = text.StartsWith('/') || (text.Length > 1 && char.IsLetter(text[0]) && text[1] == ':');
        if (rooted)
        {
            var wanted = text.TrimEnd('/');
            return PathRules.SamePath(file.Absolute, wanted)
                   || PathRules.UnderRoot(wanted, file.Absolute) is not null;
        }

        return PathPattern.Matches(text.TrimEnd('/'), file.Relative);
    }

    /// <summary>
    ///     The graph nodes of <paramref name="files"/> from <paramref name="solution"/>: each file with its owning
    ///     project, its contract flag, and the scoped files it references a declared type from.
    /// </summary>
    /// <param name="solution">The source solution whose documents are walked.</param>
    /// <param name="files">The scoped files to describe, in any order.</param>
    /// <param name="graph">The project graph that owns the files.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>One node per scoped file, ordered by repository-relative path.</returns>
    internal static async Task<IReadOnlyList<FileNode>> FileNodesAsync(
        Solution solution,
        IReadOnlyList<RepoPath> files,
        RepoGraph graph,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(graph);
        var scoped = files.Distinct().OrderBy(path => path.Relative, StringComparer.Ordinal).ToArray();
        if (scoped.Length == 0)
            return [];
        var scopedSet = scoped.ToHashSet();
        var byAbsolute = new Dictionary<string, RepoPath>(PathRules.FileSystemComparer);
        foreach (var file in scoped)
            byAbsolute[file.Absolute] = file;

        var documentOf = new Dictionary<RepoPath, Document>();
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not { } filePath || !byAbsolute.TryGetValue(filePath, out var owned))
                    continue;
                documentOf.TryAdd(owned, document);
            }
        }

        var roots = new Dictionary<RepoPath, SyntaxNode?>();
        foreach (var file in scoped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SyntaxTree? tree = null;
            if (documentOf.TryGetValue(file, out var document))
                tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null && File.Exists(file.Absolute))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(file.Absolute, cancellationToken).ConfigureAwait(false);
                    tree = CSharpSyntaxTree.ParseText(SourceText.From(text), path: file.Absolute, cancellationToken: cancellationToken);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    tree = null;
                }
            }

            roots[file] = tree?.GetRoot(cancellationToken);
        }

        var simpleToFiles = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var qualifiedToFiles = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var declaredByFile = new Dictionary<RepoPath, HashSet<string>>();
        var contractByFile = new Dictionary<RepoPath, bool>();
        foreach (var file in scoped)
        {
            var declared = new HashSet<string>(StringComparer.Ordinal);
            var contract = false;
            if (roots[file] is { } root)
            {
                foreach (var declaration in DeclarationsOf(root))
                {
                    var name = NameOf(declaration);
                    declared.Add(name);
                    AddTo(simpleToFiles, name, file.Relative);
                    AddTo(qualifiedToFiles, QualifiedNameOf(declaration), file.Relative);
                    contract = contract || IsContractType(declaration);
                }
            }

            declaredByFile[file] = declared;
            contractByFile[file] = contract;
        }

        var nodes = new List<FileNode>(scoped.Length);
        foreach (var file in scoped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edges = new HashSet<string>(StringComparer.Ordinal);
            if (roots[file] is { } root)
            {
                var semantic = new HashSet<string>(StringComparer.Ordinal);
                if (documentOf.TryGetValue(file, out var document))
                    semantic = await SemanticEdgesAsync(document, root, byAbsolute, scopedSet, cancellationToken).ConfigureAwait(false);
                edges = semantic.Count > 0
                    ? semantic
                    : SyntaxEdges(root, file, declaredByFile[file], simpleToFiles, qualifiedToFiles);
                edges.Remove(file.Relative);
            }

            var owner = graph.OwnersOf(file)
                .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)
                .FirstOrDefault();
            var projectName = owner?.Name ?? documentOf.GetValueOrDefault(file)?.Project.Name;
            nodes.Add(new FileNode(
                file.Relative,
                projectName,
                contractByFile[file],
                [.. edges.OrderBy(edge => edge, StringComparer.Ordinal)]));
        }

        return nodes;
    }

    /// <summary>Every type, enum, and delegate declaration in <paramref name="root"/>.</summary>
    /// <param name="root">The syntax root of one file.</param>
    /// <returns>The declaration nodes.</returns>
    private static IEnumerable<SyntaxNode> DeclarationsOf(SyntaxNode root) =>
        root.DescendantNodes()
            .OfType<TypeDeclarationSyntax>()
            .Concat<SyntaxNode>(root.DescendantNodes().OfType<EnumDeclarationSyntax>())
            .Concat(root.DescendantNodes().OfType<DelegateDeclarationSyntax>());

    /// <summary>The declared name of a type, enum, or delegate <paramref name="declaration"/>.</summary>
    /// <param name="declaration">The declaration node.</param>
    /// <returns>The identifier text, or an empty string for any other node.</returns>
    private static string NameOf(SyntaxNode declaration) => declaration switch
    {
        TypeDeclarationSyntax type => type.Identifier.Text,
        EnumDeclarationSyntax type => type.Identifier.Text,
        DelegateDeclarationSyntax type => type.Identifier.Text,
        _ => "",
    };

    /// <summary>
    ///     True when <paramref name="declaration"/> declares a contract type: an interface, a record, a type whose
    ///     name ends in <c>Dto</c> or <c>DTO</c>, or an abstract class another file can build on.
    /// </summary>
    /// <param name="declaration">The declaration as a syntax node.</param>
    /// <returns>True when the declaration is a contract type.</returns>
    private static bool IsContractType(SyntaxNode declaration) => declaration switch
    {
        InterfaceDeclarationSyntax => true,
        RecordDeclarationSyntax => true,
        ClassDeclarationSyntax type => type.Modifiers.Any(SyntaxKind.AbstractKeyword) || IsDtoName(type.Identifier.Text),
        TypeDeclarationSyntax type => IsDtoName(type.Identifier.Text),
        EnumDeclarationSyntax type => IsDtoName(type.Identifier.Text),
        DelegateDeclarationSyntax type => IsDtoName(type.Identifier.Text),
        _ => false,
    };

    /// <summary>True when a type name spells a data transfer object by its <c>Dto</c> or <c>DTO</c> suffix.</summary>
    /// <param name="name">The declared type name.</param>
    /// <returns>True for a DTO-named type.</returns>
    private static bool IsDtoName(string name) =>
        name.EndsWith("Dto", StringComparison.Ordinal) || name.EndsWith("DTO", StringComparison.Ordinal);

    /// <summary>The namespace-qualified name of a declaration: its enclosing namespaces and types, then its name.</summary>
    /// <param name="declaration">The declaration node inside its syntax tree.</param>
    /// <returns>The qualified name with forward dots and no spaces.</returns>
    private static string QualifiedNameOf(SyntaxNode declaration)
    {
        var parts = new List<string>();
        foreach (var ancestor in declaration.Ancestors().Reverse())
        {
            switch (ancestor)
            {
                case BaseNamespaceDeclarationSyntax namespaceDeclaration:
                    parts.Add(WithoutSpaces(namespaceDeclaration.Name.ToString()));
                    break;
                case TypeDeclarationSyntax type:
                    parts.Add(type.Identifier.Text);
                    break;
            }
        }

        parts.Add(NameOf(declaration));
        return string.Join(".", parts.Where(part => part.Length > 0));
    }

    /// <summary>Adds <paramref name="relative"/> to the file set <paramref name="map"/> holds for <paramref name="name"/>.</summary>
    /// <param name="map">The name-to-files map being built.</param>
    /// <param name="name">The simple or qualified type name.</param>
    /// <param name="relative">The declaring file path.</param>
    private static void AddTo(Dictionary<string, SortedSet<string>> map, string name, string relative)
    {
        if (name.Length == 0)
            return;
        if (!map.TryGetValue(name, out var files))
            map[name] = files = new SortedSet<string>(StringComparer.Ordinal);
        files.Add(relative);
    }

    /// <summary>
    ///     The files whose declared symbols the semantic model of <paramref name="document"/> resolves from
    ///     <paramref name="root"/>: every identifier whose symbol is declared in a scoped source file names that file.
    /// </summary>
    /// <param name="document">The document whose model binds the identifiers.</param>
    /// <param name="root">The syntax root of the same document.</param>
    /// <param name="byAbsolute">Scoped files by absolute path.</param>
    /// <param name="scoped">The scoped files whose paths an edge may name.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>The scoped files this file references, by repository-relative path.</returns>
    private static async Task<HashSet<string>> SemanticEdgesAsync(
        Document document,
        SyntaxNode root,
        Dictionary<string, RepoPath> byAbsolute,
        HashSet<RepoPath> scoped,
        CancellationToken cancellationToken)
    {
        var edges = new HashSet<string>(StringComparer.Ordinal);
        SemanticModel? model;
        try
        {
            model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return edges;
        }

        if (model is null)
            return edges;
        foreach (var node in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ISymbol? symbol;
            try
            {
                symbol = model.GetSymbolInfo(node, cancellationToken).Symbol;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                continue;
            }

            if (symbol is null or INamespaceSymbol)
                continue;
            foreach (var location in symbol.Locations)
            {
                if (!location.IsInSource || location.SourceTree?.FilePath is not { } filePath)
                    continue;
                if (byAbsolute.TryGetValue(filePath, out var declaring) && scoped.Contains(declaring))
                    edges.Add(declaring.Relative);
            }
        }

        return edges;
    }

    /// <summary>
    ///     The files a syntax name pass couples <paramref name="root"/> to: identifiers naming a declared type are
    ///     matched by qualified name where the reference spells one, and by simple name otherwise. Identifiers the
    ///     file itself declares never couple it to another file by that name.
    /// </summary>
    /// <param name="root">The syntax root to read names from.</param>
    /// <param name="self">The file the root belongs to.</param>
    /// <param name="declaredHere">The simple type names the file itself declares.</param>
    /// <param name="simpleToFiles">Simple type names to their declaring files.</param>
    /// <param name="qualifiedToFiles">Qualified type names to their declaring files.</param>
    /// <returns>The scoped files this file references, by repository-relative path.</returns>
    private static HashSet<string> SyntaxEdges(
        SyntaxNode root,
        RepoPath self,
        HashSet<string> declaredHere,
        Dictionary<string, SortedSet<string>> simpleToFiles,
        Dictionary<string, SortedSet<string>> qualifiedToFiles)
    {
        var edges = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var name = node.Identifier.Text;
            if (declaredHere.Contains(name))
                continue;
            SortedSet<string>? targets = null;
            var qualified = QualifiedReferenceOf(node);
            if (qualified is not null && qualifiedToFiles.TryGetValue(qualified, out var byQualified))
                targets = byQualified;
            else if (simpleToFiles.TryGetValue(name, out var bySimple))
                targets = bySimple;
            if (targets is null)
                continue;
            foreach (var target in targets)
            {
                if (target != self.Relative)
                    edges.Add(target);
            }
        }

        return edges;
    }

    /// <summary>The dotted text of the outermost qualified name holding <paramref name="node"/>, without spaces, or null.</summary>
    /// <param name="node">An identifier inside a possibly qualified name.</param>
    /// <returns>The qualified reference text, or null when the identifier is unqualified.</returns>
    private static string? QualifiedReferenceOf(IdentifierNameSyntax node)
    {
        QualifiedNameSyntax? outermost = null;
        foreach (var ancestor in node.Ancestors().OfType<QualifiedNameSyntax>())
            outermost = ancestor;
        return outermost is null
            ? null
            : WithoutSpaces(outermost.ToString());
    }

    /// <summary>The text with every whitespace character removed, so a qualified name compares as written.</summary>
    /// <param name="text">The text to compact.</param>
    /// <returns>The text without whitespace.</returns>
    private static string WithoutSpaces(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)));
}
