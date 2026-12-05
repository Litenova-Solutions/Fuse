using Fuse.Operations;
using Fuse.Operations.Navigation;
using Fuse.Protocol.Navigation;
namespace Fuse.Tests.Unit;

public class OutlineArgumentsTests
{
    private static OutlineArguments Parsed(ParseResult<OutlineArguments> parsed) =>
        Assert.IsType<ParseResult<OutlineArguments>.Parsed>(parsed).Value;

    private static string Refused(ParseResult<OutlineArguments> parsed) =>
        Assert.IsType<ParseResult<OutlineArguments>.Refused>(parsed).Message;

    [Fact]
    public void No_path_and_no_project_is_refused_with_usage()
    {
        var message = Refused(OutlineArguments.Parse([]));

        Assert.Equal(OutlineArguments.Usage, message);
    }

    [Fact]
    public void Paths_are_kept_as_named()
    {
        var arguments = Parsed(OutlineArguments.Parse(["src/Lib/Calc.cs", "src/App"]));

        Assert.Equal(["src/Lib/Calc.cs", "src/App"], arguments.Paths);
        Assert.Null(arguments.Project);
        Assert.False(arguments.TypesOnly);
        Assert.False(arguments.Json);
    }

    [Theory]
    [InlineData("--project", "Lib")]
    [InlineData("--project=Lib")]
    public void Project_takes_its_value_after_a_space_or_an_equals_sign(params string[] args)
    {
        var arguments = Parsed(OutlineArguments.Parse(args));

        Assert.Equal("Lib", arguments.Project);
        Assert.Empty(arguments.Paths);
    }

    [Fact]
    public void Project_and_paths_together_are_kept()
    {
        var arguments = Parsed(OutlineArguments.Parse(["src/Lib", "--project", "src/Lib/Lib.csproj"]));

        Assert.Equal(["src/Lib"], arguments.Paths);
        Assert.Equal("src/Lib/Lib.csproj", arguments.Project);
    }

