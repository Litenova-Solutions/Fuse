using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Evals;

/// <summary>
///     Measures Fuse navigation and refactoring on a repository with no external-tool comparison: warm
///     <c>fuse outline</c> latency in skeleton and types modes with the output compression ratio, warm
///     <c>fuse refs</c> latency for a cross-project symbol, and <c>fuse refactor rename</c> and
///     <c>fuse refactor move</c> preview latency with the ForkChecker verdict, an apply to the working
///     tree, and a <c>dotnet build</c> confirmation. Every applied change is reverted before the suite
///     returns, so the tree is clean again.
/// </summary>
internal static class NavigationRefactorSuite
{
    private const int OutlineRounds = 5;
    private const int RefsRounds = 5;
    private const int RefactorRounds = 3;

    private static readonly JsonSerializerOptions CamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    ///     Runs the refactor suite on <paramref name="repo"/>: outline, refs, rename, and move. The
    ///     repository has to be clean and build at HEAD; both are checked first like the other suites.
    /// </summary>
    /// <param name="repo">The repository under evaluation.</param>
    /// <param name="solution">Its projects, which name the outline directory and the symbol targets.</param>
    /// <returns>The measurements, serialized to <c>refactor-&lt;repo&gt;-&lt;stamp&gt;.json</c> by the caller.</returns>
    public static async Task<object> RunAsync(EvalRepo repo, SolutionInfo solution)
    {
        if (!await repo.IsCleanAsync())
            throw new InvalidOperationException($"{repo.Root} has uncommitted changes; the suite needs a clean tree");
        var head = await repo.BuildAsync();
        if (head.ExitCode != 0)
            throw new InvalidOperationException($"HEAD does not build: {string.Join("; ", head.Errors.Take(3))}");

        var outlineTarget = PickOutlineDirectory(solution);
        var symbol = PickCrossProjectSymbol(solution);
        if (symbol is null)
            throw new InvalidOperationException($"no public type referenced from another project found in {solution.Root}");

        NavigationRefactorResult result;
        try
        {
            var outline = await MeasureOutlineAsync(repo, outlineTarget);
            var find = await MeasureFindAsync(repo, symbol);
            var refs = await MeasureRefsAsync(repo, symbol);
            var path = await MeasurePathAsync(repo, solution);
            var rename = await MeasureRenameAsync(repo, symbol);
            await repo.ResetAsync();
            var move = await MeasureMoveAsync(repo, outlineTarget);
            result = new NavigationRefactorResult(
                "refactor",
                repo.Name,
                await repo.HeadAsync(),
                await repo.VersionAsync(),
                await repo.SdkVersionAsync(),
                outline,
                refs,
                rename,
                move,
                true,
                find,
                path);
        }
        finally
        {
            await repo.ResetAsync();
        }

        result = result with { TreeCleanAfter = await repo.IsCleanAsync() };
        Console.WriteLine(
            $"[refactor] outline skeleton P50 {result.Outline.Skeleton.WallLatency.P50:0} ms ({result.Outline.Skeleton.CompressionRatio:0.0}x), " +
            $"types P50 {result.Outline.Types.WallLatency.P50:0} ms ({result.Outline.Types.CompressionRatio:0.0}x); " +
            $"find P50 {result.Find?.CSharpWallLatency.P50:0} ms / --all P50 {result.Find?.AllAssetsWallLatency.P50:0} ms; " +
            $"refs P50 {result.Refs.WallLatency.P50:0} ms ({result.Refs.References} references, {result.Refs.Implementations} implementations); " +
            $"path P50 {result.Path?.WallLatency.P50:0} ms ({result.Path?.PathCount ?? 0} path(s)); " +
            $"rename preview P50 {result.Rename.Preview.PreviewLatency.P50:0} ms clean {result.Rename.Preview.PreviewClean} build {FormatExit(result.Rename.BuildExitCode)}; " +
            $"move preview P50 {result.Move.Preview.PreviewLatency.P50:0} ms clean {result.Move.Preview.PreviewClean} build {FormatExit(result.Move.BuildExitCode)}");
        return result;
    }

    /// <summary>Formats a nullable exit code for the summary line.</summary>
    /// <param name="exitCode">The exit code, or null when the step was skipped.</param>
    /// <returns>The exit code, or <c>skipped</c> when the step never ran.</returns>
    private static string FormatExit(int? exitCode) => exitCode.HasValue ? exitCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "skipped";

