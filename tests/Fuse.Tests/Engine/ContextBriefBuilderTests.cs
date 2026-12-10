using Fuse.Failures;
using Fuse.Inspection.Brief;
using Fuse.Operations;
using Fuse.Operations.Swarm;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     A brief is the context pack a worker slice starts from: the owned files and their projects, the external
///     outlines the slice references ranked by frequency, the owning test projects' fixtures, and the guard
///     boundaries it touches, all inside one byte budget. These tests build briefs over the standard fixture
///     repository through the in-process workspace, the way the engine route builds them from a pinned generation.
/// </summary>
public class ContextBriefBuilderTests
{
    private static readonly string[] AppProgram = ["App/Program.cs"];

    [Fact]
    public async Task A_brief_names_the_owning_project_its_framework_and_its_direct_references()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var brief = await BuildAsync(engine, AppProgram);

        Assert.Equal(["App/Program.cs"], brief.OwnedFiles);
        Assert.Equal(["App"], brief.OwningProjects);
        Assert.Contains("App: net10.0", brief.TargetFrameworks);
        Assert.Contains("Lib", brief.ProjectReferences);
        Assert.Contains("Lib", brief.AllowedDependencies);
        Assert.Contains("Lib.Tests", brief.DisallowedDependencies);
        Assert.DoesNotContain("App", brief.DisallowedDependencies);
        Assert.False(brief.Truncated);
        Assert.True(brief.UsedBytes <= brief.BudgetBytes, $"used {brief.UsedBytes} of {brief.BudgetBytes}");
    }

    [Fact]
    public async Task A_brief_ranks_the_referenced_external_outlines_by_frequency()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var brief = await BuildAsync(engine, AppProgram);

        var calc = Assert.Single(brief.ReferencedSymbols, symbol => symbol.Symbol == "Lib.Calc");
        Assert.Equal("Lib", calc.Project);
        Assert.Equal("Lib/Calc.cs", calc.File);
        Assert.Contains("public int Add(int a, int b)", calc.Members);
        Assert.Contains("public int Mul(int a, int b)", calc.Members);
        Assert.True(calc.ReferenceCount >= 2, $"Calc is referenced {calc.ReferenceCount} time(s)");

        var greeter = Assert.Single(brief.ReferencedSymbols, symbol => symbol.Symbol == "Lib.IGreeter");
        Assert.Contains(greeter.Members, member => member.Contains("Greet(string name)", StringComparison.Ordinal));

        // Framework types carry no declaring syntax in the repository, so they never crowd the pack out.
        Assert.DoesNotContain(brief.ReferencedSymbols, symbol => symbol.Symbol.Contains("System.Console", StringComparison.Ordinal));
        var counts = brief.ReferencedSymbols.Select(symbol => symbol.ReferenceCount).ToArray();
        Assert.True(counts.Zip(counts.Skip(1)).All(pair => pair.First >= pair.Second), "symbols are ranked by frequency, most referenced first");
    }

    [Fact]
    public async Task A_directory_brief_covers_every_file_the_directory_owns()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var brief = await BuildAsync(engine, ["App"]);

        Assert.Contains("App/Program.cs", brief.OwnedFiles);
        Assert.Contains("App/Report.cs", brief.OwnedFiles);
        var formatter = Assert.Single(brief.ReferencedSymbols, symbol => symbol.Symbol == "Lib.Formatter");
        Assert.Contains(formatter.Members, member => member.Contains("Format(int value)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_project_brief_names_every_target_framework()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var brief = await BuildAsync(engine, ["Multi/Multi.csproj"]);

        Assert.Equal(["Multi/Shape.cs"], brief.OwnedFiles);
        var line = Assert.Single(brief.TargetFrameworks);
        Assert.Contains("net8.0", line, StringComparison.Ordinal);
        Assert.Contains("net10.0", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_glob_brief_covers_the_files_it_matches()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var brief = await BuildAsync(engine, ["Lib/*.cs"]);

        Assert.Equal(["Lib/Calc.cs", "Lib/Formatter.cs", "Lib/Greeting.cs"], brief.OwnedFiles);
        Assert.Equal(["Lib"], brief.OwningProjects);
    }

    [Fact]
    public async Task A_brief_carries_the_owning_test_projects_fixtures()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var brief = await BuildAsync(engine, ["Lib/Calc.cs"]);

        var calcTests = Assert.Single(brief.TestFixtures, fixture => fixture.TypeName == "Lib.Tests.CalcTests");
        Assert.Equal("Lib.Tests", calcTests.Project);
        Assert.Equal("Lib.Tests/CalcTests.cs", calcTests.File);
        Assert.Contains(calcTests.Members, member => member.Contains("Adds()", StringComparison.Ordinal));
        Assert.Contains(calcTests.Members, member => member.Contains("NewCalc()", StringComparison.Ordinal));

        var greeterTests = Assert.Single(brief.TestFixtures, fixture => fixture.TypeName == "Lib.Tests.GreeterTests");
        Assert.Contains(greeterTests.Members, member => member.Contains("Greets()", StringComparison.Ordinal));
        Assert.DoesNotContain(brief.TestFixtures, fixture => fixture.Project == "App.Tests");
    }

    [Fact]
    public async Task A_brief_lists_only_the_guard_patterns_that_intersect_the_slice()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();
        var brief = await ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            generation,
            AppProgram,
            ContextBriefBuilder.DefaultBudgetBytes,
            ["App/Program.cs", "Lib/**", "Nope/**"],
            TestContext.Current.CancellationToken);

        // App/Program.cs intersects directly; Lib/** matches the declaring files of the referenced Lib types.
        Assert.Contains("App/Program.cs", brief.ActiveGuards);
        Assert.Contains("Lib/**", brief.ActiveGuards);
        Assert.DoesNotContain("Nope/**", brief.ActiveGuards);
    }

    [Fact]
    public async Task A_brief_over_the_budget_reports_truncation_and_keeps_every_owned_file()
    {
        var repo = FixtureRepo.CreateStandard();
        for (var i = 0; i < 120; i++)
        {
            repo.Write(
                $"Lib/Extra{i:D3}.cs",
                $"namespace Lib;\n\npublic class Extra{i:D3}\n{{\n    public int Value{i:D3}() => {i};\n}}\n");
        }

        await using var engine = await InProcessEngine.StartAsync(repo);
        var brief = await BuildAsync(engine, ["Lib"], budgetBytes: ContextBriefBuilder.MinBudgetBytes);

        Assert.True(brief.Truncated);
        Assert.Contains("Lib/Calc.cs", brief.OwnedFiles);
        Assert.Contains("Lib/Extra000.cs", brief.OwnedFiles);
        Assert.True(brief.UsedBytes > brief.BudgetBytes, "the owned files alone pass the smallest budget, and the pack says so");
    }

    [Fact]
    public async Task A_brief_is_deterministic_across_builds()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var first = await BuildAsync(engine, AppProgram);
        var second = await BuildAsync(engine, AppProgram);

        Assert.Equal(first.OwnedFiles, second.OwnedFiles);
        Assert.Equal(
            first.ReferencedSymbols.Select(symbol => symbol.Symbol),
            second.ReferencedSymbols.Select(symbol => symbol.Symbol));
        Assert.Equal(first.UsedBytes, second.UsedBytes);
    }

    [Fact]
    public async Task A_brief_refuses_a_budget_outside_its_range()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();

        var error = await Assert.ThrowsAsync<FuseException>(() => ContextBriefBuilder.BuildAsync(
            engine.Workspace, generation, AppProgram, ContextBriefBuilder.MinBudgetBytes - 1, TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.InvalidPath, error.Code);
    }

    [Fact]
    public async Task A_brief_refuses_paths_that_name_no_slice()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<FuseException>(() => ContextBriefBuilder.BuildAsync(
            engine.Workspace, generation, [], ContextBriefBuilder.DefaultBudgetBytes, token));
        await Assert.ThrowsAsync<FuseException>(() => ContextBriefBuilder.BuildAsync(
            engine.Workspace, generation, ["Lib/Missing.cs"], ContextBriefBuilder.DefaultBudgetBytes, token));
        await Assert.ThrowsAsync<FuseException>(() => ContextBriefBuilder.BuildAsync(
            engine.Workspace, generation, ["Nope/*.cs"], ContextBriefBuilder.DefaultBudgetBytes, token));

        engine.Repo.Write("App/notes.md", "notes\n");
        await Assert.ThrowsAsync<FuseException>(() => ContextBriefBuilder.BuildAsync(
            engine.Workspace, generation, ["App/notes.md"], ContextBriefBuilder.DefaultBudgetBytes, token));
    }

    [Fact]
    public void Brief_arguments_parse_the_budget_range_and_refuse_outside_it()
    {
        var parsed = BriefArguments.Parse(["App/Program.cs", "--budget=4096", "--json"]);
        var value = ((ParseResult<BriefArguments>.Parsed)parsed).Value;
        Assert.Equal(4096, value.BudgetBytes);
        Assert.True(value.Json);

        var below = BriefArguments.Parse(["App/Program.cs", "--budget", "1024"]);
        var refused = Assert.IsType<ParseResult<BriefArguments>.Refused>(below);
        Assert.Contains("--budget 1024 is outside the range", refused.Message, StringComparison.Ordinal);

        var notANumber = BriefArguments.Parse(["App/Program.cs", "--budget", "lots"]);
        Assert.IsType<ParseResult<BriefArguments>.Refused>(notANumber);

        var missing = BriefArguments.Parse(["--json"]);
        Assert.IsType<ParseResult<BriefArguments>.Refused>(missing);

        var unknown = BriefArguments.Parse(["App/Program.cs", "--workers", "2"]);
        Assert.IsType<ParseResult<BriefArguments>.Refused>(unknown);
    }

    [Fact]
    public void The_renderer_prints_the_pack_as_text_and_as_json()
    {
        var report = new BriefReport(
            16384,
            120,
            Truncated: true,
            OwnedFiles: ["App/Program.cs"],
            OwningProjects: ["App"],
            ProjectReferences: ["Lib"],
            ActiveGuards: ["App/Program.cs"],
            ReferencedSymbols:
            [
                new BriefReport.SymbolEntry("Lib.Calc", "Lib", "Lib/Calc.cs", 3, ["public int Add(int a, int b)"]),
            ],
            TestFixtures:
            [
                new BriefReport.TestFixtureEntry("App.Tests.ReportTests", "App.Tests", "App.Tests/ReportTests.cs", ["public void Formats()"]),
            ]);

        var text = BriefRenderer.Render(report, json: false);
        Assert.Equal(Outcome.Clean, text.Outcome);
        Assert.Contains("App/Program.cs", text.Text, StringComparison.Ordinal);
        Assert.Contains("owning projects: App", text.Text, StringComparison.Ordinal);
        Assert.Contains("active guards: App/Program.cs", text.Text, StringComparison.Ordinal);
        Assert.Contains("Lib.Calc (Lib, Lib/Calc.cs)", text.Text, StringComparison.Ordinal);
        Assert.Contains("public int Add(int a, int b)", text.Text, StringComparison.Ordinal);
        Assert.Contains("truncated", text.Text, StringComparison.Ordinal);

        var json = BriefRenderer.Render(report, json: true);
        Assert.Contains("\"ownedFiles\"", json.Text, StringComparison.Ordinal);
        Assert.Contains("Lib.Calc", json.Text, StringComparison.Ordinal);
    }

    /// <summary>Builds a brief for <paramref name="paths"/> from the engine's pinned generation.</summary>
    private static async Task<SliceContextBrief> BuildAsync(InProcessEngine engine, string[] paths, int? budgetBytes = null) =>
        await ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            paths,
            budgetBytes ?? ContextBriefBuilder.DefaultBudgetBytes,
            TestContext.Current.CancellationToken);
}
