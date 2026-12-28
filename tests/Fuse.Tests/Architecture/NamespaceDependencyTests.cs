using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Tests.Architecture;

/// <summary>
///     Enforces the dependency rules in <c>site/docs/architecture.html</c>: every namespace under <c>src/Fuse</c> has a row,
///     uses only the namespaces its row allows, no namespace that runs in the client reaches Roslyn or MSBuild, and no
///     two namespaces depend on each other. The table here and the one on that page change together.
/// </summary>
/// <remarks>
///     A file's namespace comes from its <c>namespace</c> line. What it uses comes from its syntax: every <c>Fuse.X</c>,
///     <c>Microsoft.CodeAnalysis</c> and <c>Microsoft.Build</c> name in a <c>using</c> directive or a fully qualified
///     reference, plus every simple name of a type declared in an enclosing namespace, which C# resolves without a
///     <c>using</c> (a file in <c>Fuse.Check.Pipeline</c> sees the types of <c>Fuse.Check</c>). Comments and strings are
///     not code, so a name in them is not a use.
/// </remarks>
public class NamespaceDependencyTests
{
    private const string Roslyn = "Microsoft.CodeAnalysis";
    private const string MsBuild = "Microsoft.Build";
    private const string Rule2 = "rule 2 of site/docs/architecture.html: no client namespace uses Microsoft.CodeAnalysis, Microsoft.Build, or a Fuse namespace that does";

    private static readonly string[] Foundation = ["Fuse.Identity", "Fuse.Paths", "Fuse.Failures", "Fuse.Telemetry"];
    private static readonly string[] Sources = ["Fuse.Repo", "Fuse.Graph", "Fuse.Dotnet"];
    private static readonly string[] Features = ["Fuse.Check", "Fuse.Check.Model", "Fuse.Testing", "Fuse.Testing.Model", "Fuse.Judge", "Fuse.Judge.Model", "Fuse.Judge.Merge", "Fuse.Inspection", "Fuse.Navigation", "Fuse.Navigation.Model", "Fuse.Refactor", "Fuse.Refactor.Model"];

