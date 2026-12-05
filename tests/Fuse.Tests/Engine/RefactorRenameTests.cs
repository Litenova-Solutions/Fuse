using Fuse.Failures;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Refactor.Transforms;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Engine;

/// <summary>
/// The rename transform: method and type renames reach every referencing project, a renamed top-level type
/// plans a file move unless told to keep the file name, same-named properties, locals, comments, and strings
/// stay untouched, and invalid names, missing or ambiguous symbols, and existing destinations are refused.
/// </summary>
public class RefactorRenameTests
{
    [Fact]
    public async Task Rename_method_updates_definitions_and_references_across_projects()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");

        var result = await RenameAsync(scope, engine, new NavigationTarget.BySymbol("Lib.Calc.Add"), "Plus");

        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Moves);
        Assert.Equal("Add", Assert.Single(result.OldNamesForAdvisoryScan));
        var calc = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib/Calc.cs"), cancellationToken);
        Assert.Contains("Plus(int a, int b)", calc, StringComparison.Ordinal);
        var program = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("App/Program.cs"), cancellationToken);
        Assert.Contains(".Plus(1, 2)", program, StringComparison.Ordinal);
        var tests = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib.Tests/CalcTests.cs"), cancellationToken);
        Assert.Contains(".Plus(1, 2)", tests, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rename_method_at_a_location_updates_the_token_there()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = engine.Repo.PathOf("Lib/Calc.cs");
        var lines = engine.Repo.Read("Lib/Calc.cs").Split('\n');
        var line = Array.FindIndex(lines, l => l.Contains("public int Mul", StringComparison.Ordinal)) + 1;
        var column = lines[line - 1].IndexOf("Mul", StringComparison.Ordinal) + 1;

        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");
        var result = await RenameAsync(scope, engine, new NavigationTarget.AtLocation(path, line, column), "Multiply");

        Assert.Empty(result.Conflicts);
        var calc = await DocumentTextAsync(result.Solution, path, cancellationToken);
        Assert.Contains("Multiply(int a, int b)", calc, StringComparison.Ordinal);
        Assert.DoesNotContain(" Mul(", calc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rename_type_plans_a_file_move_unless_keep_file_name_is_set()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");
        var root = engine.Repo.Root;
        var target = new NavigationTarget.BySymbol("Lib.Calc");

        var moved = await RenameAsync(scope, engine, target, "Calculator", keepFileName: false);

        Assert.Empty(moved.Conflicts);
        var planned = Assert.Single(moved.Moves);
        Assert.Equal(root.PathOf("Lib/Calc.cs"), planned.Source);
        Assert.Equal(root.PathOf("Lib/Calculator.cs"), planned.Target);
        var renamed = await DocumentTextAsync(moved.Solution, root.PathOf("Lib/Calc.cs"), cancellationToken);
        Assert.Contains("class Calculator", renamed, StringComparison.Ordinal);

        var kept = await RenameAsync(scope, engine, target, "Calculator", keepFileName: true);

        Assert.Empty(kept.Moves);
        Assert.Empty(kept.Conflicts);

        var cased = await RenameAsync(scope, engine, target, "CALC", keepFileName: false);
        var casedMove = Assert.Single(cased.Moves);
        Assert.Equal(root.PathOf("Lib/CALC.cs"), casedMove.Target);
    }

    [Fact]
    public async Task Same_named_property_local_comment_and_string_stay_untouched()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        engine.Repo.Write(
            "Lib/Holder.cs",
            """
            namespace Lib;

            public class Holder
            {
                // Add the numbers together.
                public int Add { get; set; }

                public string Label => "Add";

                public int Use(int Add) => Add + 1;
            }
            """);
        await engine.SyncAsync("Lib/Holder.cs");

        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");
        var result = await RenameAsync(scope, engine, new NavigationTarget.BySymbol("Lib.Calc.Add"), "Plus");

        Assert.Empty(result.Conflicts);
        var holder = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib/Holder.cs"), cancellationToken);
        Assert.Contains("public int Add { get; set; }", holder, StringComparison.Ordinal);
        Assert.Contains("public int Use(int Add) => Add + 1;", holder, StringComparison.Ordinal);
        Assert.Contains("// Add the numbers together.", holder, StringComparison.Ordinal);
        Assert.Contains("\"Add\"", holder, StringComparison.Ordinal);
        Assert.DoesNotContain("Plus", holder, StringComparison.Ordinal);
        var calc = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib/Calc.cs"), cancellationToken);
        Assert.Contains("Plus(int a, int b)", calc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_and_same_names_are_refused()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");
        var target = new NavigationTarget.BySymbol("Lib.Calc.Add");

        var invalid = await Assert.ThrowsAsync<FuseException>(() => RenameAsync(scope, engine, target, "1Bad"));
        Assert.Equal(ErrorCode.InvalidPath, invalid.Code);
        Assert.Contains("1Bad", invalid.Message, StringComparison.Ordinal);

        var same = await Assert.ThrowsAsync<FuseException>(() => RenameAsync(scope, engine, target, "Add"));
        Assert.Equal(ErrorCode.InvalidPath, same.Code);
        Assert.Contains("already named", same.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_and_ambiguous_symbols_are_refused()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");

        var unknown = await Assert.ThrowsAsync<FuseException>(() => RenameAsync(scope, engine, new NavigationTarget.BySymbol("Nope.Missing"), "Found"));
        Assert.Equal(ErrorCode.SymbolNotFound, unknown.Code);
        Assert.Contains("Nope.Missing", unknown.Message, StringComparison.Ordinal);

        engine.Repo.Write(
            "Lib/Calc.cs",
            """
            namespace Lib;

            public class Calc
            {
                public int Add(int a, int b) => a + b;

                public int Add(int a, int b, int c) => a + b + c;

                public int Mul(int a, int b) => a * b;
            }
            """);
        await engine.SyncAsync("Lib/Calc.cs");
        var overloaded = await LoadScopeAsync(engine, "Lib/Calc.cs");

        var ambiguous = await Assert.ThrowsAsync<FuseException>(() => RenameAsync(overloaded, engine, new NavigationTarget.BySymbol("Lib.Calc.Add"), "Plus"));
        Assert.Equal(ErrorCode.AmbiguousSymbol, ambiguous.Code);
        Assert.Contains("--at", ambiguous.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_destination_file_is_a_conflict()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");

        var result = await RenameAsync(scope, engine, new NavigationTarget.BySymbol("Lib.Calc"), "Formatter", keepFileName: false);

        Assert.Empty(result.Moves);
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(RefactorConflictKind.DestinationExists, conflict.Kind);
        Assert.Contains("Formatter", conflict.Message, StringComparison.Ordinal);
        Assert.Equal("Calc", Assert.Single(result.OldNamesForAdvisoryScan));
    }

    [Fact]
    public async Task By_file_resolves_a_single_type_and_refuses_a_shared_file()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");
        var root = engine.Repo.Root;

        var filed = await RenameAsync(scope, engine, new NavigationTarget.ByFile(root.PathOf("Lib/Calc.cs")), "Calculator", keepFileName: false);

        Assert.Empty(filed.Conflicts);
        var move = Assert.Single(filed.Moves);
        Assert.Equal(root.PathOf("Lib/Calculator.cs"), move.Target);

        var shared = await Assert.ThrowsAsync<FuseException>(() => RenameAsync(scope, engine, new NavigationTarget.ByFile(root.PathOf("Lib/Greeting.cs")), "Salutation", keepFileName: false));
        Assert.Equal(ErrorCode.SymbolNotFound, shared.Code);
    }

    [Fact]
    public async Task Multi_targeted_rename_updates_all_variants()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scope = await LoadScopeAsync(engine, "Multi/Shape.cs");

        var result = await RenameAsync(scope, engine, new NavigationTarget.BySymbol("Multi.Shape.Sides"), "Edges");

        Assert.Empty(result.Conflicts);
        var texts = new List<string>();
        foreach (var project in result.Solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not null && engine.Repo.PathOf("Multi/Shape.cs").Matches(document.FilePath))
                {
                    texts.Add((await document.GetTextAsync(cancellationToken)).ToString());
                }
            }
        }

        Assert.True(texts.Count >= 2, "Multi builds for two target frameworks, so both variants rename.");
        foreach (var text in texts)
        {
            Assert.Contains("Edges(int count)", text, StringComparison.Ordinal);
        }
    }

    private static async Task<RefactorScope> LoadScopeAsync(InProcessEngine engine, string relative)
    {
        var generation = engine.Workspace.PinGeneration();
        return await RefactorScopeLoader.LoadAsync(engine.Workspace, generation, [engine.Repo.PathOf(relative)], TestContext.Current.CancellationToken);
    }

    private static Task<TransformStepResult> RenameAsync(RefactorScope scope, InProcessEngine engine, NavigationTarget target, string newName, bool keepFileName = true, bool renameOverloads = false, bool renameInComments = false)
    {
        var command = new RefactorCommand.Rename(target, newName, keepFileName, renameOverloads, renameInComments);
        return RenameTransform.ApplyAsync(scope.SourceSolution, engine.Repo.Root, scope.Generation.Graph, scope.ScopeProjectIds, command, TestContext.Current.CancellationToken);
    }

    private static async Task<string> DocumentTextAsync(Solution solution, RepoPath path, CancellationToken cancellationToken)
    {
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not null && path.Matches(document.FilePath))
                {
                    return (await document.GetTextAsync(cancellationToken)).ToString();
                }
            }
        }

        throw new InvalidOperationException("No document is at " + path.Relative + ".");
    }
}
