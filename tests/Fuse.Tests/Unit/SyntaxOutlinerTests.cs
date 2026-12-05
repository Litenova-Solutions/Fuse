using Fuse.Failures;
using Fuse.Graph;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Unit;

/// <summary>
/// The syntax-only C# outliner lists namespaces, types, and member signatures with bodies stripped, 1-based line
/// numbers, attributes, and condensed doc comments, and refuses scopes that name nothing or cover too much.
/// </summary>
public class SyntaxOutlinerTests
{
    /// <summary>A class exercising every outlined shape: modifiers, generics, constraints, accessors, operators, and nesting.</summary>
    private const string Shapes = """
        using System;

        namespace Lib.Shapes;

        /// <summary>Draws everything.</summary>
        [Obsolete("Use Canvas.")]
        public abstract partial class Shape<T> : IShape where T : notnull
        {
            /// <summary>Gets the area.</summary>
            public abstract double Area { get; }

            public T? Label { get; protected set; }

            private int _cache;

            [Obsolete]
            private string _legacy = "";

            public const int Kind = 7;

            private const string Hidden = "x";

            public event EventHandler? Changed;

            public Shape(string name, int weight = 1)
            {
                Name = name;
            }

            /// <summary>Draws the shape.</summary>
            /// <implements>IShape.Draw</implements>
            public void Draw(Canvas canvas)
            {
                canvas.Paint(this);
            }

            private void Reset() { _cache = 0; }

            public static Shape<T> operator +(Shape<T> left, Shape<T> right) => left;

            public int this[int index] => index;

            public sealed class Pen
            {
                public string Color { get; init; } = "black";
            }

            public enum LineStyle
            {
                Solid = 1,
                Dashed,
            }

            public delegate void Drawn(Shape<T> shape);
        }
        """;

    [Fact]
    public async Task Outline_lists_namespace_types_members_and_nested_types_with_line_numbers()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Shapes.cs"] = Shapes });
        var result = await OutlineAsync(repo, ["Lib/Shapes.cs"], OutlineMode.Skeleton);