    /// <summary>
    ///     The table under "Dependency rules": each layer root and the Fuse layer roots it may use. Null means any. A
    ///     namespace belongs to the longest row that equals it or encloses it (<c>Fuse.Check.Diagnostics</c> belongs to
    ///     <c>Fuse.Check</c>, <c>Fuse.Check.Model</c> to its own row), and namespaces of one row may use each other. The
    ///     row <c>Fuse</c> holds only the namespace <c>Fuse</c> itself.
    /// </summary>
    private static readonly Dictionary<string, string[]?> MayUse = new(StringComparer.Ordinal)
    {
        ["Fuse.Identity"] = [],
        // LocalState names files by a session's identity.
        ["Fuse.Paths"] = ["Fuse.Identity"],
        ["Fuse.Failures"] = [],
        ["Fuse.Telemetry"] = [],
        ["Fuse.Repository.Abstractions"] = [.. Foundation],
        ["Fuse.Transport.Abstractions"] = ["Fuse.Protocol", .. Foundation],
        ["Fuse.Dotnet"] = ["Fuse.Repository.Abstractions", .. Foundation],
        ["Fuse.Repo"] = ["Fuse.Repository.Abstractions", "Fuse.Dotnet", .. Foundation],
        ["Fuse.Graph"] = ["Fuse.Repository.Abstractions", "Fuse.Repo", "Fuse.Dotnet", .. Foundation],
        ["Fuse.Workspace.Abstractions"] = ["Fuse.Graph", .. Sources, .. Foundation],
        ["Fuse.Workspace"] = ["Fuse.Workspace.Abstractions", .. Sources, .. Foundation],
        ["Fuse.Indexing.Abstractions"] = ["Fuse.Workspace.Abstractions", .. Foundation],
        ["Fuse.Indexing"] = ["Fuse.Indexing.Abstractions", "Fuse.Workspace.Abstractions", "Fuse.Workspace", .. Sources, .. Foundation],
        ["Fuse.Workspace.Indexing"] = ["Fuse.Indexing.Abstractions", "Fuse.Workspace.Abstractions", "Fuse.Workspace", .. Sources, .. Foundation],
        ["Fuse.Changes.Model"] = [.. Foundation],
        ["Fuse.Changes"] = ["Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", .. Sources, .. Foundation],
        // A feature's model may use the model of Fuse.Changes, which has no Roslyn, but not Fuse.Changes itself.
        ["Fuse.Check.Model"] = ["Fuse.Changes.Model", .. Foundation],
        ["Fuse.Testing.Model"] = ["Fuse.Changes.Model", .. Foundation],
        ["Fuse.Judge.Merge"] = [.. Foundation],
        ["Fuse.Judge.Model"] = ["Fuse.Changes.Model", "Fuse.Judge.Merge", .. Foundation],
        ["Fuse.Frontend.Abstractions"] = ["Fuse.Check.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Languages.Model"] = ["Fuse.Frontend.Abstractions", "Fuse.Check.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Languages"] = ["Fuse.Frontend.Abstractions", "Fuse.Languages.Model", "Fuse.Check.Model", "Fuse.Changes.Model", .. Sources, .. Foundation],
        ["Fuse.Languages.Frontend"] = ["Fuse.Frontend.Abstractions", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Check.Model", "Fuse.Changes.Model", .. Sources, .. Foundation],
        ["Fuse.Contracts.Abstractions"] = ["Fuse.Languages.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Contracts.Model"] = ["Fuse.Contracts.Abstractions", "Fuse.Languages.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Contracts"] = ["Fuse.Contracts.Abstractions", "Fuse.Contracts.Model", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", .. Sources, .. Foundation],
        ["Fuse.Diagnostics.Abstractions"] = ["Fuse.Check.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Check"] = ["Fuse.Diagnostics.Abstractions", "Fuse.Check.Model", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", .. Sources, .. Foundation],
        ["Fuse.Testing.Abstractions"] = ["Fuse.Testing.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Testing"] = ["Fuse.Testing.Abstractions", "Fuse.Testing.Model", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", .. Sources, .. Foundation],
        // The judge scores candidates with the check's own steps.
        ["Fuse.Swarm.Abstractions"] = ["Fuse.Judge.Model", "Fuse.Planning.Model", "Fuse.Contracts.Abstractions", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Judge"] = ["Fuse.Swarm.Abstractions", "Fuse.Judge.Model", "Fuse.Judge.Merge", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Contracts.Abstractions", "Fuse.Contracts", "Fuse.Contracts.Model", "Fuse.Diagnostics.Abstractions", "Fuse.Check", "Fuse.Check.Model", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", .. Sources, .. Foundation],
        ["Fuse.Inspection"] = ["Fuse.Swarm.Abstractions", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Contracts.Abstractions", "Fuse.Contracts", "Fuse.Contracts.Model", "Fuse.Diagnostics.Abstractions", "Fuse.Check", "Fuse.Check.Model", "Fuse.Testing.Abstractions", "Fuse.Testing", "Fuse.Testing.Model", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", .. Sources, .. Foundation],
        ["Fuse.Navigation.Abstractions"] = ["Fuse.Navigation.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Navigation.Model"] = ["Fuse.Changes.Model", .. Foundation],
        ["Fuse.Navigation"] = ["Fuse.Navigation.Abstractions", "Fuse.Navigation.Model", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Contracts.Abstractions", "Fuse.Contracts", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", .. Sources, .. Foundation],
        ["Fuse.Refactoring.Abstractions"] = ["Fuse.Refactor.Model", "Fuse.Changes.Model", "Fuse.Check.Model", "Fuse.Navigation.Model", .. Foundation],
        ["Fuse.Refactor.Model"] = ["Fuse.Changes.Model", "Fuse.Check.Model", "Fuse.Navigation.Model", .. Foundation],
        ["Fuse.Refactor"] = ["Fuse.Refactoring.Abstractions", "Fuse.Refactor.Model", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Navigation.Abstractions", "Fuse.Navigation", "Fuse.Navigation.Model", "Fuse.Diagnostics.Abstractions", "Fuse.Check", "Fuse.Check.Model", "Fuse.Judge", "Fuse.Judge.Model", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", .. Sources, .. Foundation],
        ["Fuse.Planning.Model"] = ["Fuse.Languages.Model", "Fuse.Contracts.Model", "Fuse.Changes.Model", .. Foundation],
        ["Fuse.Planning"] = ["Fuse.Swarm.Abstractions", "Fuse.Planning.Model", "Fuse.Inspection", "Fuse.Contracts.Abstractions", "Fuse.Contracts", "Fuse.Contracts.Model", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Check.Model", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", .. Sources, .. Foundation],
        ["Fuse.Ide.Abstractions"] = ["Fuse.Protocol", "Fuse.Workspace.Abstractions", .. Foundation],
        ["Fuse.Ide"] = ["Fuse.Ide.Abstractions", "Fuse.Protocol", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", "Fuse.Contracts.Abstractions", "Fuse.Contracts", "Fuse.Contracts.Model", "Fuse.Diagnostics.Abstractions", "Fuse.Check", "Fuse.Check.Model", "Fuse.Navigation.Abstractions", "Fuse.Navigation", "Fuse.Navigation.Model", "Fuse.Refactoring.Abstractions", "Fuse.Refactor", "Fuse.Refactor.Model", "Fuse.Frontend.Abstractions", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Changes", "Fuse.Changes.Model", .. Sources, .. Foundation],
        ["Fuse.Engine"] = [.. Features, "Fuse.Workspace.Abstractions", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", "Fuse.Frontend.Abstractions", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Languages.Frontend", "Fuse.Contracts.Abstractions", "Fuse.Contracts", "Fuse.Contracts.Model", "Fuse.Diagnostics.Abstractions", "Fuse.Navigation.Abstractions", "Fuse.Refactoring.Abstractions", "Fuse.Testing.Abstractions", "Fuse.Swarm.Abstractions", "Fuse.Planning", "Fuse.Planning.Model", "Fuse.Ide.Abstractions", "Fuse.Ide", "Fuse.Changes", "Fuse.Changes.Model", "Fuse.Workspace", "Fuse.Transport.Abstractions", "Fuse.Repository.Abstractions", .. Sources, .. Foundation, "Fuse.Protocol"],
        // Decision D11: the wire carries the check model's CompilerError unchanged.
        ["Fuse.Protocol"] = [.. Foundation, "Fuse.Check.Model"],
        ["Fuse.Client"] = ["Fuse.Transport.Abstractions", "Fuse.Repository.Abstractions", "Fuse.Protocol", "Fuse.Repo", "Fuse.Dotnet", .. Foundation],
        ["Fuse.Operations"] = ["Fuse.Transport.Abstractions", "Fuse.Repository.Abstractions", "Fuse.Client", "Fuse.Protocol", "Fuse.Repo", "Fuse.Dotnet", .. Foundation],
        ["Fuse.Harnesses"] = ["Fuse.Operations", "Fuse.Protocol", "Fuse.Repo", .. Foundation],
        ["Fuse.Hooks"] = ["Fuse.Harnesses", "Fuse.Operations", "Fuse.Protocol", "Fuse.Repo", .. Foundation],
        ["Fuse.Mcp"] = ["Fuse.Operations", "Fuse.Client", "Fuse.Protocol", "Fuse.Repo", .. Foundation],
        ["Fuse.Lsp"] = ["Fuse.Transport.Abstractions", "Fuse.Client", "Fuse.Protocol", "Fuse.Repo", .. Foundation],
        ["Fuse.Cli"] = ["Fuse.Hooks", "Fuse.Mcp", "Fuse.Lsp", "Fuse.Harnesses", "Fuse.Operations", "Fuse.Transport.Abstractions", "Fuse.Repository.Abstractions", "Fuse.Client", "Fuse.Protocol", "Fuse.Repo", "Fuse.Dotnet", .. Foundation],
        ["Fuse"] = null,
    };

    /// <summary>
    ///     The rows whose code runs in the short-lived client: the surfaces, the operations and the client, and the
    ///     layers the client shares with the engine, which include the check model because the wire carries its
    ///     <c>CompilerError</c>. A hook pays for every assembly it loads.
    /// </summary>
    private static readonly string[] ClientSide =
        ["Fuse.Cli", "Fuse.Hooks", "Fuse.Mcp", "Fuse.Lsp", "Fuse.Harnesses", "Fuse.Operations", "Fuse.Transport.Abstractions", "Fuse.Repository.Abstractions", "Fuse.Client", "Fuse.Protocol", "Fuse.Check.Model", "Fuse.Repo", "Fuse.Dotnet", .. Foundation];

    /// <summary>The rows rule 2 names as using Roslyn or MSBuild, whether or not a file in them names it directly.</summary>
    private static readonly string[] EngineSide = ["Fuse.Graph", "Fuse.Workspace.Abstractions", "Fuse.Workspace", "Fuse.Workspace.Indexing", "Fuse.Indexing.Abstractions", "Fuse.Indexing", "Fuse.Changes", "Fuse.Frontend.Abstractions", "Fuse.Languages", "Fuse.Languages.Model", "Fuse.Languages.Frontend", "Fuse.Contracts.Abstractions", "Fuse.Contracts", "Fuse.Contracts.Model", "Fuse.Diagnostics.Abstractions", "Fuse.Planning", "Fuse.Planning.Model", "Fuse.Swarm.Abstractions", "Fuse.Check", "Fuse.Testing.Abstractions", "Fuse.Testing", "Fuse.Judge", "Fuse.Judge.Model", "Fuse.Judge.Merge", "Fuse.Inspection", "Fuse.Navigation.Abstractions", "Fuse.Navigation", "Fuse.Navigation.Model", "Fuse.Refactoring.Abstractions", "Fuse.Refactor", "Fuse.Refactor.Model", "Fuse.Ide.Abstractions", "Fuse.Ide", "Fuse.Engine"];

    private static readonly Lazy<Scan> Code = new(Scan.Read);

    [Fact]
    public void Every_namespace_has_a_row()
    {
        Assert.NotEmpty(Code.Value.Files);
        var missing = Code.Value.Files
            .Where(f => RowOf(f.Namespace) is null)
            .Select(f => $"{f.Path}: {f.Namespace} has no row in the dependency table of site/docs/architecture.html; decide its layer and add the row there and in this test")
            .ToList();
        Assert.True(missing.Count == 0, string.Join('\n', missing));
    }

    [Fact]
    public void Every_namespace_uses_only_what_its_row_allows()
    {
        var broken = new List<string>();
        foreach (var file in Code.Value.Files)
        {
            var row = RowOf(file.Namespace);
            if (row is null || MayUse[row] is not { } allowed)
                continue;
            foreach (var used in file.Uses.Where(u => u.StartsWith("Fuse", StringComparison.Ordinal) && u != file.Namespace))
            {
                var usedRow = RowOf(used) ?? used;
                if (usedRow != row && !allowed.Contains(usedRow))
                    broken.Add($"{file.Path}: {file.Namespace} uses {used}, which its row {row} in site/docs/architecture.html does not allow; {row} may use {Describe(allowed)}");
            }
        }

        Assert.True(broken.Count == 0, string.Join('\n', broken));
    }

    [Fact]
    public void No_client_namespace_reaches_Roslyn_or_MSBuild()
    {
        var code = Code.Value;
        var broken = new List<string>();
        foreach (var start in code.Namespaces.Where(n => RowOf(n) is { } row && ClientSide.Contains(row)).Order(StringComparer.Ordinal))
        {
            // Breadth first, so the chain reported for each finding is the shortest one.
            var cameFrom = new Dictionary<string, string> { [start] = "" };
            var queue = new Queue<string>([start]);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (current != start && RowOf(current) is { } currentRow && EngineSide.Contains(currentRow))
                {
                    broken.Add($"{Chain(code, cameFrom, current)}: {current} runs only in the engine; {Rule2}");
                    continue;
                }

                foreach (var library in new[] { Roslyn, MsBuild })
                {
                    if (code.Edges.TryGetValue((current, library), out var file))
                        broken.Add($"{Chain(code, cameFrom, current)} -> {library} ({file}): {Rule2}");
                }

                foreach (var ((from, to), _) in code.Edges.Where(e => e.Key.From == current && e.Key.To.StartsWith("Fuse", StringComparison.Ordinal)))
                {
                    if (cameFrom.TryAdd(to, from))
                        queue.Enqueue(to);
                }
            }
        }

        Assert.True(broken.Count == 0, string.Join('\n', broken.Distinct()));
    }

    [Fact]
    public void No_two_namespaces_depend_on_each_other()
    {
        // Rows are compared, not stage folders: the stages of one layer (Fuse.Workspace.Generations and
        // Fuse.Workspace.Views) may use each other, but no two rows may.
        var code = Code.Value;
        var fuse = code.Edges.Keys
            .Where(e => e.To.StartsWith("Fuse", StringComparison.Ordinal))
            .Select(e => (From: RowOf(e.From) ?? e.From, To: RowOf(e.To) ?? e.To, Edge: e))
            .Where(e => e.From != e.To)
            .ToList();
        var rows = code.Namespaces.Select(n => RowOf(n) ?? n).ToHashSet(StringComparer.Ordinal);
        var reach = rows.ToDictionary(n => n, n => Reachable([.. fuse.Select(e => (e.From, e.To))], n), StringComparer.Ordinal);
        var cycles = new List<string>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in rows.Order(StringComparer.Ordinal))
        {
            if (reported.Contains(name))
                continue;
            // The rows that reach this one and that this one reaches form one cycle.
            var cycle = rows.Where(other => reach[name].Contains(other) && reach[other].Contains(name)).Order(StringComparer.Ordinal).ToList();
            if (cycle.Count < 2)
                continue;
            reported.UnionWith(cycle);
            var inside = fuse.Where(e => cycle.Contains(e.From) && cycle.Contains(e.To)).Select(e => $"{e.Edge.From} -> {e.Edge.To} ({code.Edges[e.Edge]})");
            cycles.Add($"{string.Join(", ", cycle)} depend on each other: {string.Join("; ", inside)}");
        }

        Assert.True(cycles.Count == 0, string.Join('\n', cycles));
    }

    [Fact]
    public void Every_folder_holds_at_most_ten_source_files()
    {
        var code = Code.Value;
        var overCap = code.Files
            .GroupBy(f => f.Path.Contains('/') ? f.Path[..f.Path.LastIndexOf('/')] : "", StringComparer.Ordinal)
            .Select(g => (Folder: g.Key, Count: g.Count()))
            .Where(x => x.Count > 10)
            .OrderBy(x => x.Folder, StringComparer.Ordinal)
            .Select(x => $"{x.Folder}: has {x.Count} .cs files (limit is 10; split into stage subfolders)")
            .ToList();
        Assert.True(overCap.Count == 0, string.Join('\n', overCap));
    }

    [Fact]
    public void Every_source_file_declares_one_top_level_type()
    {
        var code = Code.Value;
        var bad = code.Files
            .Where(f => f.TopLevelTypeCount != 1)
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => $"{f.Path}: declares {f.TopLevelTypeCount} top-level type(s) (rule is 1 top-level type per file plus private helpers)")
            .ToList();
        Assert.True(bad.Count == 0, string.Join('\n', bad));
    }

    [Fact]
    public void No_client_namespace_loads_engine_assemblies_or_spawns_unapproved_processes()
    {
        var code = Code.Value;
        var violations = new List<string>();
        foreach (var file in code.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            if (RowOf(file.Namespace) is not { } row || !ClientSide.Contains(row))
                continue;
            foreach (var call in file.ForbiddenClientCalls)
            {
                if (call == "Process.Start"
                    && (row is "Fuse.Dotnet" or "Fuse.Client"
                        || string.Equals(file.Path, "src/Fuse.Repository/Repo/Git/GitBlobReader.cs", StringComparison.Ordinal)))
                {
                    continue;
                }

                violations.Add($"{file.Path} ({file.Namespace}): forbidden client call '{call}'");
            }
        }

        Assert.True(violations.Count == 0, string.Join('\n', violations));
    }

    /// <summary>The row a namespace belongs to: the longest row that equals it or encloses it, or null when none does.</summary>
    private static string? RowOf(string name)
    {
        if (MayUse.ContainsKey(name))
            return name;
        for (var dot = name.LastIndexOf('.'); dot > 0; dot = name.LastIndexOf('.', dot - 1))
        {
            var enclosing = name[..dot];
            if (enclosing != "Fuse" && MayUse.ContainsKey(enclosing))
                return enclosing;
        }

        return null;
    }

    private static string Describe(string[] allowed) => allowed.Length == 0 ? "no Fuse namespace" : string.Join(", ", allowed);

    /// <summary>The path from the start of a walk to <paramref name="end"/>, each step with the file that makes it.</summary>
    private static string Chain(Scan code, Dictionary<string, string> cameFrom, string end)
    {
        var steps = new List<string>();
        var current = end;
        for (; cameFrom[current].Length > 0; current = cameFrom[current])
            steps.Add($"{current} ({code.Edges[(cameFrom[current], current)]})");
        steps.Add(current);
        steps.Reverse();
        return string.Join(" -> ", steps);
    }

    /// <summary>Every namespace <paramref name="start"/> reaches through one or more uses; it contains the start only through a cycle.</summary>
    private static HashSet<string> Reachable(List<(string From, string To)> edges, string start)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([start]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var edge in edges.Where(e => e.From == current))
            {
                if (seen.Add(edge.To))
                    queue.Enqueue(edge.To);
            }
        }

        return seen;
    }

