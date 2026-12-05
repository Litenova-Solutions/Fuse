using Fuse.Failures;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     Covers semantic symbol lookup for <c>fuse refs</c>: resolving types, members, locations, and files,
///     refusing unknown, invalid, and ambiguous targets, listing implementations, capping references, and
///     finding references added by working-tree edits.
/// </summary>
public class SymbolRefsTests
{
    [Fact]
    public async Task By_symbol_type_resolves_definitions_and_references()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var target = new NavigationTarget.BySymbol("Lib.Calc");

        var result = await SymbolInspector.InspectAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            engine.Repo.Root,
            target,
            includeImplementations: false,
            maxReferences: 100,
            TestContext.Current.CancellationToken);

        Assert.Equal("class", result.SymbolKind);
        Assert.Contains(result.Definitions, d => d.Path.Relative == "Lib/Calc.cs" && d.Kind == "definition");
        Assert.Equal("Lib", result.OwningProject);
        Assert.Null(result.DocSummary);
        Assert.Empty(result.Implementations);
        Assert.True(result.TotalReferenceCount > 0, "Calc is built by App/Program.cs and the Calc tests.");
        Assert.Equal(result.TotalReferenceCount, result.References.Count);
        Assert.Contains(result.References, r => r.Path.Relative == "App/Program.cs");
    }

    [Fact]
    public async Task Member_location_and_file_resolve_the_same_symbol()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var root = engine.Repo.Root;
        var generation = engine.Workspace.PinGeneration();

        var member = await SymbolInspector.InspectAsync(
            engine.Workspace, generation, root, new NavigationTarget.BySymbol("Lib.Calc.Add"),
            includeImplementations: false, maxReferences: 100, TestContext.Current.CancellationToken);

        Assert.Equal("method", member.SymbolKind);
        var definition = Assert.Single(member.Definitions, d => d.Path.Relative == "Lib/Calc.cs");

        var located = await SymbolInspector.InspectAsync(
            engine.Workspace, generation, root,
            new NavigationTarget.AtLocation(definition.Path, definition.Line, definition.Column),
            includeImplementations: false, maxReferences: 100, TestContext.Current.CancellationToken);

        Assert.Equal(member.DisplayName, located.DisplayName);

        var filed = await SymbolInspector.InspectAsync(
            engine.Workspace, generation, root, new NavigationTarget.ByFile(root.PathOf("Lib/Calc.cs")),
            includeImplementations: false, maxReferences: 100, TestContext.Current.CancellationToken);

        Assert.Equal("class", filed.SymbolKind);
        Assert.Contains("Calc", filed.DisplayName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_invalid_and_ambiguous_targets_are_refused()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var root = engine.Repo.Root;
        var cancellationToken = TestContext.Current.CancellationToken;

        var unknown = await Assert.ThrowsAsync<FuseException>(() => SymbolInspector.InspectAsync(
            engine.Workspace, engine.Workspace.PinGeneration(), root, new NavigationTarget.BySymbol("Nope.Missing"),
            includeImplementations: false, maxReferences: 100, cancellationToken));
        Assert.Contains("Nope.Missing", unknown.Message, StringComparison.Ordinal);

        var invalid = await Assert.ThrowsAsync<FuseException>(() => SymbolInspector.InspectAsync(
            engine.Workspace, engine.Workspace.PinGeneration(), root,
            new NavigationTarget.AtLocation(root.PathOf("Lib/Calc.cs"), 1, 1),
            includeImplementations: false, maxReferences: 100, cancellationToken));
        Assert.Contains("Lib/Calc.cs:1:1", invalid.Message, StringComparison.Ordinal);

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

        var ambiguous = await Assert.ThrowsAsync<FuseException>(() => SymbolInspector.InspectAsync(
            engine.Workspace, engine.Workspace.PinGeneration(), root, new NavigationTarget.BySymbol("Lib.Calc.Add"),
            includeImplementations: false, maxReferences: 100, cancellationToken));
        Assert.Contains("--at", ambiguous.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Implementations_list_greeter_and_follow_the_flag_with_capped_references()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var root = engine.Repo.Root;
        var cancellationToken = TestContext.Current.CancellationToken;

        var with = await SymbolInspector.InspectAsync(
            engine.Workspace, engine.Workspace.PinGeneration(), root, new NavigationTarget.BySymbol("Lib.IGreeter"),
            includeImplementations: true, maxReferences: 100, cancellationToken);

        Assert.Equal("interface", with.SymbolKind);
        Assert.Contains(with.Implementations, i => i.Path.Relative == "Lib/Greeting.cs");

        var without = await SymbolInspector.InspectAsync(
            engine.Workspace, engine.Workspace.PinGeneration(), root, new NavigationTarget.BySymbol("Lib.IGreeter"),
            includeImplementations: false, maxReferences: 100, cancellationToken);

        Assert.Empty(without.Implementations);

        var capped = await SymbolInspector.InspectAsync(
            engine.Workspace, engine.Workspace.PinGeneration(), root, new NavigationTarget.BySymbol("Lib.Calc"),
            includeImplementations: false, maxReferences: 1, cancellationToken);

        Assert.True(capped.TotalReferenceCount > 1, "Calc is referenced from more than one line.");
        Assert.Single(capped.References);
    }

    [Fact]
    public async Task Edited_tree_reference_is_found()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var root = engine.Repo.Root;
        var cancellationToken = TestContext.Current.CancellationToken;

        engine.Repo.Write(
            "App/Extra.cs",
            """
            namespace App;

            public static class Extra
            {
                public static int Twice(Lib.Calc calc, int value) => calc.Add(value, value);
            }
            """);
        await engine.SyncAsync("App/Extra.cs");

        var result = await SymbolInspector.InspectAsync(
            engine.Workspace, engine.Workspace.PinGeneration(), root, new NavigationTarget.BySymbol("Lib.Calc.Add"),
            includeImplementations: false, maxReferences: 100, cancellationToken);

        Assert.Contains(result.References, r => r.Path.Relative == "App/Extra.cs" && r.Kind == "call");
    }
}