        var file = Assert.Single(result.Files);
        Assert.Equal("Lib/Shapes.cs", file.Path.Relative);
        Assert.Equal("Lib.Shapes", file.Namespace);
        var shape = Assert.Single(file.Declarations);
        Assert.Equal("class", shape.Kind);
        Assert.Equal("public abstract partial class Shape<T> : IShape where T : notnull", shape.Signature);
        Assert.Equal(LineOf(repo, "Lib/Shapes.cs", "public abstract partial class Shape"), shape.Line);
        Assert.Equal("Draws everything.", shape.DocSummary);
        Assert.Equal(["[Obsolete(\"Use Canvas.\")]"], shape.Attributes);
    }

    [Fact]
    public async Task Outline_strips_bodies_and_keeps_accessor_shapes()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Shapes.cs"] = Shapes });
        var result = await OutlineAsync(repo, ["Lib/Shapes.cs"], OutlineMode.Skeleton);

        var shape = Assert.Single(Assert.Single(result.Files).Declarations);
        var signatures = shape.Members.Select(m => m.Signature).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("public abstract double Area { get; }", signatures);
        Assert.Contains("public T? Label { get; protected set; }", signatures);
        Assert.Contains("public Shape(string name, int weight = 1)", signatures);
        Assert.Contains("public void Draw(Canvas canvas)", signatures);
        Assert.Contains("private void Reset()", signatures);
        Assert.Contains("public static Shape<T> operator +(Shape<T> left, Shape<T> right)", signatures);
        Assert.Contains("public int this[int index] { get; }", signatures);
        Assert.Contains("public event EventHandler? Changed", signatures);
        Assert.DoesNotContain("canvas.Paint", string.Join("\n", signatures), StringComparison.Ordinal);
        Assert.DoesNotContain("=>", string.Join("\n", signatures), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Outline_keeps_doc_summaries_and_specification_tags()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Shapes.cs"] = Shapes });
        var result = await OutlineAsync(repo, ["Lib/Shapes.cs"], OutlineMode.Skeleton);

        var shape = Assert.Single(Assert.Single(result.Files).Declarations);
        var area = Assert.Single(shape.Members, m => m.Signature == "public abstract double Area { get; }");
        Assert.Equal("Gets the area.", area.DocSummary);
        var draw = Assert.Single(shape.Members, m => m.Signature == "public void Draw(Canvas canvas)");
        Assert.Equal("Draws the shape. <implements> IShape.Draw", draw.DocSummary);
        var reset = Assert.Single(shape.Members, m => m.Signature == "private void Reset()");
        Assert.Null(reset.DocSummary);
    }

    [Fact]
    public async Task Outline_skips_plain_private_fields_but_keeps_constants_and_annotated_ones()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Shapes.cs"] = Shapes });
        var result = await OutlineAsync(repo, ["Lib/Shapes.cs"], OutlineMode.Skeleton);

        var shape = Assert.Single(Assert.Single(result.Files).Declarations);
        var signatures = shape.Members.Select(m => m.Signature).ToList();
        Assert.DoesNotContain("private int _cache", string.Join("\n", signatures), StringComparison.Ordinal);
        var legacy = Assert.Single(shape.Members, m => m.Signature == "private string _legacy");
        Assert.Equal(["[Obsolete]"], legacy.Attributes);
        var kind = Assert.Single(shape.Members, m => m.Signature == "public const int Kind = 7");
        Assert.Equal("const", kind.Kind);
        var hidden = Assert.Single(shape.Members, m => m.Signature == "private const string Hidden = \"x\"");
        Assert.Equal("const", hidden.Kind);
    }

    [Fact]
    public async Task Outline_lists_nested_types_delegates_and_enum_members()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Shapes.cs"] = Shapes });
        var result = await OutlineAsync(repo, ["Lib/Shapes.cs"], OutlineMode.Skeleton);

        var shape = Assert.Single(Assert.Single(result.Files).Declarations);
        var pen = Assert.Single(shape.Members, m => m.Kind == "class");
        Assert.Equal("public sealed class Pen", pen.Signature);
        var color = Assert.Single(pen.Members);
        Assert.Equal("property", color.Kind);
        Assert.Equal("public string Color { get; init; }", color.Signature);
        var style = Assert.Single(shape.Members, m => m.Kind == "enum");
        Assert.Equal("public enum LineStyle", style.Signature);
        Assert.Equal(["Solid = 1", "Dashed"], style.Members.Select(m => m.Signature).ToList());
        Assert.All(style.Members, m => Assert.Equal("enummember", m.Kind));
        var drawn = Assert.Single(shape.Members, m => m.Kind == "delegate");
        Assert.Equal("public delegate void Drawn(Shape<T> shape)", drawn.Signature);
    }

    [Fact]
    public async Task Outline_counts_types_and_files()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Shapes.cs"] = Shapes,
            ["Lib/Extra.cs"] = "namespace Lib;\n\npublic interface IExtra\n{\n    void Run();\n}\n",
        });
        var result = await OutlineAsync(repo, ["Lib"], OutlineMode.Skeleton);

        Assert.Equal(2, result.FileCount);
        Assert.Equal(OutlineMode.Skeleton, result.Mode);
        Assert.Equal(["Lib/Extra.cs", "Lib/Shapes.cs"], result.Files.Select(f => f.Path.Relative).ToList());
        Assert.Equal(5, result.TypeCount);
    }

    [Fact]
    public async Task Outline_reads_trees_from_the_pinned_generation_not_from_disk()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Old\n{\n}\n" });
        var solution = SolutionWith(repo, "Lib/Calc.cs", "namespace Lib;\n\npublic class New\n{\n}\n");
        var generation = GenerationFor(solution);
        var result = await SyntaxOutliner.OutlineAsync(generation, repo.Root, new OutlineScope(["Lib/Calc.cs"], null, OutlineMode.Skeleton), TestContext.Current.CancellationToken);

        var declaration = Assert.Single(Assert.Single(result.Files).Declarations);
        Assert.Equal("public class New", declaration.Signature);
    }

    [Fact]
    public async Task Outline_skips_non_csharp_files_matched_by_a_directory()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc\n{\n}\n",
            ["Lib/Notes.txt"] = "not code\n",
        });
        var result = await OutlineAsync(repo, ["Lib"], OutlineMode.Skeleton);

        Assert.Equal(["Lib/Calc.cs"], result.Files.Select(f => f.Path.Relative).ToList());
    }

    [Fact]
    public async Task Outline_refuses_an_empty_scope()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "namespace Lib;\n" });
        var error = await Assert.ThrowsAsync<FuseException>(() => OutlineAsync(repo, [], OutlineMode.Skeleton));

        Assert.Equal(ErrorCode.InvalidPath, error.Code);
    }

    [Fact]
    public async Task Outline_refuses_a_pattern_matching_no_csharp_file()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "namespace Lib;\n" });
        var error = await Assert.ThrowsAsync<FuseException>(() => OutlineAsync(repo, ["Missing/**/*.cs"], OutlineMode.Skeleton));

        Assert.Equal(ErrorCode.InvalidPath, error.Code);
        Assert.Contains("Missing/**/*.cs", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Outline_refuses_an_explicitly_named_non_csharp_file()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Notes.txt"] = "not code\n" });
        var error = await Assert.ThrowsAsync<FuseException>(() => OutlineAsync(repo, ["Lib/Notes.txt"], OutlineMode.Skeleton));

        Assert.Equal(ErrorCode.InvalidPath, error.Code);
    }

    [Fact]
    public async Task Outline_refuses_more_files_than_its_mode_covers()
    {
        var files = new Dictionary<string, string>();
        for (var i = 0; i < OutlineTargetResolver.MaxFiles + 1; i++)
            files[$"Lib/C{i:000}.cs"] = $"namespace Lib;\n\npublic class C{i:000}\n{{\n}}\n";
        using var repo = FixtureRepo.CreateEmpty(files);
        var error = await Assert.ThrowsAsync<FuseException>(() => OutlineAsync(repo, ["Lib"], OutlineMode.Skeleton));

        Assert.Equal(ErrorCode.InvalidPath, error.Code);
        Assert.Contains("201", error.Message, StringComparison.Ordinal);
        Assert.Contains("--types", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Outline_types_mode_covers_more_files()
    {
        var files = new Dictionary<string, string>();
        for (var i = 0; i < OutlineTargetResolver.MaxFiles + 1; i++)
            files[$"Lib/C{i:000}.cs"] = $"namespace Lib;\n\npublic class C{i:000}\n{{\n}}\n";
        using var repo = FixtureRepo.CreateEmpty(files);
        var result = await OutlineAsync(repo, ["Lib"], OutlineMode.TypesOnly);

        Assert.Equal(OutlineMode.TypesOnly, result.Mode);
        Assert.Equal(OutlineTargetResolver.MaxFiles + 1, result.FileCount);
        Assert.Equal(OutlineTargetResolver.MaxFiles + 1, result.TypeCount);
    }

    /// <summary>Outlines <paramref name="paths"/> from disk, with an empty graph and no loaded projects.</summary>
    private static Task<OutlineResult> OutlineAsync(FixtureRepo repo, IReadOnlyList<string> paths, OutlineMode mode) =>
        SyntaxOutliner.OutlineAsync(GenerationFor(SolutionWith(repo)), repo.Root, new OutlineScope(paths, null, mode), TestContext.Current.CancellationToken);

    /// <summary>The 1-based line number of the first line holding <paramref name="fragment"/> in <paramref name="relative"/>.</summary>
    private static int LineOf(FixtureRepo repo, string relative, string fragment)
    {
        var lines = repo.Read(relative).Split('\n');
        return Array.FindIndex(lines, l => l.Contains(fragment, StringComparison.Ordinal)) + 1;
    }

    /// <summary>A generation whose views hold no documents, so the outliner parses from disk.</summary>
    private static Generation GenerationFor(Solution solution) =>
        new(0, null, solution, solution, solution, solution, RepoGraph.FromStored([], []), [], [], 0, [], 0, 0);

    /// <summary>An empty solution, or one holding <paramref name="relative"/> with <paramref name="content"/> for the current-view test.</summary>
    private static Solution SolutionWith(FixtureRepo repo, string? relative = null, string? content = null)
    {
        using var workspace = new AdhocWorkspace();
        var project = ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Default, "P", "P", LanguageNames.CSharp);
        var solution = workspace.CurrentSolution.AddProject(project);
        if (relative is not null && content is not null)
            solution = solution.AddDocument(DocumentId.CreateNewId(project.Id), Path.GetFileName(relative), content, filePath: repo.Full(relative));
        return solution;
    }
}
