using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Tests.Engine;

/// <summary>Verifies the shared using manager and the fix-usings transform: sorted insertion, safe pruning, and unambiguous fixes.</summary>
public sealed class RefactorFixUsingsTests
{
    [Fact]
    public void AddUsing_inserts_using_at_top_for_file_without_usings()
    {
        var root = ParseRoot("namespace App;\npublic sealed class C { }\n");

        var updated = UsingDirectiveManager.AddUsing(root, "System.Text");

        Assert.Equal("using System.Text;\nnamespace App;\npublic sealed class C { }\n", updated.ToFullString());
    }

    [Fact]
    public void AddUsing_keeps_system_first_when_file_puts_system_first()
    {
        var root = ParseRoot("using System;\nusing Contoso.Apple;\nnamespace App;\n");

        var text = UsingDirectiveManager.AddUsing(root, "System.Text").ToFullString();

        Assert.True(text.IndexOf("using System;\n", StringComparison.Ordinal) < text.IndexOf("using System.Text;\n", StringComparison.Ordinal), text);
        Assert.True(text.IndexOf("using System.Text;\n", StringComparison.Ordinal) < text.IndexOf("using Contoso.Apple;\n", StringComparison.Ordinal), text);
    }

    [Fact]
    public void AddUsing_inserts_alphabetically_when_file_does_not_put_system_first()
    {
        var root = ParseRoot("using Contoso.Apple;\nusing Contoso.Mango;\nnamespace App;\n");

        var text = UsingDirectiveManager.AddUsing(root, "Contoso.Banana").ToFullString();

        Assert.True(text.IndexOf("using Contoso.Apple;\n", StringComparison.Ordinal) < text.IndexOf("using Contoso.Banana;\n", StringComparison.Ordinal), text);
        Assert.True(text.IndexOf("using Contoso.Banana;\n", StringComparison.Ordinal) < text.IndexOf("using Contoso.Mango;\n", StringComparison.Ordinal), text);
    }

    [Fact]
    public void AddUsing_returns_same_root_when_using_already_exists()
    {
        var plain = ParseRoot("using System.Text;\nnamespace App;\n");
        var global = ParseRoot("global using System.Text;\nnamespace App;\n");

        Assert.Same(plain, UsingDirectiveManager.AddUsing(plain, "System.Text"));
        Assert.Same(global, UsingDirectiveManager.AddUsing(global, "System.Text"));
    }

    [Fact]
    public void AddUsing_keeps_header_comment_above_new_using()
    {
        var root = ParseRoot("// Header\nusing Contoso.B;\nnamespace App;\npublic sealed class C { }\n");

        var text = UsingDirectiveManager.AddUsing(root, "Contoso.A").ToFullString();

        Assert.Equal("// Header\nusing Contoso.A;\nusing Contoso.B;\nnamespace App;\npublic sealed class C { }\n", text);
    }

    [Fact]
    public void AddUsing_inserts_inside_namespace_when_usings_live_there()
    {
        var root = ParseRoot("namespace App {\n    using Contoso.Apple;\n    public sealed class C { }\n}\n");

        var text = UsingDirectiveManager.AddUsing(root, "Contoso.Banana").ToFullString();

        Assert.Contains("\n    using Contoso.Banana;\n", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("using Contoso.Apple;", StringComparison.Ordinal) < text.IndexOf("using Contoso.Banana;", StringComparison.Ordinal), text);
    }

    [Fact]
    public async Task RemoveUnusedUsings_removes_unused_using_and_keeps_used_one()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System;\nusing System.Text;\nnamespace App;\npublic sealed class C { public Type? Value; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var updated = await UsingDirectiveManager.RemoveUnusedUsingsAsync(RequireDocument(solution, repo, "B.cs"), null, ct);
        var text = (await updated.GetTextAsync(ct)).ToString();

        Assert.Contains("using System;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using System.Text;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveUnusedUsings_keeps_global_using_and_removes_unreferenced_alias()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "global using System.Text;\nusing System;\nusing System.Collections;\nusing SB = System.Text.StringBuilder;\nnamespace App;\npublic sealed class C { public Type? Value; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var updated = await UsingDirectiveManager.RemoveUnusedUsingsAsync(RequireDocument(solution, repo, "B.cs"), null, ct);
        var text = (await updated.GetTextAsync(ct)).ToString();

        Assert.Contains("global using System.Text;", text, StringComparison.Ordinal);
        Assert.Contains("using System;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using System.Collections;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using SB =", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveUnusedUsings_keeps_referenced_alias()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["B.cs"] = "using System;\nusing Widget = Lib.Widget;\nnamespace App;\npublic sealed class C { public Widget? Value; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var updated = await UsingDirectiveManager.RemoveUnusedUsingsAsync(RequireDocument(solution, repo, "B.cs"), null, ct);
        var text = (await updated.GetTextAsync(ct)).ToString();

        Assert.Contains("using Widget = Lib.Widget;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveUnusedUsings_keeps_using_inside_preprocessor_branch()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "#if FOO\nusing System.Text;\n#endif\nusing System;\nnamespace App;\npublic sealed class C { public Type? Value; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"], ["FOO"]);
        var ct = TestContext.Current.CancellationToken;

        var updated = await UsingDirectiveManager.RemoveUnusedUsingsAsync(RequireDocument(solution, repo, "B.cs"), null, ct);
        var text = (await updated.GetTextAsync(ct)).ToString();

        Assert.Contains("using System.Text;", text, StringComparison.Ordinal);
        Assert.Contains("using System;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveUnusedUsings_keeps_using_used_by_another_target_framework()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Shared.cs"] = "namespace App;\npublic sealed class C { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var firstId = ProjectId.CreateNewId();
        var secondId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(firstId, VersionStamp.Create(), "First", "First", LanguageNames.CSharp)
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]))
            .AddProject(ProjectInfo.Create(secondId, VersionStamp.Create(), "Second", "Second", LanguageNames.CSharp)
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]));
        solution = solution.AddDocument(
            DocumentId.CreateNewId(firstId),
            "Shared.cs",
            "using System;\nusing System.Text;\nnamespace App;\npublic sealed class C { public StringBuilder? Builder; public Type? Value; }\n",
            filePath: repo.Full("Shared.cs"));
        solution = solution.AddDocument(
            DocumentId.CreateNewId(secondId),
            "Shared.cs",
            "using System;\nusing System.Text;\nnamespace App;\npublic sealed class C { public Type? Value; }\n",
            filePath: repo.Full("Shared.cs"));
        var ct = TestContext.Current.CancellationToken;