    /// <summary>
    ///     The project directory with the most code sources, which is what the outline measures. Sources are
    ///     grouped by their deepest containing project, so a nested project keeps its own files.
    /// </summary>
    /// <param name="solution">The projects and sources to group.</param>
    /// <returns>The directory, its files in a stable order, and their total size in bytes.</returns>
    private static OutlineTarget PickOutlineDirectory(SolutionInfo solution)
    {
        const int maxSkeletonFiles = 200;
        var sources = solution.CodeSources();
        OutlineTarget? best = null;
        foreach (var project in solution.CodeProjects.OrderBy(p => p, StringComparer.Ordinal))
        {
            var directory = Path.GetDirectoryName(project);
            if (directory is null)
                continue;
            var files = sources
                .Where(f => string.Equals(solution.ProjectOf(f), directory, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            if (files.Count == 0 || files.Count > maxSkeletonFiles)
                continue;
            // fuse outline also covers TypeScript/Svelte files under the directory, so ensure the total outlineable file count fits.
            var totalOutlineFiles = Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories)
                .Count(f =>
                {
                    var ext = Path.GetExtension(f);
                    if (!ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".tsx", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".mts", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".cts", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".svelte", StringComparison.OrdinalIgnoreCase))
                        return false;
                    return !Path.GetRelativePath(directory, f)
                        .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Any(s => s is "bin" or "obj" or "node_modules");
                });
            if (totalOutlineFiles > maxSkeletonFiles)
                continue;
            if (best is null || files.Count > best.Files.Count)
                best = new OutlineTarget(directory, Path.GetRelativePath(solution.Root, directory).Replace('\\', '/'), files, files.Sum(f => new FileInfo(f).Length));
        }

        if (best is null)
        {
            foreach (var group in sources
                .GroupBy(f => Path.GetDirectoryName(f) ?? solution.Root, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var files = group.OrderBy(f => f, StringComparer.Ordinal).ToList();
                if (files.Count == 0 || files.Count > maxSkeletonFiles)
                    continue;
                if (best is null || files.Count > best.Files.Count)
                    best = new OutlineTarget(group.Key, Path.GetRelativePath(solution.Root, group.Key).Replace('\\', '/'), files, files.Sum(f => new FileInfo(f).Length));
            }
        }

        if (best is null || best.Files.Count == 0)
            throw new InvalidOperationException($"no C# project directory with <= {maxSkeletonFiles} files found in {solution.Root}");
        return best;
    }

    /// <summary>
    ///     A public type declared in one project and mentioned in another, addressed by its declaration
    ///     location so the lookup never depends on name uniqueness. An interface wins when one is found,
    ///     so the implementations count is meaningful; otherwise the first public type found is used.
    /// </summary>
    /// <param name="solution">The projects and sources to search.</param>
    /// <returns>The symbol, or null when no public type crosses a project boundary.</returns>
    private static RefsSymbol? PickCrossProjectSymbol(SolutionInfo solution)
    {
        var sources = solution.CodeSources().OrderBy(f => f, StringComparer.Ordinal).ToList();
        var texts = sources.ToDictionary(f => f, File.ReadAllText, StringComparer.OrdinalIgnoreCase);
        RefsSymbol? fallback = null;
        foreach (var file in sources)
        {
            var root = CSharpSyntaxTree.ParseText(texts[file]).GetRoot();
            var namespaceName = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
            foreach (var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                if (type.Parent is not (BaseNamespaceDeclarationSyntax or CompilationUnitSyntax))
                    continue;
                if (!type.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)))
                    continue;
                if (type.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
                    continue;
                var name = type.Identifier.Text;
                var directory = solution.ProjectOf(file);
                var crossProject = sources.Any(f => !string.Equals(solution.ProjectOf(f), directory, StringComparison.OrdinalIgnoreCase)
                    && texts[f].Contains(name, StringComparison.Ordinal));
                if (!crossProject)
                    continue;
                var position = type.Identifier.GetLocation().GetLineSpan().StartLinePosition;
                var candidate = new RefsSymbol(
                    namespaceName is null ? name : $"{namespaceName}.{name}",
                    name,
                    KindOf(type),
                    file,
                    Path.GetRelativePath(solution.Root, file).Replace('\\', '/'),
                    position.Line + 1,
                    position.Character + 1);
                if (type is InterfaceDeclarationSyntax)
                    return candidate;
                fallback ??= candidate;
            }
        }

        return fallback;
    }