    /// <summary>One source file: its repository-relative path, the namespace it declares, what it uses, its top-level type count, and any guarded client calls.</summary>
    /// <param name="Namespace">The namespace on the file's <c>namespace</c> line.</param>
    /// <param name="Uses">The Fuse namespaces it uses, plus <c>Microsoft.CodeAnalysis</c> and <c>Microsoft.Build</c>.</param>
    /// <param name="TopLevelTypeCount">Number of top-level type or delegate declarations in the file.</param>
    /// <param name="ForbiddenClientCalls">Sensitive reflection or process-launch calls observed syntactically.</param>
    private sealed record SourceFile(string Path, string Namespace, IReadOnlySet<string> Uses, int TopLevelTypeCount, IReadOnlyList<string> ForbiddenClientCalls);

    /// <summary>Every source file under <c>src/Fuse</c>, and every use between namespaces with the first file that makes it.</summary>
    private sealed class Scan
    {
        private static readonly CSharpParseOptions Options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

        private Scan(List<SourceFile> files)
        {
            Files = files;
            foreach (var file in files)
            {
                foreach (var used in file.Uses.Where(u => u != file.Namespace))
                    Edges.TryAdd((file.Namespace, used), file.Path);
            }

            Namespaces = [.. files.Select(f => f.Namespace), .. Edges.Keys.Select(e => e.To).Where(t => t.StartsWith("Fuse", StringComparison.Ordinal))];
        }