        foreach (var id in solution.GetDocumentIdsWithFilePath(repo.Full("Shared.cs")))
        {
            var document = solution.GetDocument(id);
            if (document is null)
                throw new InvalidOperationException("Test document 'Shared.cs' is missing.");
            var pruned = await UsingDirectiveManager.RemoveUnusedUsingsAsync(document, null, ct);
            solution = pruned.Project.Solution;
        }

        foreach (var id in solution.GetDocumentIdsWithFilePath(repo.Full("Shared.cs")))
        {
            var text = (await RequireDocument(solution, repo, "Shared.cs", id).GetTextAsync(ct)).ToString();
            Assert.Contains("using System.Text;", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FixUsings_adds_using_for_unambiguous_missing_type()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Lib;\npublic sealed class Widget { }\n",
            ["B.cs"] = "namespace App;\npublic sealed class Consumer { public Widget? Held; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["A.cs", "B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await FixUsingsTransform.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Moves);
        Assert.Empty(result.Deletes);
        var document = RequireDocument(result.Solution, repo, "B.cs");
        var text = (await document.GetTextAsync(ct)).ToString();
        Assert.Contains("using Lib;", text, StringComparison.Ordinal);
        var model = await document.GetSemanticModelAsync(ct);
        if (model is null)
            throw new InvalidOperationException("Test semantic model is missing.");
        var diagnostics = model.Compilation.GetDiagnostics(ct);
        Assert.DoesNotContain(diagnostics, d => d.Id == "CS0246" && d.Location.SourceTree == model.SyntaxTree);
    }

    [Fact]
    public async Task FixUsings_records_ambiguous_conflict_without_editing()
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
        var before = (await RequireDocument(solution, repo, "C.cs").GetTextAsync(ct)).ToString();

        var result = await FixUsingsTransform.ApplyAsync(solution, repo.Root, [repo.PathOf("C.cs")], ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.AmbiguousUsing, conflict.Kind);
        Assert.Contains("LibA", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("LibB", conflict.Message, StringComparison.Ordinal);
        var after = (await RequireDocument(result.Solution, repo, "C.cs").GetTextAsync(ct)).ToString();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task FixUsings_removes_unused_using_end_to_end()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "using System;\nusing System.Text;\nnamespace App;\npublic sealed class C { public Type? Value; }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;

        var result = await FixUsingsTransform.ApplyAsync(solution, repo.Root, [repo.PathOf("B.cs")], ct);

        Assert.Empty(result.Conflicts);
        var text = (await RequireDocument(result.Solution, repo, "B.cs").GetTextAsync(ct)).ToString();
        Assert.Contains("using System;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("using System.Text;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FixUsings_records_conflict_for_path_outside_repository()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["B.cs"] = "namespace App;\npublic sealed class C { }\n",
        });
        using var workspace = new AdhocWorkspace();
        var solution = AddDocuments(workspace, repo, ["B.cs"]);
        var ct = TestContext.Current.CancellationToken;
        var outside = repo.Root.PathOf(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cs"));

        var result = await FixUsingsTransform.ApplyAsync(solution, repo.Root, [outside], ct);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.OutOfRepository, conflict.Kind);
        Assert.Same(solution, result.Solution);
    }

    private static CompilationUnitSyntax ParseRoot(string code) =>
        CSharpSyntaxTree.ParseText(code, cancellationToken: TestContext.Current.CancellationToken).GetCompilationUnitRoot();

    private static Solution AddDocuments(AdhocWorkspace workspace, FixtureRepo repo, string[] relatives, string[]? preprocessorSymbols = null)
    {
        var projectId = ProjectId.CreateNewId();
        var parseOptions = preprocessorSymbols is null ? new CSharpParseOptions() : new CSharpParseOptions(preprocessorSymbols: preprocessorSymbols);
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "Test", "Test", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithParseOptions(parseOptions)
            .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]));
        foreach (var relative in relatives)
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId), Path.GetFileName(relative), File.ReadAllText(repo.Full(relative)), filePath: repo.Full(relative));
        return solution;
    }

    private static Document RequireDocument(Solution solution, FixtureRepo repo, string relative, DocumentId? id = null)
    {
        var document = solution.GetDocument(id ?? solution.GetDocumentIdsWithFilePath(repo.Full(relative)).Single());
        if (document is null)
            throw new InvalidOperationException("Test document '" + relative + "' is missing.");
        return document;
    }
}