    /// <summary>The declaration kind word the result records for a type node.</summary>
    /// <param name="type">The type declaration.</param>
    /// <returns>One of <c>interface</c>, <c>class</c>, <c>struct</c>, <c>record</c>, <c>enum</c>, or <c>type</c>.</returns>
    private static string KindOf(BaseTypeDeclarationSyntax type) => type switch
    {
        InterfaceDeclarationSyntax => "interface",
        ClassDeclarationSyntax => "class",
        StructDeclarationSyntax => "struct",
        RecordDeclarationSyntax => "record",
        EnumDeclarationSyntax => "enum",
        _ => "type",
    };

    /// <summary>
    ///     Warms the engine once, then measures skeleton and types outlines over the target directory: the
    ///     client wall time and the engine's own time per round, plus the text output size against the raw
    ///     source bytes for the compression ratio.
    /// </summary>
    /// <param name="repo">The repository under evaluation.</param>
    /// <param name="target">The directory and files to outline.</param>
    /// <returns>The skeleton and types measurements.</returns>
    private static async Task<NavigationRefactorResult.OutlineMeasure> MeasureOutlineAsync(EvalRepo repo, OutlineTarget target)
    {
        var skeleton = await MeasureOutlineModeAsync(repo, target, types: false);
        var types = await MeasureOutlineModeAsync(repo, target, types: true);
        Console.WriteLine($"[refactor] outline {target.RelativeDirectory}: {target.Files.Count} files, {target.RawSourceBytes} source bytes");
        return new NavigationRefactorResult.OutlineMeasure(target.RelativeDirectory, target.Files.Count, target.RawSourceBytes, skeleton, types);
    }

    /// <summary>Runs one outline mode: a warm call, the timed JSON rounds, and one text call for the byte size.</summary>
    /// <param name="repo">The repository under evaluation.</param>
    /// <param name="target">The directory and files to outline.</param>
    /// <param name="types">True for the one-line-per-type mode, false for the full skeleton.</param>
    /// <returns>The mode's latency, report counts, output size, and compression ratio.</returns>
    private static async Task<NavigationRefactorResult.OutlineModeMeasure> MeasureOutlineModeAsync(EvalRepo repo, OutlineTarget target, bool types)
    {
        string[] args = types ? ["outline", target.Directory, "--types", "--json"] : ["outline", target.Directory, "--json"];
        await repo.FuseTimedAsync(args);
        var wall = new List<double>();
        var engine = new List<double>();
        OutlineReport? report = null;
        for (var i = 0; i < OutlineRounds; i++)
        {
            var run = await repo.FuseTimedAsync(args);
            if (run.ExitCode != 0)
                throw new InvalidOperationException($"fuse outline failed on {target.RelativeDirectory}: {run.Output}");
            report = Parse<OutlineReport>(run.Output);
            wall.Add(run.Milliseconds);
            engine.Add(report.ElapsedMs);
        }

        string[] textArgs = types ? ["outline", target.Directory, "--types"] : ["outline", target.Directory];
        var text = await repo.FuseTimedAsync(textArgs);
        if (text.ExitCode != 0 || report is null)
            throw new InvalidOperationException($"fuse outline failed on {target.RelativeDirectory}: {text.Output}");
        var bytes = System.Text.Encoding.UTF8.GetByteCount(text.Output);
        var ratio = bytes == 0 ? 0 : Math.Round(target.RawSourceBytes / (double)bytes, 2);
        return new NavigationRefactorResult.OutlineModeMeasure(
            LatencyStats.Of(wall),
            LatencyStats.Of(engine),
            report.FileCount,
            report.TypeCount,
            bytes,
            ratio);
    }

