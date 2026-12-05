using Fuse.Judge;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Unit;

/// <summary>
/// The plan diff slice: minimal span edits, git-style unified diffs with rename headers, and read-only
/// non-C# mention advisories. Every diff round-trips through the judge diff reader.
/// </summary>
public class PlanDiffBuilderTests
{
    private static IReadOnlyList<RefactorSpanEdit> Edits(string before, string after) =>
        TextChangeBuilder.ComputeEdits(before, after);

    private static string Apply(string before, IReadOnlyList<RefactorSpanEdit> edits)
    {
        // The applier writes edits in reverse offset order.
        var text = before;
        foreach (var edit in edits.OrderByDescending(e => e.Start))
            text = text[..edit.Start] + edit.NewText + text[(edit.Start + edit.Length)..];
        return text;
    }

    [Fact]
    public void Identical_texts_yield_no_edits() =>
        Assert.Empty(Edits("class C { }\n", "class C { }\n"));

    [Fact]
    public void One_word_change_yields_one_trimmed_edit()
    {
        var edits = Edits("int Add(int a) => a;\n", "int Plus(int a) => a;\n");
        var edit = Assert.Single(edits);
        Assert.Equal((4, 3, "Plus"), (edit.Start, edit.Length, edit.NewText));
        Assert.Equal("int Plus(int a) => a;\n", Apply("int Add(int a) => a;\n", edits));
    }

    [Fact]
    public void Insertion_yields_a_zero_length_edit()
    {
        var edits = Edits("class C { }\n", "sealed class C { }\n");
        var edit = Assert.Single(edits);
        Assert.Equal(0, edit.Length);
        Assert.Equal("sealed ", edit.NewText);
        Assert.Equal("sealed class C { }\n", Apply("class C { }\n", edits));
    }

    [Fact]
    public void Deletion_yields_an_empty_replacement()
    {
        var edits = Edits("sealed class C { }\n", "class C { }\n");
        var edit = Assert.Single(edits);
        Assert.Equal((0, "sealed ".Length, ""), (edit.Start, edit.Length, edit.NewText));
    }

    [Fact]
    public void Two_distant_changes_yield_two_sorted_edits()
    {
        var before = "int A() => 1;\nint Keep() => 0;\nint B() => 2;\n";
        var after = "int A() => 10;\nint Keep() => 0;\nint B() => 20;\n";
        var edits = Edits(before, after);
        Assert.Equal(2, edits.Count);
        Assert.True(edits[0].Start < edits[1].Start, "edits read in ascending start offset");
        Assert.Equal(after, Apply(before, edits));
    }

    [Fact]
    public void Empty_to_content_and_back_round_trip()
    {
        Assert.Equal("x\n", Apply("", Edits("", "x\n")));
        Assert.Equal("", Apply("x\n", Edits("x\n", "")));
    }

    [Fact]
    public void Added_trailing_newline_is_one_insertion()
    {
        var edits = Edits("a", "a\n");
        var edit = Assert.Single(edits);
        Assert.Equal((1, 0, "\n"), (edit.Start, edit.Length, edit.NewText));
    }

    [Fact]
    public void Removed_trailing_newline_is_one_deletion() =>
        Assert.Equal("a", Apply("a\n", Edits("a\n", "a")));

    [Fact]
    public void Astral_characters_never_split_a_surrogate_pair()
    {
        var before = "x\U0001D11E y\n";
        var after = "x\U0001D11F y\n";
        var edits = Edits(before, after);
        var edit = Assert.Single(edits);
        Assert.Equal((1, 2, "\U0001D11F"), (edit.Start, edit.Length, edit.NewText));
        Assert.Equal(after, Apply(before, edits));
    }

