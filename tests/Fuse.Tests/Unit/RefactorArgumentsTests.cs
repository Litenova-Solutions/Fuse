using System.Text.Json;
using Fuse.Operations;
using Fuse.Operations.Refactor;
using Fuse.Protocol.Check;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
namespace Fuse.Tests.Unit;

public class RefactorArgumentsTests
{
    private static RefactorArguments Parsed(ParseResult<RefactorArguments> parsed) =>
        Assert.IsType<ParseResult<RefactorArguments>.Parsed>(parsed).Value;

    private static string Refused(ParseResult<RefactorArguments> parsed) =>
        Assert.IsType<ParseResult<RefactorArguments>.Refused>(parsed).Message;

    private static RefactorOpSpec[] ParsedManifest(ParseResult<RefactorOpSpec[]> parsed) =>
        Assert.IsType<ParseResult<RefactorOpSpec[]>.Parsed>(parsed).Value;

    private static string RefusedManifest(ParseResult<RefactorOpSpec[]> parsed) =>
        Assert.IsType<ParseResult<RefactorOpSpec[]>.Refused>(parsed).Message;

    /// <summary>A plan with nothing to change, for a test that only cares about one part of the render.</summary>
    private static RefactorPlanReport Clean(string summary = "nothing to change") =>
        new(true, summary, [], [], [], [], [], [], null, 3);

    [Fact]
    public void Rename_reads_a_location_target_and_every_flag()
    {
        var arguments = Parsed(RefactorArguments.Parse(["rename", "--at", "src/Lib/Calc.cs:12:5", "--to", "Sum", "--keep-file-name", "--overloads", "--in-comments", "--diff", "--json"]));

        var rename = Assert.IsType<RefactorArguments.Command.Rename>(arguments.Operation);
        var at = Assert.IsType<SymbolTargetSpec.AtLocation>(rename.Target);
        Assert.Equal(("src/Lib/Calc.cs", 12, 5), (at.Path, at.Line, at.Column));
        Assert.Equal("Sum", rename.NewName);
        Assert.True(rename.KeepFileName);
        Assert.True(rename.RenameOverloads);
        Assert.True(rename.RenameInComments);
        Assert.True(arguments.Diff);
        Assert.False(arguments.Apply);
        Assert.True(arguments.Json);
    }

    [Fact]
    public void Rename_reads_a_symbol_target()
    {
        var rename = Assert.IsType<RefactorArguments.Command.Rename>(Parsed(RefactorArguments.Parse(["rename", "--symbol", "Lib.Calc.Add", "--to", "Sum"])).Operation);

        Assert.Equal("Lib.Calc.Add", Assert.IsType<SymbolTargetSpec.BySymbol>(rename.Target).QualifiedName);
        Assert.Equal("Sum", rename.NewName);
    }

    [Fact]
    public void Rename_reads_a_file_target_and_an_equals_value()
    {
        var rename = Assert.IsType<RefactorArguments.Command.Rename>(Parsed(RefactorArguments.Parse(["rename", "--file=src/Lib/Calc.cs", "--to=Sum"])).Operation);

        Assert.Equal("src/Lib/Calc.cs", Assert.IsType<SymbolTargetSpec.ByFile>(rename.Target).Path);
        Assert.Equal("Sum", rename.NewName);
    }

    [Fact]
    public void Rename_reads_a_windows_location()
    {
        var rename = Assert.IsType<RefactorArguments.Command.Rename>(Parsed(RefactorArguments.Parse(["rename", "--at", "C:/src/Calc.cs:5:1", "--to", "Sum"])).Operation);

        Assert.Equal("C:/src/Calc.cs", Assert.IsType<SymbolTargetSpec.AtLocation>(rename.Target).Path);
    }

    [Fact]
    public void Rename_refuses_no_target()
    {
        Assert.StartsWith("fuse: rename takes a target", Refused(RefactorArguments.Parse(["rename", "--to", "Sum"])), StringComparison.Ordinal);
    }

