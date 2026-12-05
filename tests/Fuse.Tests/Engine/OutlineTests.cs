using Fuse.Failures;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
/// The outline over a loaded repository resolves files, directories, and projects through the graph and reads
/// member surfaces with line numbers, and refuses unknown projects and unmatched patterns.
/// </summary>
public class OutlineTests
{
    [Fact]
    public async Task Outline_of_a_project_file_lists_its_namespace_types_and_members()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var lib = engine.Workspace.Graph.Find(engine.Repo.PathOf("Lib/Lib.csproj"))!;
        var generation = await engine.Workspace.EnsureLoadedAndPinAsync([lib], TestContext.Current.CancellationToken);

        var result = await SyntaxOutliner.OutlineAsync(generation, engine.Repo.Root, new OutlineScope(["Lib/Calc.cs"], null, OutlineMode.Skeleton), TestContext.Current.CancellationToken);

        Assert.Equal(OutlineMode.Skeleton, result.Mode);
        var file = Assert.Single(result.Files);
        Assert.Equal("Lib/Calc.cs", file.Path.Relative);
        Assert.Equal("Lib", file.Namespace);
        var calc = Assert.Single(file.Declarations);
        Assert.Equal("class", calc.Kind);
        Assert.Equal("public class Calc", calc.Signature);
        Assert.Equal(LineOf(engine.Repo, "Lib/Calc.cs", "public class Calc"), calc.Line);
        var signatures = calc.Members.Select(m => m.Signature).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("public int Add(int a, int b)", signatures);
        Assert.Contains("public int Mul(int a, int b)", signatures);
        var add = Assert.Single(calc.Members, m => m.Signature == "public int Add(int a, int b)");
        Assert.Equal("method", add.Kind);
        Assert.Equal(LineOf(engine.Repo, "Lib/Calc.cs", "public int Add"), add.Line);
        Assert.Equal(1, result.FileCount);
        Assert.Equal(1, result.TypeCount);
    }

    [Fact]
    public async Task Outline_of_a_directory_lists_every_csharp_file_sorted()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();

        var result = await SyntaxOutliner.OutlineAsync(generation, engine.Repo.Root, new OutlineScope(["Lib"], null, OutlineMode.Skeleton), TestContext.Current.CancellationToken);

        Assert.Equal(["Lib/Calc.cs", "Lib/Formatter.cs", "Lib/Greeting.cs"], result.Files.Select(f => f.Path.Relative).ToList());
        Assert.All(result.Files, f => Assert.Equal("Lib", f.Namespace));
    }

    [Fact]
    public async Task Outline_of_a_project_covers_its_sources()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();

        var result = await SyntaxOutliner.OutlineAsync(generation, engine.Repo.Root, new OutlineScope([], "Lib", OutlineMode.Skeleton), TestContext.Current.CancellationToken);

        var relatives = result.Files.Select(f => f.Path.Relative).ToList();
        Assert.Contains("Lib/Calc.cs", relatives);
        Assert.Contains("Lib/Formatter.cs", relatives);
        Assert.Contains("Lib/Greeting.cs", relatives);
        Assert.Equal(relatives.OrderBy(p => p, StringComparer.Ordinal).ToList(), relatives);
    }

    [Fact]
    public async Task Outline_of_a_project_by_path_covers_its_sources()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();

        var result = await SyntaxOutliner.OutlineAsync(generation, engine.Repo.Root, new OutlineScope([], "Lib/Lib.csproj", OutlineMode.Skeleton), TestContext.Current.CancellationToken);

        var relatives = result.Files.Select(f => f.Path.Relative).ToList();
        Assert.Contains("Lib/Calc.cs", relatives);
        Assert.Contains("Lib/Formatter.cs", relatives);
        Assert.Contains("Lib/Greeting.cs", relatives);
    }

    [Fact]
    public async Task Outline_refuses_an_unknown_project()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();

        var error = await Assert.ThrowsAsync<FuseException>(() => SyntaxOutliner.OutlineAsync(generation, engine.Repo.Root, new OutlineScope([], "Missing", OutlineMode.Skeleton), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.InvalidPath, error.Code);
        Assert.Contains("Missing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Outline_refuses_an_empty_scope_and_an_unmatched_pattern()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();

        var empty = await Assert.ThrowsAsync<FuseException>(() => SyntaxOutliner.OutlineAsync(generation, engine.Repo.Root, new OutlineScope([], null, OutlineMode.Skeleton), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.InvalidPath, empty.Code);

        var unmatched = await Assert.ThrowsAsync<FuseException>(() => SyntaxOutliner.OutlineAsync(generation, engine.Repo.Root, new OutlineScope(["Missing/**/*.cs"], null, OutlineMode.Skeleton), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.InvalidPath, unmatched.Code);
        Assert.Contains("Missing/**/*.cs", unmatched.Message, StringComparison.Ordinal);
    }

    /// <summary>The 1-based line number of the first line holding <paramref name="fragment"/> in <paramref name="relative"/>.</summary>
    private static int LineOf(FixtureRepo repo, string relative, string fragment)
    {
        var lines = repo.Read(relative).Split('\n');
        return Array.FindIndex(lines, l => l.Contains(fragment, StringComparison.Ordinal)) + 1;
    }
}
