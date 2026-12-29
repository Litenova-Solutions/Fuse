using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Fuse.Contracts.Model;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Inspection.Brief;

/// <summary>
///     Builds the deterministic, token-budgeted context pack <c>fuse brief</c> answers with: the files a slice
///     owns (C# project sources and frontend sources), the projects that own them with their target frameworks and
///     direct references, the frontend packages the slice intersects, the referenced surface outlines of external
///     types ranked by reference frequency, the ranked cross-stack contract surface the slice intersects, the test
///     fixtures of the owning test projects, and the active guard boundaries the slice touches. Owned files and
///     project metadata always fit first; referenced symbols, then contract surface entries, then test fixtures fill
///     the remaining byte budget in rank order, and any entry that does not fit is omitted and reported through
///     <see cref="SliceContextBrief.Truncated"/>. <see cref="SliceContextBrief.UsedBytes"/> is the exact larger of the
///     text and JSON serializations of the pack, so the budget holds in either form. The builder reads only the
///     pinned generation and the loaded solution; it writes nothing.
/// </summary>
internal static class ContextBriefBuilder
{
    /// <summary>The default byte budget of a brief.</summary>
    internal const int DefaultBudgetBytes = 16384;

    /// <summary>The smallest byte budget a brief accepts.</summary>
    internal const int MinBudgetBytes = 2048;

    /// <summary>The largest byte budget a brief accepts.</summary>
    internal const int MaxBudgetBytes = 131072;

    private const int MaxSymbolMembers = 64;
    private const int MaxFixtureMembers = 24;

    private static readonly string[] CSharpFilePatterns = ["*.cs", "*.csx"];
    private static readonly string[] FrontendFilePatterns = ["*.ts", "*.tsx", "*.mts", "*.cts", "*.js", "*.jsx", "*.mjs", "*.cjs", "*.svelte"];

    /// <summary>Builds a brief for <paramref name="paths"/> with no active guard patterns.</summary>
    /// <param name="workspace">The warm workspace that loads the owning projects.</param>
    /// <param name="generation">The pinned generation whose graph resolves the paths.</param>
    /// <param name="paths">Files, directories, glob patterns, or <c>.csproj</c> files naming the slice.</param>
    /// <param name="budgetBytes">Maximum output byte budget, from <see cref="MinBudgetBytes"/> to <see cref="MaxBudgetBytes"/>.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The context pack for the slice.</returns>
    public static Task<SliceContextBrief> BuildAsync(
        RepoWorkspace workspace,
        Generation generation,
        IReadOnlyList<string> paths,
        int budgetBytes,
        CancellationToken cancellationToken) =>
        BuildAsync(workspace, generation, paths, budgetBytes, null, cancellationToken);