    [Fact]
    public void Rename_refuses_two_targets()
    {
        Assert.Equal(
            "fuse: rename takes one target; give --at, --symbol or --file once",
            Refused(RefactorArguments.Parse(["rename", "--symbol", "Lib.Calc.Add", "--file", "src/Calc.cs", "--to", "Sum"])));
    }

    [Fact]
    public void Rename_refuses_no_new_name()
    {
        Assert.StartsWith("fuse: rename takes --to", Refused(RefactorArguments.Parse(["rename", "--symbol", "Lib.Calc.Add"])), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lib/Calc.cs")]
    [InlineData("Lib/Calc.cs:5")]
    [InlineData("Lib/Calc.cs:0:1")]
    [InlineData("Lib/Calc.cs:5:0")]
    [InlineData("Lib/Calc.cs:x:1")]
    public void Rename_refuses_a_location_without_a_positive_line_and_column(string location)
    {
        Assert.Equal(
            $"fuse: --at takes <path:line:col> with a 1-based line and column, not '{location}'",
            Refused(RefactorArguments.Parse(["rename", "--at", location, "--to", "Sum"])));
    }

    [Fact]
    public void Move_reads_sources_a_destination_and_no_namespace()
    {
        var arguments = Parsed(RefactorArguments.Parse(["move", "src/A.cs", "src/Folder", "--to", "src/Core", "--no-namespace", "--apply", "--allow-errors"]));

        var move = Assert.IsType<RefactorArguments.Command.Move>(arguments.Operation);
        Assert.Equal(["src/A.cs", "src/Folder"], move.Sources);
        Assert.Equal("src/Core", move.Destination);
        Assert.False(move.UpdateNamespace);
        Assert.True(arguments.Apply);
        Assert.True(arguments.AllowErrors);
    }

    [Fact]
    public void Move_refuses_no_source()
    {
        Assert.StartsWith("fuse: move takes at least one source path", Refused(RefactorArguments.Parse(["move", "--to", "src/Core"])), StringComparison.Ordinal);
    }

    [Fact]
    public void Move_refuses_no_destination()
    {
        Assert.StartsWith("fuse: move takes --to", Refused(RefactorArguments.Parse(["move", "src/A.cs"])), StringComparison.Ordinal);
    }

    [Fact]
    public void Adjust_namespaces_reads_paths()
    {
        var adjust = Assert.IsType<RefactorArguments.Command.AdjustNamespaces>(Parsed(RefactorArguments.Parse(["adjust-namespaces", "src/Lib", "src/App/Program.cs"])).Operation);

        Assert.Equal(["src/Lib", "src/App/Program.cs"], adjust.Paths);
    }

    [Fact]
    public void Fix_usings_reads_paths_and_every_shared_flag()
    {
        var arguments = Parsed(RefactorArguments.Parse(["fix-usings", "src/Lib", "--diff", "--apply", "--allow-errors", "--json"]));

        Assert.Equal(["src/Lib"], Assert.IsType<RefactorArguments.Command.FixUsings>(arguments.Operation).Paths);
        Assert.Equal((true, true, true, true), (arguments.Diff, arguments.Apply, arguments.AllowErrors, arguments.Json));
    }

    [Theory]
    [InlineData("adjust-namespaces")]
    [InlineData("fix-usings")]
    public void A_path_operation_refuses_no_path(string name)
    {
        Assert.StartsWith($"fuse: {name} takes at least one path", Refused(RefactorArguments.Parse([name])), StringComparison.Ordinal);
    }

    [Fact]
    public void Batch_reads_stdin_when_it_names_no_file()
    {
        var arguments = Parsed(RefactorArguments.Parse(["batch"]));

        Assert.Null(Assert.IsType<RefactorArguments.Command.Batch>(arguments.Operation).ManifestFile);
    }

    [Fact]
    public void Batch_reads_a_manifest_file()
    {
        var arguments = Parsed(RefactorArguments.Parse(["batch", "--file", "ops.json"]));

        Assert.Equal("ops.json", Assert.IsType<RefactorArguments.Command.Batch>(arguments.Operation).ManifestFile);
    }

    [Fact]
    public void Batch_refuses_a_path()
    {
        Assert.StartsWith(
            "fuse: batch reads its operations from --file or stdin; 'ops.json' is not one",
            Refused(RefactorArguments.Parse(["batch", "ops.json"])),
            StringComparison.Ordinal);
    }

    [Fact]
    public void No_arguments_prints_the_usage()
    {
        Assert.Equal(RefactorArguments.Usage, Refused(RefactorArguments.Parse([])));
    }

    [Fact]
    public void An_unknown_operation_is_refused()
    {
        Assert.StartsWith("fuse: refactor takes rename, move, adjust-namespaces, fix-usings or batch, not 'frobnicate'", Refused(RefactorArguments.Parse(["frobnicate"])), StringComparison.Ordinal);
    }

    [Fact]
    public void An_option_of_another_operation_is_refused()
    {
        Assert.Contains(
            "'--keep-file-name' is not a fuse refactor move option",
            Refused(RefactorArguments.Parse(["move", "src/A.cs", "--to", "src/Core", "--keep-file-name"])),
            StringComparison.Ordinal);
    }

    [Fact]
    public void After_two_dashes_every_token_is_a_path()
    {
        var arguments = Parsed(RefactorArguments.Parse(["move", "--to", "src/Core", "--", "--json", "-h.cs"]));

        Assert.Equal(["--json", "-h.cs"], Assert.IsType<RefactorArguments.Command.Move>(arguments.Operation).Sources);
        Assert.False(arguments.Json);
    }

    [Fact]
    public void ToSpec_maps_each_command_to_its_wire_operation()
    {
        Assert.IsType<RefactorOpSpec.Rename>(Parsed(RefactorArguments.Parse(["rename", "--symbol", "Lib.Calc.Add", "--to", "Sum"])).ToSpec([]));
        var move = Assert.IsType<RefactorOpSpec.Move>(Parsed(RefactorArguments.Parse(["move", "src/A.cs", "--to", "src/Core", "--no-namespace"])).ToSpec([]));
        Assert.Equal(("src/A.cs", "src/Core", false), (Assert.Single(move.Sources), move.Destination, move.UpdateNamespace));
        Assert.Equal(["Lib"], Assert.IsType<RefactorOpSpec.AdjustNamespaces>(Parsed(RefactorArguments.Parse(["adjust-namespaces", "Lib"])).ToSpec([])).Paths);
        Assert.Equal(["Lib"], Assert.IsType<RefactorOpSpec.FixUsings>(Parsed(RefactorArguments.Parse(["fix-usings", "Lib"])).ToSpec([])).Paths);
    }

    [Fact]
    public void ToSpec_puts_the_manifest_operations_in_a_batch()
    {
        var arguments = Parsed(RefactorArguments.Parse(["batch", "--file", "ops.json"]));

        var batch = Assert.IsType<RefactorOpSpec.Batch>(arguments.ToSpec([new RefactorOpSpec.FixUsings(["Lib"])]));

        Assert.Equal("ops.json", Assert.IsType<RefactorArguments.Command.Batch>(arguments.Operation).ManifestFile);
        Assert.IsType<RefactorOpSpec.FixUsings>(Assert.Single(batch.Operations));
    }

    [Fact]
    public void A_manifest_envelope_reads_its_operations()
    {
        var operations = ParsedManifest(RefactorManifestParser.Parse("""
            {"operations":[
              {"op":"Rename","target":{"by":"BySymbol","qualifiedName":"Lib.Calc.Add"},"newName":"Sum"},
              {"op":"FixUsings","paths":["Lib"]}
            ]}
            """));

        Assert.Equal(2, operations.Length);
        var rename = Assert.IsType<RefactorOpSpec.Rename>(operations[0]);
        Assert.Equal(("Lib.Calc.Add", "Sum"), (Assert.IsType<SymbolTargetSpec.BySymbol>(rename.Target).QualifiedName, rename.NewName));
        Assert.Equal(["Lib"], Assert.IsType<RefactorOpSpec.FixUsings>(operations[1]).Paths);
    }

    [Fact]
    public void An_ndjson_manifest_reads_one_operation_per_line()
    {
        var operations = ParsedManifest(RefactorManifestParser.Parse("""
            {"op":"Move","sources":["Lib/Calc.cs"],"destination":"Lib/Core"}
            {"op":"AdjustNamespaces","paths":["Lib"]}
            """));

        Assert.Equal(2, operations.Length);
        Assert.IsType<RefactorOpSpec.Move>(operations[0]);
        Assert.Equal(["Lib"], Assert.IsType<RefactorOpSpec.AdjustNamespaces>(operations[1]).Paths);
    }

    [Fact]
    public void A_single_operation_is_a_manifest_of_one()
    {
        var operations = ParsedManifest(RefactorManifestParser.Parse("""{"op":"FixUsings","paths":["Lib"]}"""));

        Assert.Equal(["Lib"], Assert.IsType<RefactorOpSpec.FixUsings>(Assert.Single(operations)).Paths);
    }

    [Fact]
    public void An_empty_manifest_is_refused()
    {
        Assert.Equal(
            "fuse: the refactor batch manifest is empty; give {\"operations\": [...]} or one operation per line",
            RefusedManifest(RefactorManifestParser.Parse("  \n ")));
    }

    [Fact]
    public void A_manifest_without_operations_is_refused()
    {
        Assert.StartsWith("fuse: the refactor batch manifest holds no operations", RefusedManifest(RefactorManifestParser.Parse("""{"operations":[]}""")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_naming_a_batch_step_is_refused()
    {
        Assert.Contains(
            "manifest operation 1 is a batch; a batch manifest holds only rename, move, adjust_namespaces and fix_usings steps",
            RefusedManifest(RefactorManifestParser.Parse("""{"operations":[{"op":"Batch","operations":[{"op":"FixUsings","paths":["Lib"]}]}]}""")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_at_the_limit_parses_and_one_over_it_is_refused()
    {
        var line = """{"op":"FixUsings","paths":["Lib"]}""";
        var atLimit = string.Join('\n', Enumerable.Repeat(line, RefactorArguments.MaxBatchOperations));
        var overLimit = string.Join('\n', Enumerable.Repeat(line, RefactorArguments.MaxBatchOperations + 1));

        Assert.Equal(RefactorArguments.MaxBatchOperations, ParsedManifest(RefactorManifestParser.Parse(atLimit)).Length);
        Assert.Equal(
            $"fuse: the manifest names {RefactorArguments.MaxBatchOperations + 1} operations, more than the {RefactorArguments.MaxBatchOperations} one batch runs; split it",
            RefusedManifest(RefactorManifestParser.Parse(overLimit)));
    }

    [Fact]
    public void A_manifest_line_that_is_not_json_names_its_line()
    {
        Assert.StartsWith("fuse: manifest line 2 is not JSON", RefusedManifest(RefactorManifestParser.Parse("{\"op\":\"FixUsings\",\"paths\":[\"Lib\"]}\nnot json")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_operation_that_is_not_a_refactor_operation_names_its_index()
    {
        Assert.StartsWith(
            "fuse: manifest operation 1 is not a refactor operation",
            RefusedManifest(RefactorManifestParser.Parse("""{"operations":[{"op":"Unknown"}]}""")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_that_is_not_an_object_is_refused()
    {
        Assert.Equal(
            "fuse: the manifest is a JSON object {\"operations\": [...]} or one operation JSON object per line",
            RefusedManifest(RefactorManifestParser.Parse("[1,2]")));
    }

    [Fact]
    public void A_preview_lists_moves_edits_deletes_conflicts_errors_and_mentions()
    {
        var plan = new RefactorPlanReport(
            false,
            "rename Calc to Sum",
            [new PlannedMove("src/Old.cs", "src/New.cs", "base")],
            [new PlannedEdit("src/App.cs", "base", [new TextSpanEdit(0, 3, "Sum")])],
            ["src/Gone.cs"],
            [new ReportedRefactorConflict("SessionOwnership", "src/App.cs", "session claude-2 owns it")],
            [ReportedError.Create("src/App.cs", 4, 9, "CS0103", "no Sum") with { Cause = new ReportedCause(CauseKind.Removed, "public int Add(int a, int b)") }],
            ["docs/readme.md"],
            null,
            12);

        var lines = RefactorRenderer.Render(plan, includeDiff: false, applied: false).Split('\n');

        Assert.Equal(
            [
                "fuse refactor (preview): rename Calc to Sum",
                "  move: src/Old.cs -> src/New.cs",
                "  edit: src/App.cs (1 edit(s))",
                "  delete: src/Gone.cs",
                "  conflict: SessionOwnership src/App.cs: session claude-2 owns it",
                "  error: src/App.cs(4,9): error CS0103: no Sum",
                "    removed: public int Add(int a, int b)",
                "  mention: docs/readme.md",
                "  mentions name changed names in non-C# files; they are advisory and not edited",
                "  plan: not clean",
            ],
            lines);
    }

    [Fact]
    public void A_diff_renders_the_diff_alone_for_piping()
    {
        var plan = Clean() with { UnifiedDiff = "rename from src/Old.cs\nrename to src/New.cs\n--- a/src/Old.cs\n+++ b/src/New.cs" };

        Assert.Equal(plan.UnifiedDiff, RefactorRenderer.Render(plan, includeDiff: true, applied: false));
    }

    [Fact]
    public void An_applied_plan_reads_applied_and_carries_its_diff()
    {
        var plan = Clean() with { UnifiedDiff = "--- a/src/A.cs\n+++ b/src/A.cs" };

        var text = RefactorRenderer.Render(plan, includeDiff: true, applied: true);

        Assert.StartsWith("fuse refactor (applied): nothing to change", text, StringComparison.Ordinal);
        Assert.Contains("  plan: clean", text, StringComparison.Ordinal);
        Assert.EndsWith(plan.UnifiedDiff, text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_list_is_capped_and_counts_the_rest()
    {
        var moves = Enumerable.Range(1, RefactorRenderer.MaxListed + 2)
            .Select(i => new PlannedMove($"src/F{i}.cs", $"src/G{i}.cs", "base"))
            .ToArray();
        var plan = new RefactorPlanReport(true, "", moves, [], [], [], [], [], null, 1);

        var lines = RefactorRenderer.Render(plan, includeDiff: false, applied: false).Split('\n');

        Assert.Equal($"fuse refactor (preview): {moves.Length} move(s), 0 edit(s), 0 delete(s), 0 conflict(s), 0 error(s)", lines[0]);
        Assert.Equal(RefactorRenderer.MaxListed + 3, lines.Length);
        Assert.Equal("  ... 2 more move(s)", lines[^2]);
        Assert.Equal("  plan: clean", lines[^1]);
    }

    [Fact]
    public void Json_renders_the_plan_object()
    {
        var plan = Clean("rename Calc to Sum");

        using var document = JsonDocument.Parse(RefactorRenderer.RenderJson(plan));

        Assert.True(document.RootElement.GetProperty("isClean").GetBoolean());
        Assert.Equal("rename Calc to Sum", document.RootElement.GetProperty("summary").GetString());
        Assert.Empty(document.RootElement.GetProperty("moves").EnumerateArray());
    }
}
