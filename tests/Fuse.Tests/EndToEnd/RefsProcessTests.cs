using System.Text.Json;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.EndToEnd;

/// <summary>
///     <c>fuse refs</c> over a real repository: a type by qualified name, a member by location and by symbol, the
///     implementations of an interface, the reference cap, the JSON report, and the refusals for an unknown symbol,
///     an invalid location, an ambiguous name, and a malformed target.
/// </summary>
public class RefsProcessTests
{
    [Fact]
    public async Task Symbol_lookup_prints_the_header_definitions_and_references_by_project()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var result = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Lib.Calc");

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("", result.Stderr);
            Assert.Contains("fuse: class Calc (Lib)", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("definitions:", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("Lib/Calc.cs:3:14", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("references: ", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("  App:", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("App/Program.cs(", result.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task At_a_member_declaration_and_a_reference_resolve_the_same_symbol()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var declaration = await FuseProcess.RunAsync(repo.Path, null, "refs", "--at", "Lib/Calc.cs:5:16");
            Assert.Equal(0, declaration.ExitCode);
            Assert.Contains("fuse: method", declaration.Stdout, StringComparison.Ordinal);
            Assert.Contains("Add", declaration.Stdout, StringComparison.Ordinal);
            Assert.Contains("Lib/Calc.cs:5:16", declaration.Stdout, StringComparison.Ordinal);

            // Column 15 is the space before Add, so the lookup steps to the nearest identifier on that token boundary.
            var stepped = await FuseProcess.RunAsync(repo.Path, null, "refs", "--at", "Lib/Calc.cs:5:15");
            Assert.Equal(0, stepped.ExitCode);
            Assert.Contains("fuse: method", stepped.Stdout, StringComparison.Ordinal);
            Assert.Contains("Lib/Calc.cs:5:16", stepped.Stdout, StringComparison.Ordinal);

            var program = repo.Read("App/Program.cs").Split('\n');
            var lineIndex = Array.FindIndex(program, line => line.Contains(".Add(", StringComparison.Ordinal));
            Assert.True(lineIndex >= 0, "App/Program.cs calls Add");
            var column = program[lineIndex].IndexOf(".Add(", StringComparison.Ordinal) + 2;

            var usage = await FuseProcess.RunAsync(repo.Path, null, "refs", "--at", $"App/Program.cs:{lineIndex + 1}:{column}");

            Assert.Equal(0, usage.ExitCode);
            Assert.Contains("fuse: method", usage.Stdout, StringComparison.Ordinal);
            Assert.Contains("Lib/Calc.cs:5:", usage.Stdout, StringComparison.Ordinal);
            Assert.Contains("[call]", usage.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Implementations_are_listed_only_with_the_flag()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var with = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Lib.IGreeter", "--implementations");
            Assert.Equal(0, with.ExitCode);
            Assert.Contains("fuse: interface IGreeter (Lib)", with.Stdout, StringComparison.Ordinal);
            Assert.Contains("implementations:", with.Stdout, StringComparison.Ordinal);
            Assert.Contains("Lib/Greeting.cs:8:", with.Stdout, StringComparison.Ordinal);

            var without = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Lib.IGreeter");
            Assert.Equal(0, without.ExitCode);
            Assert.DoesNotContain("implementations:", without.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task The_reference_cap_and_json_shape_the_report()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/Calc.cs", """
                namespace Lib;

                /// <summary>A calculator.</summary>
                public class Calc
                {
                    public int Add(int a, int b) => a + b;

                    public int Mul(int a, int b) => a * b;
                }
                """);

            var capped = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Lib.Calc", "--max", "1");
            Assert.Equal(0, capped.ExitCode);
            Assert.Contains("found, 1 shown (raise --max)", capped.Stdout, StringComparison.Ordinal);

            var json = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Lib.Calc", "--json");
            Assert.Equal(0, json.ExitCode);
            using var document = JsonDocument.Parse(json.Stdout);
            var root = document.RootElement;
            Assert.Equal("class", root.GetProperty("symbolKind").GetString());
            Assert.Equal("Calc", root.GetProperty("displayName").GetString());
            Assert.Equal("Lib", root.GetProperty("owningProject").GetString());
            Assert.Equal("A calculator.", root.GetProperty("docSummary").GetString());
            var definition = Assert.Single(root.GetProperty("definitions").EnumerateArray());
            Assert.Equal("Lib/Calc.cs", definition.GetProperty("path").GetString());
            Assert.Equal(4, definition.GetProperty("line").GetInt32());
            Assert.True(root.GetProperty("totalReferenceCount").GetInt32() > 0);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task An_ambiguous_name_is_refused_with_every_candidate()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/Calc.cs", """
                namespace Lib;

                public class Calc
                {
                    public int Add(int a, int b) => a + b;

                    public int Add(int a, int b, int c) => a + b + c;

                    public int Mul(int a, int b) => a * b;
                }
                """);

            var ambiguous = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Lib.Calc.Add");

            Assert.Equal(2, ambiguous.ExitCode);
            Assert.Equal("", ambiguous.Stdout);
            Assert.Contains("Lib.Calc.Add matches 2 symbols: pick one with --at", ambiguous.Stderr, StringComparison.Ordinal);
            Assert.Contains("Lib/Calc.cs:5:", ambiguous.Stderr, StringComparison.Ordinal);
            Assert.Contains("Lib/Calc.cs:7:", ambiguous.Stderr, StringComparison.Ordinal);
            Assert.Contains(" in Lib", ambiguous.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Unknown_and_invalid_targets_are_refused()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var unknown = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Nope.Missing");
            Assert.Equal(2, unknown.ExitCode);
            Assert.Contains("Nope.Missing", unknown.Stderr, StringComparison.Ordinal);

            var invalid = await FuseProcess.RunAsync(repo.Path, null, "refs", "--at", "Lib/Calc.cs:1:1");
            Assert.Equal(2, invalid.ExitCode);
            Assert.Contains("Lib/Calc.cs:1:1", invalid.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task A_missing_both_or_malformed_target_is_refused_before_the_engine_starts()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });

        var none = await FuseProcess.RunAsync(repo.Path, null, "refs");
        Assert.Equal(2, none.ExitCode);
        Assert.Contains("fuse: refs takes --at <path:line:col> or --symbol <qualified-name>; give one to name the symbol", none.Stderr, StringComparison.Ordinal);

        var both = await FuseProcess.RunAsync(repo.Path, null, "refs", "--at", "Lib/Calc.cs:1:1", "--symbol", "Lib.Calc");
        Assert.Equal(2, both.ExitCode);
        Assert.Contains("fuse: refs takes one target; give --at or --symbol, not both", both.Stderr, StringComparison.Ordinal);

        var max = await FuseProcess.RunAsync(repo.Path, null, "refs", "--symbol", "Lib.Calc", "--max", "0");
        Assert.Equal(2, max.ExitCode);
        Assert.Contains("fuse: --max takes a count of 1 to 10000, not '0'", max.Stderr, StringComparison.Ordinal);
    }
}
