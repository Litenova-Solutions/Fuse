using Fuse.Graph;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Tests.Engine;

/// <summary>Verifies the adjust-namespaces transform: mismatch rewrites, caller updates, and path handling.</summary>
public sealed class RefactorAdjustNamespacesTests
{
    [Fact]
    public async Task Adjust_rewrites_mismatched_file_scoped_namespace()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/Features/Order.cs"] = "namespace Wrong;\npublic sealed class Order { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "App/App.csproj", [], [("App/Features/Order.cs", "namespace Wrong;\npublic sealed class Order { }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("App/App.csproj", "App", ["App/Features/Order.cs"], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await AdjustNamespacesTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.AdjustNamespaces([repo.PathOf("App/Features/Order.cs")]), ct);

        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Moves);
        Assert.Empty(result.Deletes);
        Assert.Contains("Wrong.Order", result.OldNamesForAdvisoryScan, StringComparer.Ordinal);
        var text = await TextOf(result.Solution, repo, "App/Features/Order.cs", ct);
        Assert.Contains("namespace App.Features;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjust_preserves_block_scoped_namespace_style()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/Block/Thing.cs"] = "namespace Wrong {\npublic sealed class Thing { }\n}\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "App/App.csproj", [], [("App/Block/Thing.cs", "namespace Wrong {\npublic sealed class Thing { }\n}\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("App/App.csproj", "App", ["App/Block/Thing.cs"], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await AdjustNamespacesTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.AdjustNamespaces([repo.PathOf("App/Block")]), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "App/Block/Thing.cs", ct);
        Assert.Contains("namespace App.Block {", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjust_updates_unqualified_and_qualified_callers_and_prunes_using()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/Features/Order.cs"] = "namespace Wrong;\npublic sealed class Order { }\n",
            ["App/Features/Report.cs"] = "using Wrong;\nnamespace App.Features;\npublic sealed class Report { public Order? Current; }\n",
            ["App/Program.cs"] = "namespace App;\npublic sealed class Program { public Wrong.Order? Current; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "App/App.csproj", [], [("App/Features/Order.cs", "namespace Wrong;\npublic sealed class Order { }\n"), ("App/Features/Report.cs", "using Wrong;\nnamespace App.Features;\npublic sealed class Report { public Order? Current; }\n"), ("App/Program.cs", "namespace App;\npublic sealed class Program { public Wrong.Order? Current; }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("App/App.csproj", "App", ["App/Features/Order.cs", "App/Features/Report.cs", "App/Program.cs"], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await AdjustNamespacesTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.AdjustNamespaces([repo.PathOf("App")]), ct);

        Assert.Empty(result.Conflicts);
        var report = await TextOf(result.Solution, repo, "App/Features/Report.cs", ct);
        Assert.Contains("Order? Current", report, StringComparison.Ordinal);
        Assert.DoesNotContain("using Wrong;", report, StringComparison.Ordinal);
        var program = await TextOf(result.Solution, repo, "App/Program.cs", ct);
        Assert.Contains("App.Features.Order? Current", program, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjust_leaves_matching_files_unchanged()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/Features/Order.cs"] = "namespace Wrong;\npublic sealed class Order { }\n",
            ["App/Correct.cs"] = "namespace App;\npublic sealed class Correct { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "App/App.csproj", [], [("App/Features/Order.cs", "namespace Wrong;\npublic sealed class Order { }\n"), ("App/Correct.cs", "namespace App;\npublic sealed class Correct { }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("App/App.csproj", "App", ["App/Features/Order.cs", "App/Correct.cs"], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOf(solution, repo, "App/Correct.cs", ct);

        var result = await AdjustNamespacesTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.AdjustNamespaces([repo.PathOf("App")]), ct);

        Assert.Empty(result.Conflicts);
        Assert.Equal(before, await TextOf(result.Solution, repo, "App/Correct.cs", ct));
        Assert.DoesNotContain("App.Correct", result.OldNamesForAdvisoryScan, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Adjust_accepts_project_path_and_reports_outside_root()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/Features/Order.cs"] = "namespace Wrong;\npublic sealed class Order { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "App/App.csproj", [], [("App/Features/Order.cs", "namespace Wrong;\npublic sealed class Order { }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("App/App.csproj", "App", ["App/Features/Order.cs"], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;
        var outside = repo.Root.PathOf(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fuse-outside-" + Guid.NewGuid().ToString("N") + ".cs"));

        var result = await AdjustNamespacesTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.AdjustNamespaces([repo.PathOf("App/App.csproj"), outside]), ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.OutOfRepository, conflict.Kind);
        var text = await TextOf(result.Solution, repo, "App/Features/Order.cs", ct);
        Assert.Contains("namespace App.Features;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjust_wraps_global_scope_file_in_expected_namespace()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/Global.cs"] = "public sealed class Global { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "App/App.csproj", [], [("App/Global.cs", "public sealed class Global { }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("App/App.csproj", "App", ["App/Global.cs"], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await AdjustNamespacesTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.AdjustNamespaces([repo.PathOf("App/Global.cs")]), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "App/Global.cs", ct);
        Assert.Contains("namespace App;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjust_unwraps_namespace_when_expected_namespace_is_empty()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Thing.cs"] = "namespace Old;\npublic sealed class Thing { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Thing.cs", "namespace Old;\npublic sealed class Thing { }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", string.Empty, ["Lib/Thing.cs"], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await AdjustNamespacesTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.AdjustNamespaces([repo.PathOf("Lib/Thing.cs")]), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "Lib/Thing.cs", ct);
        Assert.DoesNotContain("namespace Old;", text, StringComparison.Ordinal);
        Assert.Contains("public sealed class Thing { }", text, StringComparison.Ordinal);
    }

    private static Solution AddProject(Solution solution, FixtureRepo repo, string projectRelative, IReadOnlyList<ProjectId> references, IReadOnlyList<(string Relative, string Text)> documents)
    {
        var projectFile = repo.Full(projectRelative);
        var id = ProjectId.CreateNewId();
        var info = ProjectInfo.Create(id, VersionStamp.Create(), Path.GetFileNameWithoutExtension(projectFile), Path.GetFileNameWithoutExtension(projectFile), LanguageNames.CSharp, filePath: projectFile)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        solution = solution.AddProject(info);
        foreach (var reference in references)
            solution = solution.AddProjectReference(id, new ProjectReference(reference));
        foreach (var (relative, text) in documents)
            solution = solution.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(relative), text, filePath: repo.Full(relative));

        return solution;
    }

    private static HashSet<ProjectId> ScopeOf(Solution solution) => [.. solution.ProjectIds];

    private static async Task<string> TextOf(Solution solution, FixtureRepo repo, string relative, CancellationToken cancellationToken)
    {
        var document = solution.GetDocument(solution.GetDocumentIdsWithFilePath(repo.Full(relative)).Single());
        if (document is null)
            throw new InvalidOperationException("Test document '" + relative + "' is missing.");
        return (await document.GetTextAsync(cancellationToken)).ToString();
    }

    private sealed class RepoGraphBuilder(RepoRoot root)
    {
        private readonly RepoRoot _root = root;
        private readonly List<ProjectNode> _projects = [];

        internal RepoGraphBuilder WithProject(string projectRelative, string rootNamespace, string[] sources, string[] references)
        {
            var directory = Path.GetDirectoryName(projectRelative) ?? string.Empty;
            _projects.Add(new ProjectNode
            {
                Path = _root.PathOf(projectRelative),
                Name = Path.GetFileNameWithoutExtension(projectRelative),
                RootNamespace = rootNamespace,
                Directory = _root.PathOf(directory),
                References = references.Select(_root.PathOf).ToList(),
                Sources = new HashSet<RepoPath>(sources.Select(_root.PathOf)),
                EvaluationInputs = new HashSet<RepoPath> { _root.PathOf(projectRelative) },
                AssetsFile = _root.PathOf(Path.Combine(directory, "obj", "project.assets.json")),
                IsTest = false,
                IsExecutable = false,
                UsesTestingPlatform = false,
                Framework = TestFramework.Unknown,
                RequiresContainerRuntime = false,
                TargetPaths = [],
            });
            return this;
        }

        internal RepoGraph Build() => RepoGraph.FromStored(_projects, []);
    }
}
