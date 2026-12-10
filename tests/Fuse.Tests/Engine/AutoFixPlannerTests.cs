using Fuse.Refactor.AutoFix;
using Fuse.Refactor.Model;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Tests.Engine;

/// <summary>
/// Verifies the deterministic auto-fixers and their planner: unambiguous missing usings, unused-using removal,
/// interface and abstract stubs, distance-1 and case-only member typos, async signatures, and the planner pass
/// that drops unverified fixes cleanly while applying the verified ones.
/// </summary>
public sealed class AutoFixPlannerTests
{
    [Fact]
    public async Task MissingUsingFixer_adds_using_for_unambiguous_missing_type()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public Widget? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await MissingUsingFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("using Lib;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0246", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task MissingUsingFixer_records_ambiguous_conflict_without_editing()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace LibA;\npublic sealed class Gadget { }\n",
            ["B.cs"] = "namespace LibB;\npublic sealed class Gadget { }\n",
            ["C.cs"] = "namespace App;\npublic sealed class Consumer { public Gadget? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs", "C.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "C.cs"), ct);

        var result = await MissingUsingFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("C.cs")], ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.AmbiguousUsing, conflict.Kind);
        Assert.Contains("LibA", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("LibB", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "C.cs"), ct));
    }

    [Fact]
    public async Task MissingUsingFixer_leaves_type_that_exists_nowhere_unchanged_without_conflict()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public Mystery? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await MissingUsingFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    [Fact]
    public async Task MissingUsingFixer_drops_using_that_leaves_an_arity_error()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget<T> { }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public Widget? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await MissingUsingFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.AmbiguousUsing, conflict.Kind);
        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    [Fact]
    public async Task UnusedUsingFixer_removes_unused_using_and_keeps_used_one()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System;\nusing System.Text;\nnamespace App;\npublic sealed class C { public Type? Value; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await UnusedUsingFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct);
        Assert.Contains("using System;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using System.Text;", text);
    }

    [Fact]
    public async Task UnusedUsingFixer_keeps_using_an_extension_method_needs()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System.Collections.Generic;\nusing System.Linq;\nnamespace App;\npublic sealed class C { public bool M(List<int> values) => values.Where(v => v > 0).Any(); }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await UnusedUsingFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var text = await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct);
        Assert.Contains("using System.Linq;", text, StringComparison.Ordinal);
        Assert.Contains("using System.Collections.Generic;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InterfaceStubFixer_adds_stubs_for_unimplemented_interface_members()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System;\nnamespace App;\npublic interface IService { void DoWork(); int Count { get; set; } }\npublic sealed class Service : IService { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await InterfaceStubFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("public void DoWork() => throw new NotImplementedException();", text, StringComparison.Ordinal);
        Assert.Contains("public int Count { get; set; }", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0535", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task InterfaceStubFixer_adds_override_stub_for_unimplemented_abstract_member()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System;\nnamespace App;\npublic abstract class Base { public abstract void Step(); }\npublic sealed class Derived : Base { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await InterfaceStubFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("public override void Step() => throw new NotImplementedException();", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0534", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task InterfaceStubFixer_qualifies_notimplementedexception_when_system_is_not_imported()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "namespace App;\npublic interface IService { void DoWork(); }\npublic sealed class Service : IService { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await InterfaceStubFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("throw new System.NotImplementedException();", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0535", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task InterfaceStubFixer_drops_stub_that_would_not_compile()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic interface IService { void Work(Mystery m); }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Service : Lib.IService { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await InterfaceStubFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    [Fact]
    public async Task TypoMemberFixer_rewrites_distance_one_member_typo()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { public void Render() { } }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public void M(Lib.Widget w) { w.Rendar(); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await TypoMemberFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("w.Render();", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS1061", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task TypoMemberFixer_rewrites_case_only_member_typo()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { public void Render() { } }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public void M(Lib.Widget w) { w.RENDER(); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await TypoMemberFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var text = await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct);
        Assert.Contains("w.Render();", text, StringComparison.Ordinal);
        Assert.DoesNotContain("w.RENDER();", text);
    }

    [Fact]
    public async Task TypoMemberFixer_leaves_typo_with_two_distance_one_candidates_unchanged()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { public void Render() { } public void Rendax() { } }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public void M(Lib.Widget w) { w.Rendar(); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await TypoMemberFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    [Fact]
    public async Task TypoMemberFixer_drops_rewrite_that_introduces_an_argument_error()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { public void Render(int value) { } }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public void M(Lib.Widget w) { w.Rendar(); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await TypoMemberFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    [Fact]
    public async Task TypoMemberFixer_rewrites_static_member_typo()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { public static void Render() { } }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public void M() { Lib.Widget.Rendar(); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await TypoMemberFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("Lib.Widget.Render();", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0117", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task AsyncSignatureFixer_wraps_void_return_into_task()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System.Threading.Tasks;\nnamespace App;\npublic sealed class C { public void Fetch() { await Task.Delay(1); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await AsyncSignatureFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("public async Task Fetch()", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS4032", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task AsyncSignatureFixer_wraps_plain_return_into_task_of_return()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System.Threading.Tasks;\nnamespace App;\npublic sealed class C { public int Compute() { var value = await Task.FromResult(1); return value; } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await AsyncSignatureFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = await TextOfAsync(document, ct);
        Assert.Contains("public async Task<int> Compute()", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS4032", await ErrorIdsAsync(document, ct));
    }

    [Fact]
    public async Task AsyncSignatureFixer_only_adds_async_when_return_is_already_task()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System.Threading.Tasks;\nnamespace App;\npublic sealed class C { public Task<int> Compute() { var value = await Task.FromResult(1); return value; } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await AsyncSignatureFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        var text = await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct);
        Assert.Contains("public async Task<int> Compute()", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Task<Task", text);
    }

    [Fact]
    public async Task AsyncSignatureFixer_leaves_override_method_unchanged()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System.Threading.Tasks;\nnamespace App;\npublic class Base { public virtual void Step() { } }\npublic sealed class Derived : Base { public override void Step() { await Task.Delay(1); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await AsyncSignatureFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    [Fact]
    public async Task AsyncSignatureFixer_drops_wrap_that_breaks_a_caller_in_another_file()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "using System.Threading.Tasks;\nnamespace App;\npublic sealed class C { public int Compute() { var value = await Task.FromResult(1); return value; } }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Caller { public int Call() => new C().Compute(); }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var beforeA = await TextOfAsync(RequireDocument(solution, repo, "A.cs"), ct);
        var beforeB = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await AsyncSignatureFixer.ApplyAsync(solution, repo.Root, [repo.PathOf("A.cs"), repo.PathOf("B.cs")], ct);

        Assert.Equal(beforeA, await TextOfAsync(RequireDocument(result.Solution, repo, "A.cs"), ct));
        Assert.Equal(beforeB, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    [Fact]
    public async Task AutoFixPlanner_applies_multiple_fixers_in_one_pass()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { public void Render() { } }\n",
            ["B.cs"] = "using System.Text;\nnamespace App;\npublic sealed class Consumer { public void M(Widget w) { w.Rendar(); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await AutoFixPlanner.ApplyFixersAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        var text = await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct);
        Assert.Contains("using Lib;", text, StringComparison.Ordinal);
        Assert.Contains("w.Render();", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using System.Text;", text);
    }

    [Fact]
    public async Task AutoFixPlanner_drops_ambiguous_fix_and_applies_the_verified_one()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace LibA;\npublic sealed class Gadget { }\n",
            ["B.cs"] = "namespace LibB;\npublic sealed class Gadget { }\n",
            ["C.cs"] = "namespace App;\npublic sealed class Consumer { public Gadget? Held; }\n",
            ["D.cs"] = "namespace Lib;\npublic sealed class Widget { public void Render() { } }\n",
            ["E.cs"] = "namespace App;\npublic sealed class TypoConsumer { public void M(Lib.Widget w) { w.Rendar(); } }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs", "C.cs", "D.cs", "E.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var beforeC = await TextOfAsync(RequireDocument(solution, repo, "C.cs"), ct);

        var result = await AutoFixPlanner.ApplyFixersAsync(solution, repo.Root, [repo.PathOf("C.cs"), repo.PathOf("E.cs")], ct);

        Assert.Empty(result.Conflicts);
        Assert.Equal(beforeC, await TextOfAsync(RequireDocument(result.Solution, repo, "C.cs"), ct));
        var textE = await TextOfAsync(RequireDocument(result.Solution, repo, "E.cs"), ct);
        Assert.Contains("w.Render();", textE, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoFixPlanner_records_conflict_for_path_outside_repository()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "namespace App;\npublic sealed class C { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var outside = repo.Root.PathOf(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cs"));

        var result = await AutoFixPlanner.ApplyFixersAsync(solution, repo.Root, [outside], ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.OutOfRepository, conflict.Kind);
        Assert.Same(solution, result.Solution);
    }

    [Fact]
    public async Task AutoFixPlanner_leaves_clean_file_unchanged()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System;\nnamespace App;\npublic sealed class C { public Type? Value; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var before = await TextOfAsync(RequireDocument(solution, repo, "B.cs"), ct);

        var result = await AutoFixPlanner.ApplyFixersAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        Assert.Equal(before, await TextOfAsync(RequireDocument(result.Solution, repo, "B.cs"), ct));
    }

    private static Solution AddDocuments(AdhocWorkspace workspace, FixtureRepo repo, string[] relatives)
    {
        var projectId = ProjectId.CreateNewId();
        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Linq.Enumerable).Assembly.Location),
        }.DistinctBy(r => r.Display?.ToString(), StringComparer.Ordinal).ToList();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "Test", "Test", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithMetadataReferences(references));
        foreach (var relative in relatives)
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId), Path.GetFileName(relative), File.ReadAllText(repo.Full(relative)), filePath: repo.Full(relative));
        return solution;
    }

    private static Document RequireDocument(Solution solution, FixtureRepo repo, string relative)
    {
        var document = solution.GetDocument(solution.GetDocumentIdsWithFilePath(repo.Full(relative)).Single());
        if (document is null)
            throw new InvalidOperationException("Test document '" + relative + "' is missing.");
        return document;
    }

    private static async Task<string> TextOfAsync(Document document, CancellationToken cancellationToken)
    {
        var text = await document.GetTextAsync(cancellationToken);
        return text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
    }

    private static async Task<string> ErrorIdsAsync(Document document, CancellationToken cancellationToken)
    {
        var model = await document.GetSemanticModelAsync(cancellationToken);
        if (model is null)
            throw new InvalidOperationException("Test semantic model is missing.");
        var ids = model.Compilation.GetDiagnostics(cancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.SourceTree == model.SyntaxTree)
            .Select(d => d.Id);
        return string.Join(",", ids);
    }
}