    /// <summary>
    ///     Warms the engine once, then measures <c>fuse refs --at</c> with implementations for the
    ///     cross-project symbol: the client wall time and the engine's own time per round, and how many
    ///     definitions, implementations, and references the unsummarized view finds.
    /// </summary>
    /// <param name="repo">The repository under evaluation.</param>
    /// <param name="symbol">The symbol to locate.</param>
    /// <returns>The refs latency and the located counts.</returns>
    private static async Task<NavigationRefactorResult.RefsMeasure> MeasureRefsAsync(EvalRepo repo, RefsSymbol symbol)
    {
        var at = $"{symbol.AbsolutePath}:{symbol.Line}:{symbol.Column}";
        await repo.FuseTimedAsync("refs", "--at", at, "--implementations", "--json");
        var wall = new List<double>();
        var engine = new List<double>();
        SymbolRefsReport? report = null;
        for (var i = 0; i < RefsRounds; i++)
        {
            var run = await repo.FuseTimedAsync("refs", "--at", at, "--implementations", "--json");
            if (run.ExitCode != 0)
                throw new InvalidOperationException($"fuse refs failed on {symbol.QualifiedName}: {run.Output}");
            report = Parse<SymbolRefsReport>(run.Output);
            wall.Add(run.Milliseconds);
            engine.Add(report.ElapsedMs);
        }

        if (report is null)
            throw new InvalidOperationException($"fuse refs returned no report for {symbol.QualifiedName}");
        Console.WriteLine($"[refactor] refs {symbol.QualifiedName} ({symbol.Kind}): {report.Definitions.Length} definitions, {report.Implementations.Length} implementations, {report.References.Length} references");
        return new NavigationRefactorResult.RefsMeasure(
            symbol.QualifiedName,
            symbol.Kind,
            symbol.RelativePath,
            LatencyStats.Of(wall),
            LatencyStats.Of(engine),
            report.Definitions.Length,
            report.Implementations.Length,
            report.References.Length,
            report.TotalReferenceCount);
    }

    /// <summary>Measures warm <c>fuse find</c> (C# only) and <c>fuse find --all</c> (C# plus non-C# assets).</summary>
    private static async Task<NavigationRefactorResult.FindMeasure> MeasureFindAsync(EvalRepo repo, RefsSymbol symbol)
    {
        var query = symbol.ShortName;
        await repo.FuseTimedAsync("find", query, "--json");
        var csWall = new List<double>();
        var csEngine = new List<double>();
        FindReport? csReport = null;
        for (var i = 0; i < RefsRounds; i++)
        {
            var run = await repo.FuseTimedAsync("find", query, "--json");
            if (run.ExitCode != 0)
                throw new InvalidOperationException($"fuse find failed on {query}: {run.Output}");
            csReport = Parse<FindReport>(run.Output);
            csWall.Add(run.Milliseconds);
            csEngine.Add(csReport.ElapsedMs);
        }

        await repo.FuseTimedAsync("find", query, "--all", "--json");
        var allWall = new List<double>();
        var allEngine = new List<double>();
        FindReport? allReport = null;
        for (var i = 0; i < RefsRounds; i++)
        {
            var run = await repo.FuseTimedAsync("find", query, "--all", "--json");
            if (run.ExitCode != 0)
                throw new InvalidOperationException($"fuse find --all failed on {query}: {run.Output}");
            allReport = Parse<FindReport>(run.Output);
            allWall.Add(run.Milliseconds);
            allEngine.Add(allReport.ElapsedMs);
        }

        Console.WriteLine($"[refactor] find {query}: C# P50 {LatencyStats.Of(csWall).P50:0} ms ({csReport?.TotalCount ?? 0} hits), --all P50 {LatencyStats.Of(allWall).P50:0} ms ({allReport?.TotalCount ?? 0} hits)");
        return new NavigationRefactorResult.FindMeasure(
            query,
            LatencyStats.Of(csWall),
            LatencyStats.Of(csEngine),
            csReport?.TotalCount ?? 0,
            LatencyStats.Of(allWall),
            LatencyStats.Of(allEngine),
            allReport?.TotalCount ?? 0);
    }

    /// <summary>Measures warm <c>fuse path</c> between two symbols connected in the solution's call/dependency graph.</summary>
    private static async Task<NavigationRefactorResult.PathMeasure?> MeasurePathAsync(EvalRepo repo, SolutionInfo solution)
    {
        var pair = PickConnectedMethodPair(solution);
        if (pair is null)
            return null;
        var (fromSymbol, toSymbol) = pair.Value;
        var warm = await repo.FuseTimedAsync("path", fromSymbol, toSymbol, "--json");
        if (warm.ExitCode != 0)
            return null;

        var wall = new List<double>();
        var engine = new List<double>();
        SymbolPathReport? report = null;
        for (var i = 0; i < RefactorRounds; i++)
        {
            var run = await repo.FuseTimedAsync("path", fromSymbol, toSymbol, "--json");
            if (run.ExitCode != 0)
                break;
            report = Parse<SymbolPathReport>(run.Output);
            wall.Add(run.Milliseconds);
            engine.Add(report.ElapsedMs);
        }

        if (report is null || wall.Count == 0)
            return null;
        Console.WriteLine($"[refactor] path {fromSymbol} -> {toSymbol}: P50 {LatencyStats.Of(wall).P50:0} ms, {report.Paths.Length} path(s), shortest {report.Paths.FirstOrDefault()?.HopCount ?? 0} hop(s)");
        return new NavigationRefactorResult.PathMeasure(
            fromSymbol,
            toSymbol,
            LatencyStats.Of(wall),
            LatencyStats.Of(engine),
            report.Paths.Length,
            report.Paths.FirstOrDefault()?.HopCount ?? 0);
    }