        public IReadOnlyList<SourceFile> Files { get; }

        public Dictionary<(string From, string To), string> Edges { get; } = [];

        public HashSet<string> Namespaces { get; }

        public static Scan Read()
        {
            var repository = RepositoryRoot();
            var source = Path.Combine(repository, "src");
            var parsed = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(source, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s is "bin" or "obj"))
                .Order(StringComparer.Ordinal)
                .Select(f => (Path: Path.GetRelativePath(repository, f).Replace('\\', '/'), Root: CSharpSyntaxTree.ParseText(File.ReadAllText(f), Options).GetCompilationUnitRoot()))
                .ToList();
            var declared = parsed.GroupBy(p => NamespaceOf(p.Path, p.Root), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.SelectMany(p => TopLevelTypes(p.Root)).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            var known = declared.Keys.Concat(MayUse.Keys).ToHashSet(StringComparer.Ordinal);

            var files = new List<SourceFile>();
            foreach (var (path, root) in parsed)
            {
                var name = NamespaceOf(path, root);
                var uses = QualifiedNames(root).Select(n => Owner(n, known)).OfType<string>()
                    .Concat(EnclosingNamespaceUses(root, name, declared))
                    .ToHashSet(StringComparer.Ordinal);
                var typeCount = TopLevelTypes(root).Count();
                var sensitiveCalls = SensitiveClientCalls(root);
                files.Add(new SourceFile(path, name, uses, typeCount, sensitiveCalls));
            }

            return new Scan(files);
        }