    [Fact]
    public void No_changes_yield_an_empty_diff()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        Assert.Equal("", PlanDiffBuilder.BuildUnifiedDiff(repo.Root, [], new Dictionary<RepoPath, (string? Before, string? After)>()));
    }

    [Fact]
    public void Modify_round_trips_through_the_judge_diff_reader()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var before = "line1\nline2\nline3\n";
        var after = "line1\nline2 changed\nline3\n";
        var path = repo.Root.PathOf(repo.Full("src/File.cs"));
        var diff = PlanDiffBuilder.BuildUnifiedDiff(repo.Root, [], new Dictionary<RepoPath, (string? Before, string? After)> { [path] = (before, after) });
        var (files, parseError) = UnifiedDiff.Parse(diff);
        Assert.Null(parseError);
        var patch = Assert.Single(files);
        Assert.Equal("src/File.cs", patch.Path);
        var applied = Assert.IsType<Fuse.Judge.Model.PatchResult.Applied>(UnifiedDiff.ApplyToText(before, patch));
        Assert.Equal(after, applied.Text);
    }

    [Fact]
    public void Added_and_deleted_files_use_dev_null_labels()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var added = repo.Root.PathOf(repo.Full("new.cs"));
        var deleted = repo.Root.PathOf(repo.Full("old.cs"));
        var diff = PlanDiffBuilder.BuildUnifiedDiff(repo.Root, [], new Dictionary<RepoPath, (string? Before, string? After)>
        {
            [added] = (null, "line1\n"),
            [deleted] = ("line1\n", null),
        });
        Assert.Contains("new file mode 100644", diff, StringComparison.Ordinal);
        Assert.Contains("deleted file mode 100644", diff, StringComparison.Ordinal);
        var (files, parseError) = UnifiedDiff.Parse(diff);
        Assert.Null(parseError);
        Assert.Equal(2, files.Count);
        Assert.True(files[0].IsNew);
        Assert.True(files[1].IsDeleted);
    }

    [Fact]
    public void Pure_rename_carries_from_and_to_headers()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var source = repo.Root.PathOf(repo.Full("Old.cs"));
        var target = repo.Root.PathOf(repo.Full("New.cs"));
        var diff = PlanDiffBuilder.BuildUnifiedDiff(
            repo.Root,
            [new PlannedFileMove(source, target, "abc")],
            new Dictionary<RepoPath, (string? Before, string? After)>());
        Assert.Contains("rename from Old.cs", diff, StringComparison.Ordinal);
        Assert.Contains("rename to New.cs", diff, StringComparison.Ordinal);
    }

    [Fact]
    public void Rename_with_content_change_carries_headers_and_hunks()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var source = repo.Root.PathOf(repo.Full("Old.cs"));
        var target = repo.Root.PathOf(repo.Full("New.cs"));
        var before = "namespace A;\nclass Old { }\n";
        var after = "namespace B;\nclass Old { }\n";
        var diff = PlanDiffBuilder.BuildUnifiedDiff(
            repo.Root,
            [new PlannedFileMove(source, target, "abc")],
            new Dictionary<RepoPath, (string? Before, string? After)> { [target] = (before, after) });
        Assert.Contains("rename from Old.cs", diff, StringComparison.Ordinal);
        Assert.Contains("rename to New.cs", diff, StringComparison.Ordinal);
        var (files, parseError) = UnifiedDiff.Parse(diff);
        Assert.Null(parseError);
        var patch = Assert.Single(files);
        var applied = Assert.IsType<Fuse.Judge.Model.PatchResult.Applied>(UnifiedDiff.ApplyToText(before, patch));
        Assert.Equal(after, applied.Text);
    }

    [Fact]
    public void Missing_trailing_newline_round_trips_with_its_marker()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var path = repo.Root.PathOf(repo.Full("f.cs"));
        var diff = PlanDiffBuilder.BuildUnifiedDiff(repo.Root, [], new Dictionary<RepoPath, (string? Before, string? After)> { [path] = ("a\nb", "a\nB") });
        Assert.Contains("\\ No newline at end of file", diff, StringComparison.Ordinal);
        var (files, parseError) = UnifiedDiff.Parse(diff);
        Assert.Null(parseError);
        var applied = Assert.IsType<Fuse.Judge.Model.PatchResult.Applied>(UnifiedDiff.ApplyToText("a\nb", Assert.Single(files)));
        Assert.Equal("a\nB", applied.Text);
    }

    [Fact]
    public void Files_read_in_ascending_path_order()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var b = repo.Root.PathOf(repo.Full("b.cs"));
        var a = repo.Root.PathOf(repo.Full("a.cs"));
        var diff = PlanDiffBuilder.BuildUnifiedDiff(repo.Root, [], new Dictionary<RepoPath, (string? Before, string? After)>
        {
            [b] = ("x\n", "y\n"),
            [a] = ("x\n", "y\n"),
        });
        Assert.True(diff.IndexOf("a/a.cs", StringComparison.Ordinal) < diff.IndexOf("a/b.cs", StringComparison.Ordinal), "a.cs reads before b.cs");
    }

    private static Solution SolutionWith(params (string Name, string Text, string FilePath)[] documents)
    {
        using var workspace = new AdhocWorkspace();
        var project = ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Default, "P", "P", LanguageNames.CSharp);
        var solution = workspace.CurrentSolution.AddProject(project);
        foreach (var (name, text, filePath) in documents)
            solution = solution.AddAdditionalDocument(DocumentId.CreateNewId(project.Id), name, text, filePath: filePath);
        return solution;
    }

    [Fact]
    public async Task Scanner_reports_the_first_matching_line_number()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["docs/notes.md"] = "# Notes\nOldName does this.\n",
            ["src/Code.cs"] = "class OldName { }\n",
        });
        var solution = SolutionWith();
        var mentions = await NonCSharpMentionScanner.ScanAsync(repo.Root, solution, ["OldName"], TestContext.Current.CancellationToken);
        Assert.Equal(["docs/notes.md:2"], mentions);
    }

    [Fact]
    public async Task Scanner_reads_additional_documents_missing_from_disk()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var solution = SolutionWith(("extra.md", "mentions OldName here\n", repo.Full("extra.md")));
        var mentions = await NonCSharpMentionScanner.ScanAsync(repo.Root, solution, ["OldName"], TestContext.Current.CancellationToken);
        Assert.Equal(["extra.md:1"], mentions);
    }

    [Fact]
    public async Task Scanner_skips_ignored_build_and_oversized_files()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["docs/keep.md"] = "OldName\n",
            ["docs/skip.md"] = "OldName\n",
            ["bin/skip.md"] = "OldName\n",
            ["node_modules/skip.md"] = "OldName\n",
            ["big.md"] = "OldName\n",
            ["wide.md"] = "OldName " + new string('x', 600 * 1024) + "\n",
            [".fuseignore"] = "docs/skip.md\n",
        });
        var solution = SolutionWith();
        var mentions = await NonCSharpMentionScanner.ScanAsync(repo.Root, solution, ["OldName"], TestContext.Current.CancellationToken);
        Assert.Equal(["big.md:1", "docs/keep.md:1"], mentions);
    }

    [Fact]
    public async Task Scanner_caps_mentions_at_fifty_in_path_order()
    {
        var files = new Dictionary<string, string>();
        for (var i = 0; i < 60; i++)
            files[$"docs/f{i:00}.md"] = "OldName\n";
        using var repo = FixtureRepo.CreateEmpty(files);
        var solution = SolutionWith();
        var mentions = await NonCSharpMentionScanner.ScanAsync(repo.Root, solution, ["OldName"], TestContext.Current.CancellationToken);
        Assert.Equal(50, mentions.Count);
        Assert.Equal("docs/f00.md:1", mentions[0]);
    }

    [Fact]
    public async Task Scanner_matches_exactly_and_case_sensitively()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["a.md"] = "oldname and OLDNAME\n",
            ["b.md"] = "OldName\n",
        });
        var solution = SolutionWith();
        var mentions = await NonCSharpMentionScanner.ScanAsync(repo.Root, solution, ["OldName"], TestContext.Current.CancellationToken);
        Assert.Equal(["b.md:1"], mentions);
    }

    [Fact]
    public async Task Scanner_with_no_terms_or_no_matches_reports_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.md"] = "hello\n" });
        var solution = SolutionWith();
        Assert.Empty(await NonCSharpMentionScanner.ScanAsync(repo.Root, solution, [], TestContext.Current.CancellationToken));
        Assert.Empty(await NonCSharpMentionScanner.ScanAsync(repo.Root, solution, ["Missing"], TestContext.Current.CancellationToken));
    }
}