    /// <summary>Finds two declared methods in the same type where one invokes the other, giving a deterministic path target.</summary>
    private static (string From, string To)? PickConnectedMethodPair(SolutionInfo solution)
    {
        foreach (var file in solution.CodeSources().OrderBy(f => f, StringComparer.Ordinal))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            var ns = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (type.Parent is not (BaseNamespaceDeclarationSyntax or CompilationUnitSyntax))
                    continue;
                if (type.TypeParameterList is not null)
                    continue;
                var typeName = ns is null ? type.Identifier.Text : $"{ns}.{type.Identifier.Text}";
                var methods = type.Members.OfType<MethodDeclarationSyntax>()
                    .Where(m => m.TypeParameterList is null && m.Body is not null)
                    .GroupBy(m => m.Identifier.Text, StringComparer.Ordinal)
                    .Where(g => g.Count() == 1)
                    .Select(g => g.First())
                    .ToList();
                var methodNames = methods.Select(m => m.Identifier.Text).ToHashSet(StringComparer.Ordinal);
                foreach (var caller in methods)
                {
                    foreach (var inv in caller.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        var callee = inv.Expression switch
                        {
                            IdentifierNameSyntax id => id.Identifier.Text,
                            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => ma.Name.Identifier.Text,
                            _ => null,
                        };
                        if (callee is not null && !string.Equals(callee, caller.Identifier.Text, StringComparison.Ordinal) && methodNames.Contains(callee))
                            return ($"{typeName}.{caller.Identifier.Text}", $"{typeName}.{callee}");
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    ///     Measures the rename preview, then applies it and confirms <c>dotnet build</c> exits 0 when the
    ///     ForkChecker verdict the plan carries is clean: <c>IsClean</c> with no conflicts and no
    ///     introduced errors. A plan that is not clean is recorded and never applied.
    /// </summary>
    /// <param name="repo">The repository under evaluation.</param>
    /// <param name="symbol">The symbol to rename.</param>
    /// <returns>The preview verdict, and the apply and build outcomes when the plan was clean.</returns>
    private static async Task<NavigationRefactorResult.RenameMeasure> MeasureRenameAsync(EvalRepo repo, RefsSymbol symbol)
    {
        var newName = $"{symbol.ShortName}EvalRenamed";
        var at = $"{symbol.AbsolutePath}:{symbol.Line}:{symbol.Column}";
        var preview = await MeasurePreviewAsync(repo, ["refactor", "rename", "--at", at, "--to", newName, "--json"]);
        int? applyExit = null;
        int? buildExit = null;
        IReadOnlyList<string> buildErrors = [];
        if (preview.PreviewClean)
        {
            var apply = await repo.FuseTimedAsync("refactor", "rename", "--at", at, "--to", newName, "--apply");
            applyExit = apply.ExitCode;
            if (apply.ExitCode == 0)
            {
                var build = await repo.BuildAsync();
                buildExit = build.ExitCode;
                buildErrors = build.Errors.Take(5).ToList();
            }
        }

        Console.WriteLine($"[refactor] rename {symbol.QualifiedName} to {newName}: clean {preview.PreviewClean}, build {FormatExit(buildExit)}");
        return new NavigationRefactorResult.RenameMeasure(symbol.QualifiedName, newName, preview, applyExit, buildExit, buildErrors);
    }

    /// <summary>
    ///     Measures the move preview for the smallest single-type file of the outline directory, moved into
    ///     an <c>EvalMove</c> folder of its own project, then applies it and confirms <c>dotnet build</c>
    ///     exits 0 when the ForkChecker verdict the plan carries is clean. A plan that is not clean is
    ///     recorded and never applied.
    /// </summary>
    /// <param name="repo">The repository under evaluation.</param>
    /// <param name="target">The outline directory the moved file comes from.</param>
    /// <returns>The preview verdict, and the apply and build outcomes when the plan was clean.</returns>
    private static async Task<NavigationRefactorResult.MoveMeasure> MeasureMoveAsync(EvalRepo repo, OutlineTarget target)
    {
        var candidates = target.Files
            .OrderBy(f => new FileInfo(f).Length)
            .Select(f =>
            {
                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(f)).GetRoot();
                var types = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToList();
                var hasNamespace = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Any();
                var single = types.Count == 1 ? types[0] : null;
                var nonPartial = single is not null && !single.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));
                var isInternal = single is not null && single.Modifiers.Any(m => m.IsKind(SyntaxKind.InternalKeyword));
                return (File: f, HasNamespace: hasNamespace, NonPartialSingle: nonPartial, IsInternal: isInternal);
            })
            .ToList();
        var source = candidates.FirstOrDefault(c => c.HasNamespace && c.NonPartialSingle && c.IsInternal).File
            ?? candidates.FirstOrDefault(c => c.HasNamespace && c.NonPartialSingle).File
            ?? target.Files.OrderBy(f => f, StringComparer.Ordinal).First();
        var destination = Path.Combine(target.Directory, "EvalMove", Path.GetFileName(source));
        Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? target.Directory);
        var preview = await MeasurePreviewAsync(repo, ["refactor", "move", source, "--to", destination, "--json"]);
        int? applyExit = null;
        int? buildExit = null;
        IReadOnlyList<string> buildErrors = [];
        if (preview.PreviewClean)
        {
            var apply = await repo.FuseTimedAsync("refactor", "move", source, "--to", destination, "--apply");
            applyExit = apply.ExitCode;
            if (apply.ExitCode == 0)
            {
                var build = await repo.BuildAsync();
                buildExit = build.ExitCode;
                buildErrors = build.Errors.Take(5).ToList();
            }
        }