    [Fact]
    public void Project_without_a_value_is_refused()
    {
        var message = Refused(OutlineArguments.Parse(["--project"]));

        Assert.Contains("--project takes a project name or .csproj path", message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_project_is_refused()
    {
        var equalsMessage = Refused(OutlineArguments.Parse(["--project="]));
        Assert.Contains("--project takes a project name or .csproj path", equalsMessage, StringComparison.Ordinal);

        var blankMessage = Refused(OutlineArguments.Parse(["--project", " "]));
        Assert.Contains("--project takes a project name or .csproj path", blankMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Types_and_json_are_read()
    {
        var arguments = Parsed(OutlineArguments.Parse(["--types", "--json", "src/Lib"]));

        Assert.True(arguments.TypesOnly);
        Assert.True(arguments.Json);
        Assert.Equal(["src/Lib"], arguments.Paths);
    }

    [Fact]
    public void After_two_dashes_every_token_is_a_path()
    {
        var arguments = Parsed(OutlineArguments.Parse(["--", "--types", "--json"]));

        Assert.False(arguments.TypesOnly);
        Assert.False(arguments.Json);
        Assert.Equal(["--types", "--json"], arguments.Paths);
    }

    [Fact]
    public void A_single_dash_starts_a_path()
    {
        var arguments = Parsed(OutlineArguments.Parse(["-Notes.cs"]));

        Assert.Equal(["-Notes.cs"], arguments.Paths);
    }

    [Fact]
    public void Help_tokens_are_dropped()
    {
        var arguments = Parsed(OutlineArguments.Parse(["--help", "src/Lib"]));

        Assert.Equal(["src/Lib"], arguments.Paths);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--type")]
    public void An_unknown_option_is_refused(string token)
    {
        var message = Refused(OutlineArguments.Parse([token]));

        Assert.Equal($"fuse: '{token}' is not a fuse outline option\n{OutlineArguments.Usage}", message);
    }

    [Fact]
    public void The_skeleton_cap_is_two_hundred_paths()
    {
        var allowed = Parsed(OutlineArguments.Parse(Enumerable.Repeat("src/Lib", OutlineArguments.MaxFiles).ToArray()));
        var refused = OutlineOperation.Refusal(new OutlineArguments(Enumerable.Repeat("src/Lib", OutlineArguments.MaxFiles + 1).ToArray(), null, false, false));

        Assert.Equal(200, OutlineArguments.MaxFiles);
        Assert.Equal(Enumerable.Repeat("src/Lib", OutlineArguments.MaxFiles), allowed.Paths);
        Assert.NotNull(refused);
        Assert.Contains($"{OutlineArguments.MaxFiles + 1} paths", refused, StringComparison.Ordinal);
        Assert.Contains("--types", refused, StringComparison.Ordinal);
    }

    [Fact]
    public void The_types_cap_is_one_thousand_paths()
    {
        var atCap = OutlineOperation.Refusal(new OutlineArguments(Enumerable.Repeat("src/Lib", OutlineArguments.MaxTypesOnlyFiles).ToArray(), null, true, false));
        var overCap = OutlineOperation.Refusal(new OutlineArguments(Enumerable.Repeat("src/Lib", OutlineArguments.MaxTypesOnlyFiles + 1).ToArray(), null, true, false));

        Assert.Equal(1000, OutlineArguments.MaxTypesOnlyFiles);
        Assert.Null(atCap);
        Assert.NotNull(overCap);
        Assert.Contains($"{OutlineArguments.MaxTypesOnlyFiles + 1} paths", overCap, StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_alone_needs_no_path()
    {
        Assert.Null(OutlineOperation.Refusal(new OutlineArguments([], "Lib", false, false)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void An_empty_path_is_refused(string path)
    {
        var refusal = OutlineOperation.Refusal(new OutlineArguments([path], null, false, false));

        Assert.NotNull(refusal);
        Assert.Contains("is empty", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void A_path_with_a_nul_character_is_refused()
    {
        var refusal = OutlineOperation.Refusal(new OutlineArguments(["src/\0Lib.cs"], null, false, false));

        Assert.NotNull(refusal);
        Assert.Contains("is not a valid path", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void Types_mode_renders_one_line_per_declared_type()
    {
        var report = new OutlineReport(
            TypesOnly: true,
            FileCount: 1,
            TypeCount: 2,
            ElapsedMs: 3,
            Files:
            [
                new OutlinedFile("src/Lib/Bank.cs", "Bank",
                [
                    new OutlinedDeclaration("class", "public sealed class BankStatementLine : IBase, IOther", 12,
                        Members: [new OutlinedDeclaration("record", "public record Money(decimal Amount)", 24)]),
                ]),
            ]);

        var result = OutlineRenderer.Render(report, json: false);

        Assert.Equal("Bank.BankStatementLine (sealed class, src/Lib/Bank.cs:12) : IBase, IOther\nBank.BankStatementLine.Money (record, src/Lib/Bank.cs:24)", result.Text);
        Assert.Equal(Outcome.Clean, result.Outcome);
    }

    [Fact]
    public void Skeleton_mode_renders_the_file_header_namespace_and_line_numbers()
    {
        var report = new OutlineReport(
            TypesOnly: false,
            FileCount: 1,
            TypeCount: 1,
            ElapsedMs: 5,
            Files:
            [
                new OutlinedFile("src/Lib/Bank.cs", "Bank",
                [
                    new OutlinedDeclaration("class", "public sealed class BankStatementLine", 12,
                        DocSummary: "A line of a statement.",
                        Attributes: ["Serializable"],
                        Members: [new OutlinedDeclaration("property", "public Money Amount { get; }", 24)]),
                ]),
            ]);

        var result = OutlineRenderer.Render(report, json: false);

        Assert.Equal("// src/Lib/Bank.cs\nnamespace Bank;\n/// A line of a statement.\nL12: [Serializable] public sealed class BankStatementLine\nL24:   public Money Amount { get; }", result.Text);
    }

    [Fact]
    public void Json_renders_the_report_through_the_protocol_context()
    {
        var report = new OutlineReport(false, 0, 0, 1, []);

        var result = OutlineRenderer.Render(report, json: true);

        Assert.Contains("\"typesOnly\":false", result.Text, StringComparison.Ordinal);
        Assert.Contains("\"fileCount\":0", result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("class", true)]
    [InlineData("record struct", true)]
    [InlineData("interface", true)]
    [InlineData("delegate", true)]
    [InlineData("method", false)]
    [InlineData("property", false)]
    public void Type_kinds_are_recognized(string kind, bool expected)
    {
        Assert.Equal(expected, OutlineRenderer.IsTypeKind(kind));
    }
}