        private static string RepositoryRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Fuse.slnx")))
                    return directory.FullName;
            }

            throw new InvalidOperationException($"no Fuse.slnx above {AppContext.BaseDirectory}");
        }

        private static string NamespaceOf(string path, CompilationUnitSyntax root) =>
            root.Members.OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString()
            ?? throw new InvalidOperationException($"{path} declares no namespace; every file under src/Fuse declares one");

        private static IEnumerable<string> TopLevelTypes(CompilationUnitSyntax root) =>
            root.Members.OfType<BaseNamespaceDeclarationSyntax>().SelectMany(n => n.Members).Select(m => m switch
            {
                BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
                DelegateDeclarationSyntax @delegate => @delegate.Identifier.ValueText,
                _ => null,
            }).OfType<string>();

        /// <summary>Every dotted name that starts with <c>Fuse</c> or <c>Microsoft</c>, in a using directive or in code.</summary>
        private static IEnumerable<string> QualifiedNames(CompilationUnitSyntax root)
        {
            foreach (var identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (identifier.Identifier.ValueText is not ("Fuse" or "Microsoft") || IsRightOfDot(identifier) || IsNamespaceDeclaration(identifier))
                    continue;

                SyntaxNode node = identifier.Parent is AliasQualifiedNameSyntax alias && alias.Name == identifier ? alias : identifier;
                var parts = new List<string> { identifier.Identifier.ValueText };
                while (true)
                {
                    if (node.Parent is QualifiedNameSyntax qualified && qualified.Left == node)
                    {
                        parts.Add(qualified.Right.Identifier.ValueText);
                        node = qualified;
                    }
                    else if (node.Parent is MemberAccessExpressionSyntax access && access.Expression == node)
                    {
                        parts.Add(access.Name.Identifier.ValueText);
                        node = access;
                    }
                    else
                    {
                        break;
                    }
                }

                yield return string.Join('.', parts);
            }
        }

        /// <summary>
        ///     The enclosing namespaces a file uses by the simple name of one of their types, which C# resolves without a
        ///     <c>using</c>. A type of the file's own namespace with the same name hides the enclosing one.
        /// </summary>
        private static IEnumerable<string> EnclosingNamespaceUses(CompilationUnitSyntax root, string name, Dictionary<string, HashSet<string>> declared)
        {
            var own = declared.GetValueOrDefault(name) ?? [];
            var enclosing = new List<string>();
            for (var dot = name.LastIndexOf('.'); dot > 0; dot = name.LastIndexOf('.', dot - 1))
                enclosing.Add(name[..dot]);

            foreach (var simple in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                var text = simple.Identifier.ValueText;
                if (IsRightOfDot(simple) || IsNamespaceDeclaration(simple) || own.Contains(text))
                    continue;
                var owner = enclosing.FirstOrDefault(e => declared.TryGetValue(e, out var types) && types.Contains(text));
                if (owner is not null)
                    yield return owner;
            }
        }

        private static IReadOnlyList<string> SensitiveClientCalls(CompilationUnitSyntax root)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax access)
                    continue;
                var receiver = access.Expression.ToString();
                var method = access.Name.Identifier.ValueText;
                if ((receiver == "Assembly" || receiver.EndsWith(".Assembly", StringComparison.Ordinal))
                    && method.StartsWith("Load", StringComparison.Ordinal))
                {
                    found.Add($"Assembly.{method}");
                }
                else if ((receiver == "Type" || receiver.EndsWith(".Type", StringComparison.Ordinal))
                    && method == "GetType"
                    && (invocation.ArgumentList.ToString().Contains(Roslyn, StringComparison.Ordinal)
                        || invocation.ArgumentList.ToString().Contains(MsBuild, StringComparison.Ordinal)))
                {
                    found.Add("Type.GetType(Roslyn/MSBuild)");
                }
                else if ((receiver == "Process" || receiver.EndsWith(".Process", StringComparison.Ordinal))
                    && method == "Start")
                {
                    found.Add("Process.Start");
                }
            }

            return [.. found.Order(StringComparer.Ordinal)];
        }

        /// <summary>
        ///     The namespace a dotted name belongs to: the longest known Fuse namespace it starts with, or Roslyn or MSBuild.
        ///     For an unknown dotted <c>Fuse.*</c> name, returns its two-segment prefix so the uses test fails instead of
        ///     falling back silently to the unrestricted <c>Fuse</c> row. Null for any other name.
        /// </summary>
        private static string? Owner(string dotted, HashSet<string> known)
        {
            foreach (var library in new[] { Roslyn, MsBuild })
            {
                if (dotted == library || dotted.StartsWith(library + ".", StringComparison.Ordinal))
                    return library;
            }

            if (dotted == "Fuse")
                return "Fuse";
            if (!dotted.StartsWith("Fuse.", StringComparison.Ordinal))
                return null;
            for (var candidate = dotted; candidate.Contains('.'); candidate = candidate[..candidate.LastIndexOf('.')])
            {
                if (known.Contains(candidate))
                    return candidate;
            }

            var secondDot = dotted.IndexOf('.', "Fuse.".Length);
            return secondDot > 0 ? dotted[..secondDot] : dotted;
        }

        private static bool IsRightOfDot(SimpleNameSyntax name) =>
            name.Parent switch
            {
                QualifiedNameSyntax qualified => qualified.Right == name,
                MemberAccessExpressionSyntax access => access.Name == name,
                MemberBindingExpressionSyntax => true,
                AliasQualifiedNameSyntax alias => alias.Name == name && alias.Alias.Identifier.ValueText != "global",
                _ => false,
            };

        private static bool IsNamespaceDeclaration(SyntaxNode node) =>
            node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(n => n.Name.Span.Contains(node.Span));
    }
}