        Console.WriteLine($"[refactor] move {Path.GetRelativePath(repo.Root, source).Replace('\\', '/')}: clean {preview.PreviewClean}, build {FormatExit(buildExit)}");
        return new NavigationRefactorResult.MoveMeasure(
            Path.GetRelativePath(repo.Root, source).Replace('\\', '/'),
            Path.GetRelativePath(repo.Root, destination).Replace('\\', '/'),
            preview,
            applyExit,
            buildExit,
            buildErrors);
    }

    /// <summary>Runs a warm preview and the timed preview rounds, and reads the ForkChecker verdict the last plan carries.</summary>
    /// <param name="repo">The repository under evaluation.</param>
    /// <param name="previewArgs">The preview command line, ending in <c>--json</c>.</param>
    /// <returns>The preview latency and verdict.</returns>
    private static async Task<NavigationRefactorResult.RefactorPreviewMeasure> MeasurePreviewAsync(EvalRepo repo, string[] previewArgs)
    {
        await repo.FuseTimedAsync(previewArgs);
        var wall = new List<double>();
        var engine = new List<double>();
        RefactorPlanReport? plan = null;
        for (var i = 0; i < RefactorRounds; i++)
        {
            var run = await repo.FuseTimedAsync(previewArgs);
            if (run.ExitCode is not (0 or 1))
                throw new InvalidOperationException($"fuse {previewArgs[1]} preview failed: {run.Output}");
            plan = Parse<RefactorPlanReport>(run.Output);
            wall.Add(run.Milliseconds);
            engine.Add(plan.ElapsedMs);
        }

        if (plan is null)
            throw new InvalidOperationException($"fuse {previewArgs[1]} preview returned no plan");
        return new NavigationRefactorResult.RefactorPreviewMeasure(
            LatencyStats.Of(wall),
            LatencyStats.Of(engine),
            plan.IsClean && plan.IntroducedErrors.Length == 0 && plan.Conflicts.Length == 0,
            plan.Edits.Length,
            plan.Moves.Length,
            plan.Deletes.Length,
            plan.IntroducedErrors.Length,
            plan.OtherFileMentions.Length,
            [.. plan.Conflicts.Select(c => c.Kind)]);
    }

    /// <summary>Reads a <c>--json</c> answer, skipping any non-JSON lines the client printed around it.</summary>
    /// <param name="output">The combined standard output and error of the fuse call.</param>
    /// <returns>The parsed report.</returns>
    private static T Parse<T>(string output)
    {
        var text = output.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new InvalidOperationException($"expected a JSON object, got: {output}");
        var parsed = JsonSerializer.Deserialize<T>(text[start..(end + 1)], CamelCase);
        if (parsed is null)
            throw new InvalidOperationException($"expected a JSON object, got: {output}");
        return parsed;
    }

    /// <summary>The outline directory: its absolute path, its repository-relative path, and its files.</summary>
    /// <param name="Directory">The absolute project directory.</param>
    /// <param name="RelativeDirectory">The repository-relative directory with forward slashes.</param>
    /// <param name="Files">The code sources in the directory, in a stable order.</param>
    /// <param name="RawSourceBytes">The total file size in bytes.</param>
    private sealed record OutlineTarget(string Directory, string RelativeDirectory, List<string> Files, long RawSourceBytes);

    /// <summary>A cross-project symbol addressed by its declaration location.</summary>
    /// <param name="QualifiedName">The namespace and type name.</param>
    /// <param name="ShortName">The type name without its namespace.</param>
    /// <param name="Kind">The declaration kind word.</param>
    /// <param name="AbsolutePath">The absolute declaring file path.</param>
    /// <param name="RelativePath">The repository-relative declaring file path with forward slashes.</param>
    /// <param name="Line">The 1-based line of the declared name.</param>
    /// <param name="Column">The 1-based column of the declared name.</param>
    private sealed record RefsSymbol(string QualifiedName, string ShortName, string Kind, string AbsolutePath, string RelativePath, int Line, int Column);
}

