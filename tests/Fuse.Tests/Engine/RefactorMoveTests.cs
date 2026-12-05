using Fuse.Graph;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Tests.Engine;

/// <summary>Verifies the move transform: namespace rewrites, caller updates, sibling preservation, and refusals.</summary>
public sealed class RefactorMoveTests
{
    [Fact]
    public async Task Move_rewrites_file_scoped_namespace_and_records_pair()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        var move = Assert.Single(result.Moves);
        Assert.Equal(repo.PathOf("Lib/Widget.cs"), move.Source);
        Assert.Equal(repo.PathOf("Store/Widget.cs"), move.Target);
        Assert.Empty(result.Deletes);
        Assert.Contains("Lib.Widget", result.OldNamesForAdvisoryScan, StringComparer.Ordinal);
        var text = await TextOf(result.Solution, repo, "Store/Widget.cs", ct);
        Assert.Contains("namespace Store;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("namespace Lib;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_preserves_block_scoped_namespace_style()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib {\npublic sealed class Widget { }\n}\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib {\npublic sealed class Widget { }\n}\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "Store/Widget.cs", ct);
        Assert.Contains("namespace Store {", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_without_namespace_update_keeps_declared_namespace()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: false), ct);

        Assert.Empty(result.Conflicts);
        Assert.Single(result.Moves);
        var text = await TextOf(result.Solution, repo, "Store/Widget.cs", ct);
        Assert.Contains("namespace Lib;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_multiple_files_to_directory()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/A.cs"] = "namespace Lib;\npublic sealed class A { }\n",
            ["Lib/B.cs"] = "namespace Lib;\npublic sealed class B { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/A.cs", "namespace Lib;\npublic sealed class A { }\n"), ("Lib/B.cs", "namespace Lib;\npublic sealed class B { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/A.cs", "Lib/B.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/A.cs"), repo.PathOf("Lib/B.cs")], repo.PathOf("Store"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        Assert.Equal(2, result.Moves.Count);
        Assert.Contains("namespace Store;", await TextOf(result.Solution, repo, "Store/A.cs", ct), StringComparison.Ordinal);
        Assert.Contains("namespace Store;", await TextOf(result.Solution, repo, "Store/B.cs", ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_folder_preserves_nested_layout()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Top.cs"] = "namespace Lib;\npublic sealed class Top { }\n",
            ["Lib/Sub/Nested.cs"] = "namespace Lib.Sub;\npublic sealed class Nested { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Top.cs", "namespace Lib;\npublic sealed class Top { }\n"), ("Lib/Sub/Nested.cs", "namespace Lib.Sub;\npublic sealed class Nested { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Top.cs", "Lib/Sub/Nested.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib")], repo.PathOf("Store"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        Assert.Equal(2, result.Moves.Count);
        Assert.Contains("namespace Store;", await TextOf(result.Solution, repo, "Store/Top.cs", ct), StringComparison.Ordinal);
        Assert.Contains("namespace Store.Sub;", await TextOf(result.Solution, repo, "Store/Sub/Nested.cs", ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_updates_unqualified_caller_with_new_using_and_prunes_old()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["App/Consumer.cs"] = "using Lib;\nnamespace App;\npublic sealed class Consumer { public Widget? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var libId = solution.Projects.Single(p => p.FilePath == repo.Full("Lib/Lib.csproj")).Id;
        var storeId = solution.Projects.Single(p => p.FilePath == repo.Full("Store/Store.csproj")).Id;
        solution = AddProject(solution, repo, "App/App.csproj", [libId, storeId], [("App/Consumer.cs", "using Lib;\nnamespace App;\npublic sealed class Consumer { public Widget? Held; }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .WithProject("App/App.csproj", "App", ["App/Consumer.cs"], ["Lib/Lib.csproj", "Store/Store.csproj"])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "App/Consumer.cs", ct);
        Assert.Contains("using Store;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using Lib;", text, StringComparison.Ordinal);
        Assert.Contains("Widget? Held", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_rewrites_qualified_static_alias_and_cref_references()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { public static Widget Create() => new(); }\n",
            ["App/Consumer.cs"] = "using static Lib.Widget;\nusing Alias = Lib.Widget;\nnamespace App;\n/// <see cref=\"Lib.Widget\"/>\npublic sealed class Consumer\n{\n    public Lib.Widget? Field;\n    public static void M() { Lib.Widget.Create(); }\n}\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { public static Widget Create() => new(); }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var libId = solution.Projects.Single(p => p.FilePath == repo.Full("Lib/Lib.csproj")).Id;
        var storeId = solution.Projects.Single(p => p.FilePath == repo.Full("Store/Store.csproj")).Id;
        solution = AddProject(solution, repo, "App/App.csproj", [libId, storeId], [("App/Consumer.cs", "using static Lib.Widget;\nusing Alias = Lib.Widget;\nnamespace App;\n/// <see cref=\"Lib.Widget\"/>\npublic sealed class Consumer\n{\n    public Lib.Widget? Field;\n    public static void M() { Lib.Widget.Create(); }\n}\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .WithProject("App/App.csproj", "App", ["App/Consumer.cs"], ["Lib/Lib.csproj", "Store/Store.csproj"])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "App/Consumer.cs", ct);
        Assert.Contains("using static Store.Widget;", text, StringComparison.Ordinal);
        Assert.Contains("using Alias = Store.Widget;", text, StringComparison.Ordinal);
        Assert.Contains("<see cref=\"Store.Widget\"/>", text, StringComparison.Ordinal);
        Assert.Contains("Store.Widget? Field", text, StringComparison.Ordinal);
        Assert.Contains("Store.Widget.Create()", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Lib.Widget", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_adds_sibling_using_when_old_reference_breaks()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Config.cs"] = "namespace Lib;\npublic sealed class Config { }\n",
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { public Config? Settings; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Config.cs", "namespace Lib;\npublic sealed class Config { }\n"), ("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { public Config? Settings; }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Config.cs", "Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "Store/Widget.cs", ct);
        Assert.Contains("namespace Store;", text, StringComparison.Ordinal);
        Assert.Contains("using Lib;", text, StringComparison.Ordinal);
        Assert.Contains("Config? Settings", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_updates_extension_method_callers_with_new_using()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Extensions.cs"] = "namespace Lib;\npublic static class Extensions { public static string Shout(this string value) => value; }\n",
            ["App/Program.cs"] = "using Lib;\nnamespace App;\npublic sealed class Program { public string M(string v) => v.Shout(); }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Extensions.cs", "namespace Lib;\npublic static class Extensions { public static string Shout(this string value) => value; }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var libId = solution.Projects.Single(p => p.FilePath == repo.Full("Lib/Lib.csproj")).Id;
        var storeId = solution.Projects.Single(p => p.FilePath == repo.Full("Store/Store.csproj")).Id;
        solution = AddProject(solution, repo, "App/App.csproj", [libId, storeId], [("App/Program.cs", "using Lib;\nnamespace App;\npublic sealed class Program { public string M(string v) => v.Shout(); }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Extensions.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .WithProject("App/App.csproj", "App", ["App/Program.cs"], ["Lib/Lib.csproj", "Store/Store.csproj"])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Extensions.cs")], repo.PathOf("Store/Extensions.cs"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "App/Program.cs", ct);
        Assert.Contains("using Store;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using Lib;", text, StringComparison.Ordinal);
        Assert.Contains("v.Shout()", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_records_conflict_for_missing_project_reference()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["App/Consumer.cs"] = "using Lib;\nnamespace App;\npublic sealed class Consumer { public Widget? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var libId = solution.Projects.Single(p => p.FilePath == repo.Full("Lib/Lib.csproj")).Id;
        solution = AddProject(solution, repo, "App/App.csproj", [libId], [("App/Consumer.cs", "using Lib;\nnamespace App;\npublic sealed class Consumer { public Widget? Held; }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .WithProject("App/App.csproj", "App", ["App/Consumer.cs"], ["Lib/Lib.csproj"])
            .Build();
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOf(solution, repo, "App/Consumer.cs", ct);

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.MissingProjectReference, conflict.Kind);
        Assert.Contains("App", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("Store", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(before, await TextOf(result.Solution, repo, "App/Consumer.cs", ct));
    }

    [Fact]
    public async Task Move_allows_caller_with_transitive_project_reference_to_target()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["App/Consumer.cs"] = "using Lib;\nnamespace App;\npublic sealed class Consumer { public Widget? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var libId = solution.Projects.Single(p => p.FilePath == repo.Full("Lib/Lib.csproj")).Id;
        var storeId = solution.Projects.Single(p => p.FilePath == repo.Full("Store/Store.csproj")).Id;
        solution = AddProject(solution, repo, "Mid/Mid.csproj", [storeId], []);
        var midId = solution.Projects.Single(p => p.FilePath == repo.Full("Mid/Mid.csproj")).Id;
        solution = AddProject(solution, repo, "App/App.csproj", [libId, midId, storeId], [("App/Consumer.cs", "using Lib;\nnamespace App;\npublic sealed class Consumer { public Widget? Held; }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .WithProject("Mid/Mid.csproj", "Mid", [], ["Store/Store.csproj"])
            .WithProject("App/App.csproj", "App", ["App/Consumer.cs"], ["Lib/Lib.csproj", "Mid/Mid.csproj"])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOf(result.Solution, repo, "App/Consumer.cs", ct);
        Assert.Contains("using Store;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using Lib;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_records_conflict_for_ambiguous_using_introduced_by_new_namespace()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["Lib/Gadget.cs"] = "namespace Other;\npublic sealed class Gadget { }\n",
            ["Store/Gadget.cs"] = "namespace Store;\npublic sealed class Gadget { }\n",
            ["App/Consumer.cs"] = "using Lib;\nusing Other;\nnamespace App;\npublic sealed class Consumer { public Widget? W; public Gadget? G; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n"), ("Lib/Gadget.cs", "namespace Other;\npublic sealed class Gadget { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], [("Store/Gadget.cs", "namespace Store;\npublic sealed class Gadget { }\n")]);
        var libId = solution.Projects.Single(p => p.FilePath == repo.Full("Lib/Lib.csproj")).Id;
        var storeId = solution.Projects.Single(p => p.FilePath == repo.Full("Store/Store.csproj")).Id;
        solution = AddProject(solution, repo, "App/App.csproj", [libId, storeId], [("App/Consumer.cs", "using Lib;\nusing Other;\nnamespace App;\npublic sealed class Consumer { public Widget? W; public Gadget? G; }\n")]);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs", "Lib/Gadget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", ["Store/Gadget.cs"], [])
            .WithProject("App/App.csproj", "App", ["App/Consumer.cs"], ["Lib/Lib.csproj", "Store/Store.csproj"])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var result = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.AmbiguousUsing, conflict.Kind);
        Assert.Contains("Store", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_rejects_moves_outside_repository_onto_existing_file()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Widget.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["Store/Widget.cs"] = "namespace Store;\npublic sealed class Taken { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddProject(workspace.CurrentSolution, repo, "Lib/Lib.csproj", [], [("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n")]);
        solution = AddProject(solution, repo, "Store/Store.csproj", [], []);
        var graph = new RepoGraphBuilder(repo.Root)
            .WithProject("Lib/Lib.csproj", "Lib", ["Lib/Widget.cs"], [])
            .WithProject("Store/Store.csproj", "Store", [], [])
            .Build();
        var ct = TestContext.Current.CancellationToken;

        var outside = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move(
                [repo.Root.PathOf(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fuse-outside-" + Guid.NewGuid().ToString("N") + ".cs"))],
                repo.PathOf("Store/Moved.cs"), UpdateNamespace: true), ct);

        Assert.Empty(outside.Moves);
        var outsideConflict = Assert.Single(outside.Conflicts);
        Assert.Equal(RefactorConflictKind.OutOfRepository, outsideConflict.Kind);

        var existing = await MoveTransform.ApplyAsync(
            solution, repo.Root, graph, ScopeOf(solution),
            new RefactorCommand.Move([repo.PathOf("Lib/Widget.cs")], repo.PathOf("Store/Widget.cs"), UpdateNamespace: true), ct);

        Assert.Empty(existing.Moves);
        var existingConflict = Assert.Single(existing.Conflicts);
        Assert.Equal(RefactorConflictKind.DestinationExists, existingConflict.Kind);
    }

    [Fact]
    public void Rewriter_replaces_qualified_static_alias_and_cref_names()
    {
        var root = SyntaxFactory.ParseCompilationUnit(
            "using Lib;\nusing static Lib.Widget;\nusing Alias = Lib.Widget;\nnamespace App;\n/// <see cref=\"Lib.Widget\"/>\npublic sealed class C { public Lib.Widget? Field; }\n");

        var rewriter = new NamespaceReferenceRewriter(new Dictionary<string, string>(StringComparer.Ordinal) { ["Lib.Widget"] = "Store.Widget" });
        var updated = rewriter.Rewrite(root).ToFullString();

        Assert.True(rewriter.Changed);
        Assert.Contains("using Lib;", updated, StringComparison.Ordinal);
        Assert.Contains("using static Store.Widget;", updated, StringComparison.Ordinal);
        Assert.Contains("using Alias = Store.Widget;", updated, StringComparison.Ordinal);
        Assert.Contains("<see cref=\"Store.Widget\"/>", updated, StringComparison.Ordinal);
        Assert.Contains("Store.Widget? Field", updated, StringComparison.Ordinal);
    }

    [Fact]
    public void Rewriter_preserves_generic_arguments()
    {
        var root = SyntaxFactory.ParseCompilationUnit(
            "namespace App;\npublic sealed class C { public Lib.Widget<int>? Field; }\n");

        var rewriter = new NamespaceReferenceRewriter(new Dictionary<string, string>(StringComparer.Ordinal) { ["Lib.Widget"] = "Store.Widget" });
        var updated = rewriter.Rewrite(root).ToFullString();

        Assert.True(rewriter.Changed);
        Assert.Contains("Store.Widget<int>? Field", updated, StringComparison.Ordinal);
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
