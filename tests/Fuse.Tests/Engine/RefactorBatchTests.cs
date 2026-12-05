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
/// The refactor batch in one transaction: rename, move, and fix-usings steps thread a single solution through
/// a live path map, chain file moves into one net move, union conflicts and advisory names, flatten nested
/// batches, and refuse more than 250 steps up front.
/// </summary>
public class RefactorBatchTests
{
    [Fact]
    public async Task Batch_of_rename_and_fix_usings_updates_callers_and_adds_the_missing_using()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        engine.Repo.Write("App/Holder.cs", "namespace App;\npublic sealed class Holder { public Calc? Current; }\n");
        await engine.SyncAsync("App/Holder.cs");
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs", "App/Holder.cs");

        var result = await BatchAsync(
            scope,
            engine,
            new RefactorCommand.Rename(new NavigationTarget.BySymbol("Lib.Calc.Add"), "Plus", KeepFileName: true, RenameOverloads: false, RenameInComments: false),
            new RefactorCommand.FixUsings([engine.Repo.PathOf("App/Holder.cs")]));

        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Moves);
        Assert.Contains("Add", result.OldNamesForAdvisoryScan);
        var calc = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib/Calc.cs"), cancellationToken);
        Assert.Contains("Plus(int a, int b)", calc, StringComparison.Ordinal);
        var program = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("App/Program.cs"), cancellationToken);
        Assert.Contains(".Plus(1, 2)", program, StringComparison.Ordinal);
        var holder = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("App/Holder.cs"), cancellationToken);
        Assert.Contains("using Lib;", holder, StringComparison.Ordinal);
        Assert.Contains("Calc? Current", holder, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_move_then_rename_addresses_the_file_at_its_moved_path()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scope = await LoadScopeAsync(engine, "Lib/Formatter.cs");

        var result = await BatchAsync(
            scope,
            engine,
            new RefactorCommand.Move([engine.Repo.PathOf("Lib/Formatter.cs")], engine.Repo.PathOf("App/Formatter.cs"), UpdateNamespace: true),
            new RefactorCommand.Rename(new NavigationTarget.ByFile(engine.Repo.PathOf("Lib/Formatter.cs")), "Formatting", KeepFileName: false, RenameOverloads: false, RenameInComments: false));

        Assert.Empty(result.Conflicts);
        var move = Assert.Single(result.Moves);
        Assert.Equal(engine.Repo.PathOf("Lib/Formatter.cs"), move.Source);
        Assert.Equal(engine.Repo.PathOf("App/Formatting.cs"), move.Target);
        var renamed = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("App/Formatting.cs"), cancellationToken);
        Assert.Contains("namespace App;", renamed, StringComparison.Ordinal);
        Assert.Contains("class Formatting", renamed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_rename_then_move_chains_the_renamed_file_to_its_final_path()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");

        var result = await BatchAsync(
            scope,
            engine,
            new RefactorCommand.Rename(new NavigationTarget.BySymbol("Lib.Calc"), "Calculator", KeepFileName: false, RenameOverloads: false, RenameInComments: false),
            new RefactorCommand.Move([engine.Repo.PathOf("Lib/Calc.cs")], engine.Repo.PathOf("Lib/Models"), UpdateNamespace: true));

        Assert.Empty(result.Conflicts);
        var move = Assert.Single(result.Moves);
        Assert.Equal(engine.Repo.PathOf("Lib/Calc.cs"), move.Source);
        Assert.Equal(engine.Repo.PathOf("Lib/Models/Calculator.cs"), move.Target);
        var moved = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib/Models/Calculator.cs"), cancellationToken);
        Assert.Contains("namespace Lib.Models;", moved, StringComparison.Ordinal);
        Assert.Contains("class Calculator", moved, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_of_rename_move_and_fix_usings_applies_as_one_transaction()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs", "Lib/Formatter.cs", "App/Report.cs");

        var result = await BatchAsync(
            scope,
            engine,
            new RefactorCommand.Rename(new NavigationTarget.BySymbol("Lib.Calc.Mul"), "Multiply", KeepFileName: true, RenameOverloads: false, RenameInComments: false),
            new RefactorCommand.Move([engine.Repo.PathOf("Lib/Formatter.cs")], engine.Repo.PathOf("App/Formatter.cs"), UpdateNamespace: true),
            new RefactorCommand.FixUsings([engine.Repo.PathOf("App/Report.cs")]));

        Assert.Empty(result.Conflicts);
        var move = Assert.Single(result.Moves);
        Assert.Equal(engine.Repo.PathOf("Lib/Formatter.cs"), move.Source);
        Assert.Equal(engine.Repo.PathOf("App/Formatter.cs"), move.Target);
        Assert.Contains("Mul", result.OldNamesForAdvisoryScan);
        Assert.Contains("Lib.Formatter", result.OldNamesForAdvisoryScan);
        var calc = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib/Calc.cs"), cancellationToken);
        Assert.Contains("Multiply(int a, int b)", calc, StringComparison.Ordinal);
        var tests = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib.Tests/CalcTests.cs"), cancellationToken);
        Assert.Contains(".Multiply(2, 3)", tests, StringComparison.Ordinal);
        var moved = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("App/Formatter.cs"), cancellationToken);
        Assert.Contains("namespace App;", moved, StringComparison.Ordinal);
        var report = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("App/Report.cs"), cancellationToken);
        Assert.Contains("App.Formatter.Format", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Lib.Formatter.Format", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_over_250_operations_is_refused_up_front()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");
        var operations = Enumerable.Repeat<RefactorCommand>(
            new RefactorCommand.FixUsings([engine.Repo.PathOf("Lib/Calc.cs")]),
            BatchTransform.MaxOperations + 1).ToList();

        var error = await Assert.ThrowsAsync<FuseException>(() => BatchTransform.ApplyAsync(
            scope.SourceSolution,
            engine.Repo.Root,
            scope.Generation.Graph,
            scope.ScopeProjectIds,
            new RefactorCommand.Batch(operations),
            TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.InvalidPath, error.Code);
        Assert.Contains("250", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_unions_conflicts_and_leaves_conflicted_files_untouched()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        engine.Repo.Write("App/AmbA.cs", "namespace AmbA;\npublic sealed class Gadget { }\n");
        engine.Repo.Write("App/AmbB.cs", "namespace AmbB;\npublic sealed class Gadget { }\n");
        engine.Repo.Write("App/UseGadget.cs", "namespace App;\npublic sealed class UseGadget { public Gadget? Held; }\n");
        engine.Repo.Write("App/Taken.cs", "namespace App;\npublic sealed class Taken { }\n");
        await engine.SyncAsync("App/AmbA.cs", "App/AmbB.cs", "App/UseGadget.cs", "App/Taken.cs");
        var before = engine.Repo.Read("App/UseGadget.cs");
        var scope = await LoadScopeAsync(engine, "App/Report.cs", "App/UseGadget.cs");

        var result = await BatchAsync(
            scope,
            engine,
            new RefactorCommand.Move([engine.Repo.PathOf("App/Report.cs")], engine.Repo.PathOf("App/Taken.cs"), UpdateNamespace: true),
            new RefactorCommand.FixUsings([engine.Repo.PathOf("App/UseGadget.cs")]));

        Assert.Empty(result.Moves);
        Assert.Equal(2, result.Conflicts.Count);
        Assert.Contains(result.Conflicts, c => c.Kind == RefactorConflictKind.DestinationExists);
        var ambiguous = Assert.Single(result.Conflicts, c => c.Kind == RefactorConflictKind.AmbiguousUsing);
        Assert.Contains("AmbA", ambiguous.Message, StringComparison.Ordinal);
        Assert.Contains("AmbB", ambiguous.Message, StringComparison.Ordinal);
        var after = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("App/UseGadget.cs"), cancellationToken);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Batch_with_a_nested_batch_runs_inner_steps_in_order()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scope = await LoadScopeAsync(engine, "Lib/Calc.cs");

        var result = await BatchAsync(
            scope,
            engine,
            new RefactorCommand.Batch([
                new RefactorCommand.Rename(new NavigationTarget.BySymbol("Lib.Calc.Mul"), "Multiply", KeepFileName: true, RenameOverloads: false, RenameInComments: false),
            ]),
            new RefactorCommand.FixUsings([engine.Repo.PathOf("Lib/Calc.cs")]));

        Assert.Empty(result.Conflicts);
        var calc = await DocumentTextAsync(result.Solution, engine.Repo.PathOf("Lib/Calc.cs"), cancellationToken);
        Assert.Contains("Multiply(int a, int b)", calc, StringComparison.Ordinal);
    }

    private static async Task<RefactorScope> LoadScopeAsync(InProcessEngine engine, params string[] relatives)
    {
        var generation = engine.Workspace.PinGeneration();
        return await RefactorScopeLoader.LoadAsync(
            engine.Workspace,
            generation,
            [.. relatives.Select(engine.Repo.PathOf)],
            TestContext.Current.CancellationToken);
    }

    private static Task<TransformStepResult> BatchAsync(RefactorScope scope, InProcessEngine engine, params RefactorCommand[] operations) =>
        BatchTransform.ApplyAsync(
            scope.SourceSolution,
            engine.Repo.Root,
            scope.Generation.Graph,
            scope.ScopeProjectIds,
            new RefactorCommand.Batch(operations),
            TestContext.Current.CancellationToken);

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