/// <summary>
///     Measurements from the <c>refactor</c> eval suite: warm <c>fuse outline</c> latency in skeleton and
///     types modes with the output compression ratio, warm <c>fuse refs</c> latency for a cross-project
///     symbol, and <c>fuse refactor rename</c> and <c>fuse refactor move</c> preview latency with the
///     ForkChecker verdict, the apply outcome, and the <c>dotnet build</c> confirmation.
/// </summary>
/// <param name="Suite">Always <c>refactor</c>, which names the result file.</param>
/// <param name="Repo">The repository the numbers were measured on.</param>
/// <param name="Commit">The commit the repository was measured at.</param>
/// <param name="FuseBuild">The fuse build under test.</param>
/// <param name="DotnetSdk">The .NET SDK version <c>dotnet</c> resolved inside the repository.</param>
/// <param name="Outline">The skeleton and types outline measurements.</param>
/// <param name="Refs">The cross-project symbol lookup measurement.</param>
/// <param name="Rename">The rename preview, apply, and build confirmation.</param>
/// <param name="Move">The move preview, apply, and build confirmation.</param>
/// <param name="TreeCleanAfter">True when the tree was clean again after reverting every applied change.</param>
internal sealed record NavigationRefactorResult(
    string Suite,
    string Repo,
    string Commit,
    string FuseBuild,
    string DotnetSdk,
    NavigationRefactorResult.OutlineMeasure Outline,
    NavigationRefactorResult.RefsMeasure Refs,
    NavigationRefactorResult.RenameMeasure Rename,
    NavigationRefactorResult.MoveMeasure Move,
    bool TreeCleanAfter,
    NavigationRefactorResult.FindMeasure? Find = null,
    NavigationRefactorResult.PathMeasure? Path = null)
{
    /// <summary>Warm <c>fuse find</c> (C# only) and <c>fuse find --all</c> (C# plus non-C# assets) latency and hit counts.</summary>
    internal sealed record FindMeasure(
        string Query,
        LatencyStats CSharpWallLatency,
        LatencyStats CSharpEngineLatency,
        int CSharpTotalCount,
        LatencyStats AllAssetsWallLatency,
        LatencyStats AllAssetsEngineLatency,
        int AllAssetsTotalCount);

    /// <summary>Warm <c>fuse path</c> latency and resolved path counts.</summary>
    internal sealed record PathMeasure(
        string FromSymbol,
        string ToSymbol,
        LatencyStats WallLatency,
        LatencyStats EngineLatency,
        int PathCount,
        int ShortestHops);
    /// <summary>The outline measurements over one project directory.</summary>
    /// <param name="Directory">The repository-relative directory outlined, with forward slashes.</param>
    /// <param name="FileCount">How many code sources the directory holds.</param>
    /// <param name="RawSourceBytes">Their total file size in bytes.</param>
    /// <param name="Skeleton">The full skeleton measurement.</param>
    /// <param name="Types">The one-line-per-type measurement.</param>
    internal sealed record OutlineMeasure(
        string Directory,
        int FileCount,
        long RawSourceBytes,
        OutlineModeMeasure Skeleton,
        OutlineModeMeasure Types);

    /// <summary>One outline mode: latency, report counts, output size, and compression.</summary>
    /// <param name="WallLatency">The client wall time per round.</param>
    /// <param name="EngineLatency">The engine's own time per round.</param>
    /// <param name="ReportFileCount">The files the report outlines.</param>
    /// <param name="ReportTypeCount">The types the report counts.</param>
    /// <param name="OutputBytes">The text answer size in bytes.</param>
    /// <param name="CompressionRatio">The raw source bytes per outline byte.</param>
    internal sealed record OutlineModeMeasure(
        LatencyStats WallLatency,
        LatencyStats EngineLatency,
        int ReportFileCount,
        int ReportTypeCount,
        long OutputBytes,
        double CompressionRatio);

    /// <summary>The cross-project symbol lookup: latency and what the unsummarized view found.</summary>
    /// <param name="Symbol">The qualified type name looked up.</param>
    /// <param name="Kind">The declaration kind word.</param>
    /// <param name="DeclaringFile">The repository-relative declaring file with forward slashes.</param>
    /// <param name="WallLatency">The client wall time per round.</param>
    /// <param name="EngineLatency">The engine's own time per round.</param>
    /// <param name="Definitions">How many definitions the view found.</param>
    /// <param name="Implementations">How many implementations, overrides, and derived types the view found.</param>
    /// <param name="References">How many references the view found.</param>
    /// <param name="TotalReferenceCount">How many references exist in total.</param>
    internal sealed record RefsMeasure(
        string Symbol,
        string Kind,
        string DeclaringFile,
        LatencyStats WallLatency,
        LatencyStats EngineLatency,
        int Definitions,
        int Implementations,
        int References,
        int TotalReferenceCount);

    /// <summary>One refactor operation preview: latency and the ForkChecker verdict the plan carries.</summary>
    /// <param name="PreviewLatency">The client wall time per preview round.</param>
    /// <param name="PreviewEngineLatency">The engine's own time per preview round.</param>
    /// <param name="PreviewClean">True when the plan is clean with no conflicts and no introduced errors.</param>
    /// <param name="PreviewEdits">How many files the plan edits.</param>
    /// <param name="PreviewMoves">How many files the plan moves.</param>
    /// <param name="PreviewDeletes">How many files the plan deletes.</param>
    /// <param name="IntroducedErrors">How many errors the ForkChecker verification found.</param>
    /// <param name="OtherFileMentions">How many non-C# files mention a changed name.</param>
    /// <param name="ConflictKinds">The conflict kinds the plan holds.</param>
    internal sealed record RefactorPreviewMeasure(
        LatencyStats PreviewLatency,
        LatencyStats PreviewEngineLatency,
        bool PreviewClean,
        int PreviewEdits,
        int PreviewMoves,
        int PreviewDeletes,
        int IntroducedErrors,
        int OtherFileMentions,
        IReadOnlyList<string> ConflictKinds);

    /// <summary>The rename measurement: preview verdict, apply outcome, and build confirmation.</summary>
    /// <param name="Symbol">The qualified type name renamed.</param>
    /// <param name="NewName">The name it was renamed to.</param>
    /// <param name="Preview">The preview latency and verdict.</param>
    /// <param name="ApplyExitCode">The <c>--apply</c> exit code, or null when the plan was not clean.</param>
    /// <param name="BuildExitCode">The <c>dotnet build</c> exit code after applying, or null when skipped.</param>
    /// <param name="BuildErrors">The first build errors, if any.</param>
    internal sealed record RenameMeasure(
        string Symbol,
        string NewName,
        RefactorPreviewMeasure Preview,
        int? ApplyExitCode,
        int? BuildExitCode,
        IReadOnlyList<string> BuildErrors);

    /// <summary>The move measurement: preview verdict, apply outcome, and build confirmation.</summary>
    /// <param name="Source">The repository-relative source path with forward slashes.</param>
    /// <param name="Destination">The repository-relative destination path with forward slashes.</param>
    /// <param name="Preview">The preview latency and verdict.</param>
    /// <param name="ApplyExitCode">The <c>--apply</c> exit code, or null when the plan was not clean.</param>
    /// <param name="BuildExitCode">The <c>dotnet build</c> exit code after applying, or null when skipped.</param>
    /// <param name="BuildErrors">The first build errors, if any.</param>
    internal sealed record MoveMeasure(
        string Source,
        string Destination,
        RefactorPreviewMeasure Preview,
        int? ApplyExitCode,
        int? BuildExitCode,
        IReadOnlyList<string> BuildErrors);
}