    /// <summary>
    ///     Builds a brief for <paramref name="paths"/>: loads the owning projects and theirs referenced projects in
    ///     the warm solution, walks the semantic references of the owned documents, and fills the budget with the
    ///     ranked external outlines and the owning test projects' fixtures.
    /// </summary>
    /// <param name="workspace">The warm workspace that loads the owning projects.</param>
    /// <param name="generation">The pinned generation whose graph resolves the paths.</param>
    /// <param name="paths">Files, directories, glob patterns, or <c>.csproj</c> files naming the slice.</param>
    /// <param name="budgetBytes">Maximum output byte budget, from <see cref="MinBudgetBytes"/> to <see cref="MaxBudgetBytes"/>.</param>
    /// <param name="activeGuardPatterns">
    ///     The frozen guard patterns registered now, as repository-relative patterns; a pattern is listed in the
    ///     pack when it matches an owned file, an owning project file, a referenced symbol's declaring file, or a
    ///     test fixture file. Null and empty both mean no guards are active. The caller supplies the patterns
    ///     because the guard store itself lives in the engine layer.
    /// </param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <param name="contracts">
    ///     The cross-stack contract index for the generation, or null when none was built. When present, the ranked
    ///     contract surface intersecting the slice joins the pack within the same byte budget.
    /// </param>
    /// <returns>The context pack for the slice.</returns>
    /// <exception cref="FuseException">
    ///     The budget is outside its range, a path is empty, invalid, outside the repository, or names no C# or
    ///     frontend file, or no named C# file is owned by a project.
    /// </exception>
    public static async Task<SliceContextBrief> BuildAsync(
        RepoWorkspace workspace,
        Generation generation,
        IReadOnlyList<string> paths,
        int budgetBytes,
        IReadOnlyList<string>? activeGuardPatterns,
        CancellationToken cancellationToken,
        ContractIndex? contracts = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(paths);
        if (budgetBytes is < MinBudgetBytes or > MaxBudgetBytes)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"brief budget {budgetBytes} is outside the range {MinBudgetBytes} to {MaxBudgetBytes} bytes");
        }

        var root = workspace.Root;
        var graph = generation.Graph;
        var resolved = ResolveOwnedFiles(root, graph, paths, cancellationToken);
        var ownedFiles = resolved.Files;
        var owners = resolved.Owners;

        var closure = owners.SelectMany(graph.ClosureOf).DistinctBy(project => project.Path).ToList();
        var ownerPaths = owners.Select(project => project.Path).ToHashSet();
        var testProjects = graph.Projects
            .Where(project => project.IsTest
                              && (ownerPaths.Contains(project.Path)
                                  || project.References.Any(reference => ownerPaths.Contains(reference))))
            .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)
            .ToList();
        var load = closure.Concat(testProjects).DistinctBy(project => project.Path).ToList();
        var loaded = await workspace.EnsureLoadedAndPinAsync(load, cancellationToken).ConfigureAwait(false);

        var documentsByPath = DocumentsOf(loaded.Current, root);
        var counts = await ReferenceCountsAsync(ownedFiles, documentsByPath, root, cancellationToken).ConfigureAwait(false);
        var symbols = RankedSymbols(counts, graph, root, loaded.Current, cancellationToken);
        var fixtures = TestFixturesOf(testProjects, documentsByPath, cancellationToken);
        var guards = ActiveGuardsOf(activeGuardPatterns, ownedFiles, owners, symbols, fixtures, counts, root);

        var targetFrameworks = owners.Select(project => TargetFrameworkLine(project)).ToArray();
        var directReferences = owners
            .SelectMany(project => project.References)
            .Distinct()
            .OrderBy(path => path.Relative, StringComparer.Ordinal)
            .Select(path => graph.Find(path)?.Name ?? Path.GetFileNameWithoutExtension(path.Absolute))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var ownerNames = owners.Select(project => project.Name).ToHashSet(StringComparer.Ordinal);
        var allowed = directReferences;
        var disallowed = graph.Projects
            .Select(project => project.Name)
            .Where(name => !ownerNames.Contains(name) && !allowed.Contains(name, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var data = new RenderData(
            budgetBytes,
            [.. ownedFiles.Select(path => path.Relative)],
            [.. owners.Select(project => project.Name)],
            targetFrameworks,
            directReferences,
            allowed,
            disallowed,
            [.. resolved.FrontendRoots.Select(root => root.Relative)],
            guards,
            [],
            [],
            null);
        var omitted = false;

        var includedSymbols = new List<BriefSymbolEntry>();
        foreach (var symbol in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trial = data with { ReferencedSymbols = [.. includedSymbols, symbol] };
            if (MeasureOf(trial, budgetBytes, omitted).Used <= budgetBytes)
                includedSymbols.Add(symbol);
            else
                omitted = true;
        }

        data = data with { ReferencedSymbols = includedSymbols };

        var includedSurface = new List<string>();
        foreach (var entry in ContractSurfaceOf(contracts, ownedFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trial = data with { ContractSurface = [.. includedSurface, entry] };
            if (MeasureOf(trial, budgetBytes, omitted).Used <= budgetBytes)
                includedSurface.Add(entry);
            else
                omitted = true;
        }

        if (includedSurface.Count > 0)
            data = data with { ContractSurface = includedSurface };

        var includedFixtures = new List<BriefTestFixture>();
        foreach (var fixture in fixtures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trial = data with { TestFixtures = [.. includedFixtures, fixture] };
            if (MeasureOf(trial, budgetBytes, omitted).Used <= budgetBytes)
                includedFixtures.Add(fixture);
            else
                omitted = true;
        }

        data = data with { TestFixtures = includedFixtures };
        var measured = MeasureOf(data, budgetBytes, omitted);

        // Entries admitted before the first omission were measured without the truncation note the final
        // rendering carries, which can push the pack past its budget. Drop the lowest-priority entries
        // until it fits; when the baseline alone exceeds the budget, no entry remains to drop.
        while (measured.Used > budgetBytes)
        {
            if (includedFixtures.Count > 0)
            {
                includedFixtures.RemoveAt(includedFixtures.Count - 1);
                data = data with { TestFixtures = includedFixtures };
            }
            else if (includedSurface.Count > 0)
            {
                includedSurface.RemoveAt(includedSurface.Count - 1);
                data = data with { ContractSurface = includedSurface.Count > 0 ? includedSurface : null };
            }
            else if (includedSymbols.Count > 0)
            {
                includedSymbols.RemoveAt(includedSymbols.Count - 1);
                data = data with { ReferencedSymbols = includedSymbols };
            }
            else
            {
                break;
            }

            omitted = true;
            measured = MeasureOf(data, budgetBytes, omitted);
        }

        return new SliceContextBrief(
            budgetBytes,
            measured.Used,
            measured.Truncated,
            OwnedFiles: data.OwnedFiles,
            OwningProjects: data.OwningProjects,
            TargetFrameworks: data.TargetFrameworks,
            ProjectReferences: data.ProjectReferences,
            AllowedDependencies: data.AllowedDependencies,
            DisallowedDependencies: data.DisallowedDependencies,
            ActiveGuards: data.ActiveGuards,
            ReferencedSymbols: data.ReferencedSymbols,
            TestFixtures: data.TestFixtures,
            ContractSurface: data.ContractSurface,
            FrontendRoots: data.FrontendRoots);
    }

    /// <summary>The owned files a slice scope resolves to, with the projects that own them.</summary>
    /// <param name="Files">De-duplicated C# files owned by at least one project and frontend files under a frontend package, sorted by relative path.</param>
    /// <param name="Owners">Those projects, de-duplicated and sorted by project path.</param>
    /// <param name="FrontendRoots">Frontend package directories holding at least one owned frontend file, sorted by relative path.</param>
    private sealed record ResolvedSlice(
        IReadOnlyList<RepoPath> Files,
        IReadOnlyList<ProjectNode> Owners,
        IReadOnlyList<RepoPath> FrontendRoots);

    /// <summary>
    ///     Expands files, directories, glob patterns, and <c>.csproj</c> files into the C# files they cover and
    ///     keeps those a project owns. A file under a project directory that evaluation has not listed yet still
    ///     belongs to that project, as the graph resolves it.
    /// </summary>
    private static ResolvedSlice ResolveOwnedFiles(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                "brief names no path; name at least one C# file, directory, pattern, or .csproj project");
        }

        var union = new HashSet<RepoPath>();
        foreach (var spec in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(spec))
                throw new FuseException(ErrorCode.InvalidPath, "brief names an empty path; name each file, directory, or pattern by its path");
            if (spec.Contains('*') || spec.Contains('?'))
                union.UnionWith(FromGlob(root, graph, spec));
            else if (Directory.Exists(AbsoluteOf(root, spec)))
                union.UnionWith(FromDirectory(root, spec));
            else
                AddExplicitFile(root, graph, spec, union);
        }

        var files = new List<RepoPath>();
        var owners = new List<ProjectNode>();
        foreach (var file in union.OrderBy(path => path.Relative, StringComparer.Ordinal))
        {
            var fileOwners = graph.OwnersOf(file);
            if (fileOwners.Count == 0 && !IsFrontendFile(file))
                continue;
            files.Add(file);
            foreach (var owner in fileOwners)
            {
                if (!owners.Contains(owner))
                    owners.Add(owner);
            }
        }

        if (files.Count == 0)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"\"{paths[0]}\" named in the brief is not owned by any project in this repository and is not a frontend source; a brief covers project sources and frontend sources");
        }

        owners.Sort((left, right) => StringComparer.Ordinal.Compare(left.Path.Relative, right.Path.Relative));
        var frontendRoots = graph.FrontendRoots
            .Where(root => files.Any(file => file.IsUnder(root.RootDirectory)))
            .Select(root => root.RootDirectory)
            .OrderBy(root => root.Relative, StringComparer.Ordinal)
            .ToArray();
        return new ResolvedSlice(files, owners, frontendRoots);
    }

    /// <summary>
    ///     The absolute spelling of <paramref name="spec"/>: a relative path reads against the repository root,
    ///     so a brief names the same slice whoever asks and from whichever directory. Refuses a spec that is not
    ///     a path at all.
    /// </summary>
    private static string AbsoluteOf(RepoRoot root, string spec)
    {
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(spec) ? spec : Path.Combine(root.Path, spec));
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.InvalidPath(spec));
        }
    }

    /// <summary>The repository path <paramref name="spec"/> names, refused when it leaves the repository.</summary>
    private static RepoPath InsideRepo(RepoRoot root, string spec)
    {
        RepoPath path;
        try
        {
            path = root.PathOfNamed(AbsoluteOf(root, spec));
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.InvalidPath(spec));
        }

        if (!root.Contains(path.Absolute))
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"\"{spec}\" named in the brief is outside this repository; name a path inside it");
        }

        return path;
    }

    /// <summary>The C# and frontend files under the directory <paramref name="spec"/> names, skipping ignore rules and build output.</summary>
    private static List<RepoPath> FromDirectory(RepoRoot root, string spec)
    {
        var directory = InsideRepo(root, spec);
        var ignore = FuseIgnore.Read(root);
        var matched = new List<RepoPath>();
        foreach (var pattern in CSharpFilePatterns.Concat(FrontendFilePatterns))
        {
            foreach (var file in Directory.EnumerateFiles(directory.Absolute, pattern, SearchOption.AllDirectories))
            {
                if (PathRules.IsBuildOutput(root.Path, file) || IsSkippedFrontendTree(root, file))
                    continue;
                var path = root.PathOf(file);
                if (!ignore.Ignores(path))
                    matched.Add(path);
            }
        }

        if (matched.Count == 0)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"\"{DisplayOf(root, spec)}\" named in the brief matches no C# or frontend file in this repository");
        }

        return matched;
    }

    /// <summary>True for a file under a frontend tree a brief never covers: installed packages or generated SvelteKit types.</summary>
    private static bool IsSkippedFrontendTree(RepoRoot root, string absolute)
    {
        var relative = Path.GetRelativePath(root.Path, absolute);
        return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                            || segment.Equals(".svelte-kit", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The C# files of the evaluated projects that <paramref name="spec"/>'s pattern matches.</summary>
    private static List<RepoPath> FromGlob(RepoRoot root, RepoGraph graph, string spec)
    {
        var absolute = AbsoluteOf(root, spec);
        var relative = Path.IsPathRooted(spec) ? root.PathOfNamed(absolute).Relative : spec;
        if (!PathPattern.Normalize(relative, out var pattern))
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"\"{spec}\" named in the brief is not a valid path pattern; use forward slashes, * and ? inside a segment, ** as a whole segment, no .. segment");
        }

        var matched = graph.Projects
            .SelectMany(project => project.Sources)
            .Where(IsCSharpFile)
            .Where(path => PathPattern.Matches(pattern, path.Relative))
            .Distinct()
            .OrderBy(path => path.Relative, StringComparer.Ordinal)
            .ToList();
        var ignore = FuseIgnore.Read(root);
        var frontendMatched = graph.FrontendRoots
            .SelectMany(frontend => FrontendFilesUnder(root, frontend, ignore))
            .Where(path => PathPattern.Matches(pattern, path.Relative))
            .Distinct()
            .OrderBy(path => path.Relative, StringComparer.Ordinal)
            .ToList();
        matched.AddRange(frontendMatched.Where(path => !matched.Contains(path)));
        if (matched.Count == 0)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"\"{DisplayOf(root, spec)}\" named in the brief matches no C# or frontend file in this repository");
        }

        return matched;
    }

    /// <summary>The frontend sources under one package directory, skipping ignored, build-output, and skipped trees.</summary>
    private static List<RepoPath> FrontendFilesUnder(RepoRoot root, FrontendNode package, FuseIgnore ignore)
    {
        var matched = new List<RepoPath>();
        if (!Directory.Exists(package.RootDirectory.Absolute))
            return matched;
        foreach (var pattern in FrontendFilePatterns)
        {
            foreach (var file in Directory.EnumerateFiles(package.RootDirectory.Absolute, pattern, SearchOption.AllDirectories))
            {
                if (PathRules.IsBuildOutput(root.Path, file) || IsSkippedFrontendTree(root, file))
                    continue;
                var path = root.PathOf(file);
                if (!ignore.Ignores(path))
                    matched.Add(path);
            }
        }

        return matched;
    }

    /// <summary>Adds the explicit file or project <paramref name="spec"/> names to <paramref name="union"/>.</summary>
    private static void AddExplicitFile(RepoRoot root, RepoGraph graph, string spec, HashSet<RepoPath> union)
    {
        var path = InsideRepo(root, spec);
        if (path.Absolute.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var project = graph.Find(path)
                          ?? throw new FuseException(
                              ErrorCode.InvalidPath,
                              $"\"{DisplayOf(root, spec)}\" named in the brief is not a project in this repository; name a project the graph evaluated");
            var sources = project.Sources.Where(IsCSharpFile).ToList();
            if (sources.Count == 0)
            {
                throw new FuseException(
                    ErrorCode.InvalidPath,
                    $"project \"{project.Name}\" named in the brief has no C# file");
            }

            union.UnionWith(sources);
            return;
        }

        if (IsFrontendFile(path))
        {
            if (!File.Exists(path.Absolute))
            {
                throw new FuseException(
                    ErrorCode.InvalidPath,
                    $"\"{DisplayOf(root, spec)}\" named in the brief matches no frontend file in this repository");
            }

            union.Add(path);
            return;
        }

        if (!IsCSharpFile(path))
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"\"{DisplayOf(root, spec)}\" named in the brief is not a C# or frontend file; a brief covers C# sources, frontend sources, and .csproj projects");
        }

        if (!File.Exists(path.Absolute))
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"\"{DisplayOf(root, spec)}\" named in the brief matches no C# file in this repository");
        }

        union.Add(path);
    }

    /// <summary>The path as the caller named it, relative to the repository when it lies inside it.</summary>
    private static string DisplayOf(RepoRoot root, string spec)
    {
        try
        {
            var path = root.PathOfNamed(AbsoluteOf(root, spec));
            return root.Contains(path.Absolute) ? path.Relative : spec;
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return spec;
        }
    }

    /// <summary>True for a C# source file (not Razor): <c>.cs</c> or <c>.csx</c>.</summary>
    private static bool IsCSharpFile(RepoPath path) =>
        path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        || path.Absolute.EndsWith(".csx", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a frontend source file the TypeScript, JavaScript, or Svelte tooling reads.</summary>
    private static bool IsFrontendFile(RepoPath path) => PathRules.IsFrontendSource(path.Absolute);

    /// <summary>Every loaded document by repository path; the first project holding a file wins.</summary>
    private static Dictionary<RepoPath, Document> DocumentsOf(Solution solution, RepoRoot root)
    {
        var documents = new Dictionary<RepoPath, Document>();
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not null)
                    documents.TryAdd(root.PathOf(document.FilePath), document);
            }
        }

        return documents;
    }

    /// <summary>
    ///     How often each external source type is referenced from the owned documents: every simple name in an
    ///     owned file resolves through its semantic model, and a member, type, or constructed type counts for the
    ///     type that declares it. Types declared in owned files and metadata types (with no declaring syntax in
    ///     the repository) are not external surface a worker needs outlined, so they do not count.
    /// </summary>
    private static async Task<Dictionary<INamedTypeSymbol, int>> ReferenceCountsAsync(
        IReadOnlyList<RepoPath> ownedFiles,
        Dictionary<RepoPath, Document> documentsByPath,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        var owned = ownedFiles.ToHashSet();
        var counts = new Dictionary<INamedTypeSymbol, int>(SymbolEqualityComparer.Default);
        foreach (var file in ownedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!documentsByPath.TryGetValue(file, out var document))
                continue;
            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null || model is null)
                continue;
            var compilationRoot = tree.GetCompilationUnitRoot(cancellationToken);
            foreach (var name in compilationRoot.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                var symbol = model.GetSymbolInfo(name, cancellationToken).Symbol;
                var type = symbol switch
                {
                    INamedTypeSymbol named => named,
                    ITypeSymbol typed => typed as INamedTypeSymbol,
                    ISymbol member => member.ContainingType,
                    _ => null,
                };
                if (type is null || type.DeclaringSyntaxReferences.Length == 0)
                    continue;
                var original = type.OriginalDefinition;
                var declaring = original.DeclaringSyntaxReferences
                    .Select(reference => reference.SyntaxTree.FilePath)
                    .Where(path => path is not null)
                    .Select(path => root.PathOf(path!))
                    .Where(path => root.Contains(path.Absolute))
                    .ToList();
                if (declaring.Count == 0 || declaring.All(owned.Contains))
                    continue;
                counts[original] = counts.GetValueOrDefault(original) + 1;
            }
        }

        return counts;
    }

    /// <summary>The counted external types as brief entries, most referenced first, then by symbol name.</summary>
    private static List<BriefSymbolEntry> RankedSymbols(
        Dictionary<INamedTypeSymbol, int> counts,
        RepoGraph graph,
        RepoRoot root,
        Solution solution,
        CancellationToken cancellationToken)
    {
        var ranked = counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => DisplayNameOf(pair.Key), StringComparer.Ordinal)
            .ToList();
        var entries = new List<BriefSymbolEntry>(ranked.Count);
        foreach (var (type, count) in ranked)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var declaringFiles = type.DeclaringSyntaxReferences
                .Select(reference => reference.SyntaxTree.FilePath)
                .Where(path => path is not null)
                .Select(path => root.PathOf(path!))
                .Where(path => root.Contains(path.Absolute))
                .Distinct()
                .OrderBy(path => path.Relative, StringComparer.Ordinal)
                .ToList();
            RepoPath? file = declaringFiles.Count > 0 ? declaringFiles[0] : null;
            IReadOnlyList<ProjectNode> fileOwners = [];
            if (file is not null)
                fileOwners = graph.OwnersOf(file.Value);
            var project = fileOwners.Count > 0 ? fileOwners[0].Name : RoslynProjectNameOf(solution, type);
            var members = new List<string>();
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var syntax = reference.GetSyntax(cancellationToken);
                if (syntax is BaseTypeDeclarationSyntax declaration)
                {
                    foreach (var member in MembersOf(declaration))
                    {
                        if (members.Count >= MaxSymbolMembers)
                            break;
                        if (IsSurfaceMember(member, declaration is InterfaceDeclarationSyntax))
                        {
                            foreach (var line in MemberLines(member))
                            {
                                if (members.Count < MaxSymbolMembers)
                                    members.Add(line);
                            }
                        }
                    }
                }

                if (members.Count >= MaxSymbolMembers)
                    break;
            }

            entries.Add(new BriefSymbolEntry(
                DisplayNameOf(type),
                project,
                file?.Relative ?? "",
                count,
                members));
        }

        return entries;
    }

    /// <summary>The fully qualified display name of <paramref name="type"/>, without a <c>global::</c> prefix.</summary>
    private static string DisplayNameOf(INamedTypeSymbol type)
    {
        var display = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return display.StartsWith("global::", StringComparison.Ordinal) ? display["global::".Length..] : display;
    }

    /// <summary>The name of the loaded Roslyn project whose assembly declares <paramref name="type"/>, or the assembly name.</summary>
    private static string RoslynProjectNameOf(Solution solution, INamedTypeSymbol type)
    {
        var assembly = type.ContainingAssembly?.Name ?? "";
        foreach (var project in solution.Projects)
        {
            if (project.AssemblyName.Equals(assembly, StringComparison.Ordinal))
                return project.Name;
        }

        return assembly;
    }

    /// <summary>
    ///     The public, internal, and protected fixture and helper types of each owning test project: one entry per
    ///     top-level type in source order, with the signatures a worker writing tests in that project should match.
    ///     Syntax comes from the loaded documents when present and from disk otherwise.
    /// </summary>
    private static List<BriefTestFixture> TestFixturesOf(
        IReadOnlyList<ProjectNode> testProjects,
        Dictionary<RepoPath, Document> documentsByPath,
        CancellationToken cancellationToken)
    {
        var fixtures = new List<BriefTestFixture>();
        foreach (var project in testProjects)
        {
            foreach (var file in project.Sources.Where(IsCSharpFile).OrderBy(path => path.Relative, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                SyntaxTree? tree = null;
                if (documentsByPath.TryGetValue(file, out var document))
                    document.TryGetSyntaxTree(out tree);
                if (tree is null)
                {
                    string text;
                    try
                    {
                        if (!File.Exists(file.Absolute))
                            continue;
                        text = File.ReadAllText(file.Absolute);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        continue;
                    }

                    tree = CSharpSyntaxTree.ParseText(text, path: file.Absolute, cancellationToken: cancellationToken);
                }

                var compilationRoot = tree.GetCompilationUnitRoot(cancellationToken);
                foreach (var type in TopLevelTypes(compilationRoot))
                {
                    if (type.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PrivateKeyword)))
                        continue;
                    var members = new List<string>();
                    foreach (var member in MembersOf(type))
                    {
                        if (members.Count >= MaxFixtureMembers)
                            break;
                        foreach (var line in MemberLines(member, includePrivate: true))
                        {
                            if (members.Count < MaxFixtureMembers)
                                members.Add(line);
                        }
                    }

                    fixtures.Add(new BriefTestFixture(
                        QualifiedTypeName(type),
                        project.Name,
                        file.Relative,
                        members));
                }
            }
        }

        return fixtures;
    }

    /// <summary>The members declared in a type body: the members of a class-like type, or the enum members of an enum.</summary>
    private static IEnumerable<MemberDeclarationSyntax> MembersOf(BaseTypeDeclarationSyntax type) => type switch
    {
        TypeDeclarationSyntax typed => typed.Members,
        EnumDeclarationSyntax enumeration => enumeration.Members,
        _ => [],
    };

    /// <summary>Every top-level type declaration of a compilation unit, directly or under a namespace.</summary>
    private static IEnumerable<BaseTypeDeclarationSyntax> TopLevelTypes(CompilationUnitSyntax compilationRoot)
    {
        foreach (var member in compilationRoot.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax ns)
            {
                foreach (var nested in ns.Members.OfType<BaseTypeDeclarationSyntax>())
                    yield return nested;
            }
            else if (member is BaseTypeDeclarationSyntax type)
            {
                yield return type;
            }
        }
    }

    /// <summary>The namespace-qualified name of a top-level type as written.</summary>
    private static string QualifiedTypeName(BaseTypeDeclarationSyntax type)
    {
        var name = type.Identifier.Text;
        var ns = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
        if (ns is null)
            return name;
        var dotted = string.Concat(ns.Name.DescendantTokens().Select(token => token.Text));
        return dotted.Length == 0 ? name : dotted + "." + name;
    }

    /// <summary>
    ///     True when <paramref name="member"/> is part of its type's surface: public, internal, or protected, or
    ///     any non-private member of an interface, whose members are public when they carry no modifier. Enum
    ///     members are always surface.
    /// </summary>
    private static bool IsSurfaceMember(MemberDeclarationSyntax member, bool containingIsInterface)
    {
        if (member is EnumMemberDeclarationSyntax)
            return true;
        var modifiers = ModifiersOf(member);
        if (modifiers.Any(modifier => modifier is "public" or "internal" or "protected"))
            return true;
        return containingIsInterface
               && !modifiers.Any(modifier => modifier == "private");
    }

    /// <summary>
    ///     The compact signature lines of one member with its body stripped: a field or event field gives one line
    ///     per variable, a declaration without a signature gives none. With <paramref name="includePrivate"/>,
    ///     private fields are still skipped unless constant; other members are kept as written.
    /// </summary>
    private static IEnumerable<string> MemberLines(MemberDeclarationSyntax member, bool includePrivate = false)
    {
        var modifiers = ModifiersOf(member);
        var modifierText = string.Join(" ", modifiers);
        switch (member)
        {
            case MethodDeclarationSyntax method:
                yield return JoinParts(modifierText, SingleLine(method.ReturnType.ToString()), ExplicitOf(method.ExplicitInterfaceSpecifier) + method.Identifier.Text + GenericsOf(method.TypeParameterList) + SingleLine(method.ParameterList.ToString()));
                break;
            case ConstructorDeclarationSyntax constructor:
                yield return JoinParts(modifierText, constructor.Identifier.Text + SingleLine(constructor.ParameterList.ToString()));
                break;
            case PropertyDeclarationSyntax property:
                yield return JoinParts(modifierText, SingleLine(property.Type.ToString()), ExplicitOf(property.ExplicitInterfaceSpecifier) + property.Identifier.Text) + " " + AccessorShapeOf(property.AccessorList);
                break;
            case IndexerDeclarationSyntax indexer:
                yield return JoinParts(modifierText, SingleLine(indexer.Type.ToString()), "this" + SingleLine(indexer.ParameterList.ToString())) + " " + AccessorShapeOf(indexer.AccessorList);
                break;
            case EventDeclarationSyntax evt:
                yield return JoinParts(modifierText, "event", SingleLine(evt.Type.ToString()), ExplicitOf(evt.ExplicitInterfaceSpecifier) + evt.Identifier.Text);
                break;
            case EventFieldDeclarationSyntax eventField:
                foreach (var variable in eventField.Declaration.Variables)
                    yield return JoinParts(modifierText, "event", SingleLine(eventField.Declaration.Type.ToString()), variable.Identifier.Text);
                break;
            case FieldDeclarationSyntax field:
                var isConst = modifiers.Contains("const");
                var isPrivate = modifiers.Contains("private");
                if (!includePrivate || isConst || !isPrivate)
                {
                    foreach (var variable in field.Declaration.Variables)
                    {
                        var line = JoinParts(modifierText, SingleLine(field.Declaration.Type.ToString()), variable.Identifier.Text);
                        yield return isConst && variable.Initializer is not null
                            ? line + " = " + SingleLine(variable.Initializer.Value.ToString())
                            : line;
                    }
                }

                break;
            case OperatorDeclarationSyntax op:
                yield return JoinParts(modifierText, SingleLine(op.ReturnType.ToString()), "operator " + op.OperatorToken.Text + SingleLine(op.ParameterList.ToString()));
                break;
            case ConversionOperatorDeclarationSyntax conversion:
                yield return JoinParts(modifierText, "operator " + conversion.ImplicitOrExplicitKeyword.Text, SingleLine(conversion.Type.ToString()) + SingleLine(conversion.ParameterList.ToString()));
                break;
            case EnumMemberDeclarationSyntax enumMember:
                yield return enumMember.EqualsValue is null
                    ? enumMember.Identifier.Text
                    : enumMember.Identifier.Text + " = " + SingleLine(enumMember.EqualsValue.ToString());
                break;
            case BaseTypeDeclarationSyntax nested:
                yield return JoinParts(modifierText, KindOf(nested), nested.Identifier.Text);
                break;
            case DelegateDeclarationSyntax delegateDeclaration:
                yield return JoinParts(modifierText, "delegate", SingleLine(delegateDeclaration.ReturnType.ToString()), delegateDeclaration.Identifier.Text + GenericsOf(delegateDeclaration.TypeParameterList) + SingleLine(delegateDeclaration.ParameterList.ToString()));
                break;
            default:
                break;
        }
    }

    /// <summary>The declaration kind word: class, record, struct, interface, or enum.</summary>
    private static string KindOf(BaseTypeDeclarationSyntax type) => type switch
    {
        RecordDeclarationSyntax => "record",
        ClassDeclarationSyntax => "class",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        _ => "type",
    };

    /// <summary>The modifiers of <paramref name="member"/> as written.</summary>
    private static string[] ModifiersOf(MemberDeclarationSyntax member) =>
        member.Modifiers.Select(token => token.Text).ToArray();

    /// <summary>An explicit interface qualifier as written, with its trailing dot, or empty.</summary>
    private static string ExplicitOf(ExplicitInterfaceSpecifierSyntax? specifier) =>
        specifier is null ? "" : SingleLine(specifier.ToString()) + ".";

    /// <summary>The type parameter list as written, or empty.</summary>
    private static string GenericsOf(TypeParameterListSyntax? parameters) =>
        parameters is null ? "" : SingleLine(parameters.ToString());

    /// <summary>The accessor shape of a property or indexer: <c>{ get; }</c>, <c>{ get; private set; }</c>, and so on.</summary>
    private static string AccessorShapeOf(AccessorListSyntax? accessors)
    {
        if (accessors is null)
            return "{ get; }";
        var shapes = new List<string>();
        foreach (var accessor in accessors.Accessors)
        {
            var head = string.Join(" ", accessor.Modifiers.Select(token => token.Text));
            shapes.Add((head.Length == 0 ? "" : head + " ") + accessor.Keyword.Text + ";");
        }

        return "{ " + string.Join(" ", shapes) + " }";
    }

    /// <summary>The non-empty parts joined with single spaces.</summary>
    private static string JoinParts(params string[] parts) =>
        string.Join(" ", parts.Where(part => part.Length > 0));

    /// <summary><paramref name="text"/> on one line: every whitespace run reads as one space.</summary>
    private static string SingleLine(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    ///     The active guard patterns that intersect the slice: a normalized pattern counts when it matches an
    ///     owned file, an owning project file, any counted referenced symbol's declaring file, or a test fixture
    ///     file. Patterns that do not normalize are skipped, as a registration would have refused them.
    /// </summary>
    private static string[] ActiveGuardsOf(
        IReadOnlyList<string>? activeGuardPatterns,
        IReadOnlyList<RepoPath> ownedFiles,
        IReadOnlyList<ProjectNode> owners,
        IReadOnlyList<BriefSymbolEntry> symbols,
        IReadOnlyList<BriefTestFixture> fixtures,
        Dictionary<INamedTypeSymbol, int> counts,
        RepoRoot root)
    {
        if (activeGuardPatterns is null || activeGuardPatterns.Count == 0)
            return [];

        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ownedFiles)
            candidates.Add(file.Relative);
        foreach (var owner in owners)
            candidates.Add(owner.Path.Relative);
        foreach (var symbol in symbols)
        {
            if (symbol.File.Length > 0)
                candidates.Add(symbol.File);
        }

        foreach (var type in counts.Keys)
        {
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                if (reference.SyntaxTree.FilePath is { } path && root.Contains(path))
                    candidates.Add(root.PathOf(path).Relative);
            }
        }

        foreach (var fixture in fixtures)
            candidates.Add(fixture.File);

        var matched = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var pattern in activeGuardPatterns)
        {
            if (!PathPattern.Normalize(pattern, out var normalized))
                continue;
            if (candidates.Any(candidate => PathPattern.Matches(normalized, candidate)))
                matched.Add(normalized);
        }

        return [.. matched];
    }

    /// <summary>
    ///     One metadata line for <paramref name="project"/>'s target frameworks, read from its restore assets when
    ///     present (the restore output names every target the project member builds) and from its project file text
    ///     otherwise. A project with neither names no framework.
    /// </summary>
    private static string TargetFrameworkLine(ProjectNode project)
    {
        var frameworks = FrameworksOf(project);
        return frameworks.Count == 0
            ? $"{project.Name}: (none found)"
            : $"{project.Name}: {string.Join(", ", frameworks)}";
    }

    /// <summary>The target frameworks of <paramref name="project"/>, sorted, from its restore assets or project file.</summary>
    private static List<string> FrameworksOf(ProjectNode project)
    {
        try
        {
            if (File.Exists(project.AssetsFile.Absolute))
            {
                using var assets = JsonDocument.Parse(File.ReadAllText(project.AssetsFile.Absolute));
                if (assets.RootElement.TryGetProperty("targets", out var targets)
                    && targets.ValueKind == JsonValueKind.Object)
                {
                    var frameworks = targets.EnumerateObject()
                        .Select(entry => entry.Name.Split('/')[0])
                        .Where(framework => framework.Length > 0)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)
                        .ToList();
                    if (frameworks.Count > 0)
                        return frameworks;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
        }

        try
        {
            if (!File.Exists(project.Path.Absolute))
                return [];
            var document = XDocument.Load(project.Path.Absolute);
            var frameworks = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var element in document.Descendants().Where(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks"))
            {
                foreach (var framework in element.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!framework.Contains('$'))
                        frameworks.Add(framework);
                }
            }

            return [.. frameworks];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Xml.XmlException)
        {
            return [];
        }
    }

    /// <summary>
    ///     The ranked cross-stack contract surface entries intersecting the owned files, following contract edges
    ///     from the owned files to the files they reach until no edge adds a file.
    /// </summary>
    /// <param name="contracts">The contract index, or null when none was built.</param>
    /// <param name="ownedFiles">The files the slice owns.</param>
    private static List<string> ContractSurfaceOf(ContractIndex? contracts, IReadOnlyList<RepoPath> ownedFiles)
    {
        if (contracts is null)
            return [];

        var reached = new HashSet<string>(ownedFiles.Select(file => file.Relative), StringComparer.OrdinalIgnoreCase);
        var frontier = new HashSet<string>(reached, StringComparer.OrdinalIgnoreCase);
        while (frontier.Count > 0)
        {
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var edge in contracts.Edges)
            {
                if (frontier.Contains(edge.SourcePath) && reached.Add(edge.TargetPath))
                    next.Add(edge.TargetPath);
                if (frontier.Contains(edge.TargetPath) && reached.Add(edge.SourcePath))
                    next.Add(edge.SourcePath);
            }

            frontier = next;
        }

        var lines = new List<string>();
        if (!contracts.IsComplete)
            lines.Add("contract indexing incomplete: the contract surface may be partial");

        foreach (var edge in contracts.Edges
                     .Where(edge => reached.Contains(edge.SourcePath) || reached.Contains(edge.TargetPath))
                     .OrderByDescending(edge => edge.Confidence)
                     .ThenBy(edge => edge.SourcePath, StringComparer.Ordinal)
                     .ThenBy(edge => edge.Relation, StringComparer.Ordinal)
                     .ThenBy(edge => edge.TargetPath, StringComparer.Ordinal))
        {
            var confidence = (int)Math.Round(edge.Confidence * 100);
            lines.Add($"{edge.SourceKind} {edge.SourcePath} {edge.Relation} {edge.TargetKind} {edge.TargetPath} ({edge.Provenance}, confidence {confidence}%)");
        }

        foreach (var operation in contracts.Operations
                     .Where(operation => reached.Contains(operation.DocumentPath))
                     .OrderBy(operation => operation.Method, StringComparer.Ordinal)
                     .ThenBy(operation => operation.NormalizedRoute, StringComparer.Ordinal)
                     .ThenBy(operation => operation.DocumentPath, StringComparer.Ordinal))
        {
            lines.Add(operation.OperationId is { Length: > 0 } operationId
                ? $"{operation.Method} {operation.NormalizedRoute} ({operation.DocumentPath}, {operationId})"
                : $"{operation.Method} {operation.NormalizedRoute} ({operation.DocumentPath})");
        }

        foreach (var change in contracts.Changes
                     .Where(change => reached.Contains(change.Key) || reached.Any(file => change.Key.Contains(file, StringComparison.OrdinalIgnoreCase)))
                     .OrderByDescending(change => change.IsBreaking)
                     .ThenBy(change => change.Kind, StringComparer.Ordinal)
                     .ThenBy(change => change.Key, StringComparer.Ordinal))
        {
            lines.Add(change.IsBreaking
                ? $"breaking {change.Kind} {change.Key}: {change.Summary} ({change.Provenance})"
                : $"{change.Kind} {change.Key}: {change.Summary} ({change.Provenance})");
        }

        return [.. lines.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The exact size of one rendering of the pack: the larger of its text and JSON byte counts, at a fixed point over the used-byte count and truncation flag each rendering carries.</summary>
    /// <param name="data">The pack lists to measure.</param>
    /// <param name="budgetBytes">The byte budget the truncated flag answers against.</param>
    /// <param name="omittedAny">True when an earlier entry was already omitted for the budget.</param>
    private static (int Used, bool Truncated) MeasureOf(RenderData data, int budgetBytes, bool omittedAny)
    {
        var used = 0;
        var truncated = omittedAny;
        for (var iteration = 0; iteration < 8; iteration++)
        {
            var next = Math.Max(
                Encoding.UTF8.GetByteCount(TextOf(data, used, truncated)),
                JsonBytesOf(data, used, truncated));
            var nextTruncated = omittedAny || next > budgetBytes;
            if (next == used && nextTruncated == truncated)
                return (next, nextTruncated);
            used = next;
            truncated = nextTruncated;
        }

        return (used, truncated);
    }

    /// <summary>
    ///     The text rendering of the pack, line for line the form the brief renderer prints: the header, the baseline
    ///     lines, the truncation note, then the referenced symbols, test fixtures, and contract surface sections.
    /// </summary>
    /// <param name="data">The pack lists to render.</param>
    /// <param name="usedBytes">The used-byte count the header carries.</param>
    /// <param name="truncated">Whether the header and note carry the truncation mark.</param>
    private static string TextOf(RenderData data, int usedBytes, bool truncated)
    {
        var text = new StringBuilder();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        text.Append(
            inv,
            $"fuse: {data.OwnedFiles.Count} owned file(s), {data.OwningProjects.Count} owning project(s), {data.ReferencedSymbols.Count} referenced symbol(s), {data.TestFixtures.Count} test fixture(s) ({usedBytes} of {data.BudgetBytes} bytes{(truncated ? ", truncated" : "")})");
        foreach (var line in BaselineLines(data))
            text.Append('\n').Append(line);
        if (truncated)
            text.Append("\nlower-priority symbols, contract surface entries, and fixtures were omitted to stay within the budget");

        if (data.ReferencedSymbols.Count > 0)
        {
            text.Append("\n  referenced symbols:");
            foreach (var symbol in data.ReferencedSymbols)
            {
                text.Append(inv, $"\n  {symbol.Symbol} ({symbol.Project}, {symbol.File})");
                foreach (var member in symbol.Members)
                    text.Append(inv, $"\n    {member}");
            }
        }

        if (data.TestFixtures.Count > 0)
        {
            text.Append("\n  test fixtures:");
            foreach (var fixture in data.TestFixtures)
            {
                text.Append(inv, $"\n  {fixture.TypeName} ({fixture.Project}, {fixture.File})");
                foreach (var member in fixture.Members)
                    text.Append(inv, $"\n    {member}");
            }
        }

        if (data.ContractSurface is { Count: > 0 })
        {
            text.Append("\n  contract surface:");
            foreach (var entry in data.ContractSurface)
                text.Append(inv, $"\n    {entry}");
        }

        return text.ToString();
    }

    /// <summary>The baseline lines every brief carries: owned files and project metadata, guards included.</summary>
    /// <param name="data">The pack lists to render.</param>
    private static IEnumerable<string> BaselineLines(RenderData data)
    {
        foreach (var file in data.OwnedFiles)
            yield return "  " + file;
        if (data.OwningProjects.Count > 0)
            yield return "  owning projects: " + string.Join(", ", data.OwningProjects);
        if (data.TargetFrameworks.Count > 0)
            yield return "  target frameworks: " + string.Join(", ", data.TargetFrameworks);
        if (data.ProjectReferences.Count > 0)
            yield return "  project references: " + string.Join(", ", data.ProjectReferences);
        if (data.AllowedDependencies.Count > 0)
            yield return "  allowed dependencies: " + string.Join(", ", data.AllowedDependencies);
        if (data.DisallowedDependencies.Count > 0)
            yield return "  disallowed dependencies: " + string.Join(", ", data.DisallowedDependencies);
        if (data.FrontendRoots.Count > 0)
            yield return "  frontend roots: " + string.Join(", ", data.FrontendRoots);
        if (data.ActiveGuards.Count > 0)
            yield return "  active guards: " + string.Join(", ", data.ActiveGuards);
    }

    /// <summary>
    ///     The byte count of the JSON serialization of the pack, written property by property in the wire order with
    ///     the default JSON encoder, so the count matches the serialization the client receives byte for byte.
    /// </summary>
    /// <param name="data">The pack lists to measure.</param>
    /// <param name="usedBytes">The used-byte count the report carries.</param>
    /// <param name="truncated">Whether the report carries the truncation flag.</param>
    private static int JsonBytesOf(RenderData data, int usedBytes, bool truncated)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("budgetBytes", data.BudgetBytes);
            json.WriteNumber("usedBytes", usedBytes);
            json.WriteBoolean("truncated", truncated);
            WriteStringArray(json, "ownedFiles", data.OwnedFiles);
            WriteStringArray(json, "owningProjects", data.OwningProjects);
            WriteStringArray(json, "projectReferences", data.ProjectReferences);
            WriteStringArray(json, "activeGuards", data.ActiveGuards);
            json.WritePropertyName("referencedSymbols");
            json.WriteStartArray();
            foreach (var symbol in data.ReferencedSymbols)
            {
                json.WriteStartObject();
                json.WriteString("symbol", symbol.Symbol ?? "");
                json.WriteString("project", symbol.Project ?? "");
                json.WriteString("file", symbol.File ?? "");
                json.WriteNumber("referenceCount", symbol.ReferenceCount);
                WriteStringArray(json, "members", symbol.Members);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WritePropertyName("testFixtures");
            json.WriteStartArray();
            foreach (var fixture in data.TestFixtures)
            {
                json.WriteStartObject();
                json.WriteString("typeName", fixture.TypeName ?? "");
                json.WriteString("project", fixture.Project ?? "");
                json.WriteString("file", fixture.File ?? "");
                WriteStringArray(json, "members", fixture.Members);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            WriteStringArray(json, "targetFrameworks", data.TargetFrameworks);
            WriteStringArray(json, "allowedDependencies", data.AllowedDependencies);
            WriteStringArray(json, "disallowedDependencies", data.DisallowedDependencies);
            if (data.ContractSurface is not null)
                WriteStringArray(json, "contractSurface", data.ContractSurface);
            WriteStringArray(json, "frontendRoots", data.FrontendRoots);
            json.WriteEndObject();
        }

        return buffer.WrittenCount;
    }

    /// <summary>Writes one string-array property.</summary>
    /// <param name="json">The writer to write to.</param>
    /// <param name="name">The property name.</param>
    /// <param name="values">The values to write.</param>
    private static void WriteStringArray(Utf8JsonWriter json, string name, IReadOnlyList<string> values)
    {
        json.WritePropertyName(name);
        json.WriteStartArray();
        foreach (var value in values)
            json.WriteStringValue(value ?? "");
        json.WriteEndArray();
    }

    /// <summary>The pack lists one rendering measures: every list the text and JSON forms carry, beside the budget.</summary>
    /// <param name="BudgetBytes">Requested byte budget.</param>
    /// <param name="OwnedFiles">Repository-relative files the slice owns.</param>
    /// <param name="OwningProjects">Projects owning the matched C# files.</param>
    /// <param name="TargetFrameworks">One entry per owning project naming its target frameworks.</param>
    /// <param name="ProjectReferences">Direct project references available to the owning projects.</param>
    /// <param name="AllowedDependencies">Projects a worker in this slice may reference.</param>
    /// <param name="DisallowedDependencies">Projects outside the slice that are neither owners nor allowed dependencies.</param>
    /// <param name="FrontendRoots">Repository-relative directories of frontend packages intersecting the slice.</param>
    /// <param name="ActiveGuards">Active frozen guard patterns intersecting the slice.</param>
    /// <param name="ReferencedSymbols">Compact outlines of external types referenced by the slice.</param>
    /// <param name="TestFixtures">Public and internal test helpers and base classes in the owning test projects.</param>
    /// <param name="ContractSurface">Ranked cross-stack contract entries intersecting the slice, or null when the pack names none.</param>
    private sealed record RenderData(
        int BudgetBytes,
        IReadOnlyList<string> OwnedFiles,
        IReadOnlyList<string> OwningProjects,
        IReadOnlyList<string> TargetFrameworks,
        IReadOnlyList<string> ProjectReferences,
        IReadOnlyList<string> AllowedDependencies,
        IReadOnlyList<string> DisallowedDependencies,
        IReadOnlyList<string> FrontendRoots,
        IReadOnlyList<string> ActiveGuards,
        List<BriefSymbolEntry> ReferencedSymbols,
        List<BriefTestFixture> TestFixtures,
        List<string>? ContractSurface);
}



