using Fuse.Engine.Routing;
using Fuse.Failures;
using Fuse.Operations;
using Fuse.Operations.Navigation;
using Fuse.Operations.Navigation.SymbolPaths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Indexing;
namespace Fuse.Tests.Navigation;

/// <summary>
///     Covers <c>fuse path</c>, <c>fuse refs --callers --depth</c>, <c>fuse impact --symbol</c>, and
///     <see cref="SymbolEdgeIndex"/> persistence, cycle handling, and idle memory release.
/// </summary>
public class SymbolPathAndEdgeIndexTests
{
    private sealed class RouterFixture(FixtureRepo repo, RequestRouter router) : IDisposable
    {
        public FixtureRepo Repo { get; } = repo;

        public RequestRouter Router { get; } = router;

        public void Dispose()
        {
            Router.Dispose();
            Repo.Dispose();
        }
    }

    private static async Task<RouterFixture> StartGraphRepoAsync()
    {
        var repo = FixtureRepo.CreateStandard();
        repo.Write("Lib/IPort.cs", """
            namespace Lib;

            public interface IPort
            {
                int Execute(int value);
            }

            public static class TargetSink
            {
                public static int Commit(int value) => value + 1;
            }
            """);
        repo.Write("App/SqlAdapter.cs", """
            using Lib;

            namespace App;

            public sealed class SqlAdapter : IPort
            {
                public int Execute(int value) => TargetSink.Commit(value);
            }
            """);
        repo.Write("App/Coordinator.cs", """
            using Lib;

            namespace App;

            public sealed class Coordinator
            {
                private readonly IPort _port;

                public Coordinator(IPort port)
                {
                    _port = port;
                }

                public int Handle(int value) => _port.Execute(value);

                public int Entry(int value) => Handle(value);

                public int RecurseA(int n) => n <= 0 ? 0 : RecurseB(n - 1);

                public int RecurseB(int n) => n <= 0 ? 0 : RecurseA(n - 1);
            }
            """);
        var log = new EngineLog(repo.Root.StateDirectory);
        var router = new RequestRouter(repo.Root, log);
        await router.InitializeAsync(TestContext.Current.CancellationToken);
        return new RouterFixture(repo, router);
    }

    [Fact]
    public void PathArguments_parse_defaults_and_options()
    {
        var parsed = Assert.IsType<ParseResult<PathArguments>.Parsed>(
            PathArguments.Parse(["App.Coordinator.Entry", "Lib.TargetSink.Commit", "--max-depth", "8", "--max-paths=3", "--kinds", "call,implementation", "--json"]));

        Assert.Equal("App.Coordinator.Entry", parsed.Value.FromSymbol);
        Assert.Equal("Lib.TargetSink.Commit", parsed.Value.ToSymbol);
        Assert.Equal(8, parsed.Value.MaxDepth);
        Assert.Equal(3, parsed.Value.MaxPaths);
        Assert.NotNull(parsed.Value.Kinds);
        Assert.Equal(["call", "implementation"], parsed.Value.Kinds);
        Assert.True(parsed.Value.Json);
    }

    [Fact]
    public void PathArguments_refuse_out_of_range_depth_and_unknown_kind()
    {
        Assert.IsType<ParseResult<PathArguments>.Refused>(PathArguments.Parse(["A", "B", "--max-depth", "17"]));
        Assert.IsType<ParseResult<PathArguments>.Refused>(PathArguments.Parse(["A", "B", "--max-paths", "26"]));
        Assert.IsType<ParseResult<PathArguments>.Refused>(PathArguments.Parse(["A", "B", "--kinds", "bogus"]));
        Assert.IsType<ParseResult<PathArguments>.Refused>(PathArguments.Parse(["OnlyOne"]));
    }

    [Fact]
    public void RefsArguments_parse_callers_with_depth_and_refuse_depth_without_callers()
    {
        var ok = Assert.IsType<ParseResult<RefsArguments>.Parsed>(
            RefsArguments.Parse(["--symbol", "Lib.TargetSink.Commit", "--callers", "--depth", "4"]));
        Assert.True(ok.Value.Callers);
        Assert.Equal(4, ok.Value.Depth);

        Assert.IsType<ParseResult<RefsArguments>.Refused>(
            RefsArguments.Parse(["--symbol", "Lib.TargetSink.Commit", "--depth", "4"]));
        Assert.IsType<ParseResult<RefsArguments>.Refused>(
            RefsArguments.Parse(["--symbol", "Lib.TargetSink.Commit", "--callers", "--depth", "9"]));
    }

    [Fact]
    public async Task SymbolPath_traverses_interface_to_implementation_and_handles_cycles()
    {
        using var engine = await StartGraphRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var response = await engine.Router.HandleAsync(
            new EngineRequest.SymbolPath(new SymbolPathRequest("App.Coordinator.Entry", "Lib.TargetSink.Commit", MaxDepth: 6, MaxPaths: 5)),
            ct);

        var answered = Assert.IsType<EngineResponse.SymbolPathAnswered>(response);
        Assert.NotEmpty(answered.Report.Paths);
        var shortest = answered.Report.Paths[0];
        Assert.True(shortest.AllSemantic);
        Assert.Equal(4, shortest.HopCount);
        Assert.Contains(shortest.Steps, s => s.EdgeKind == "implementation" && s.ToSymbol.Contains("SqlAdapter.Execute", StringComparison.Ordinal));
        Assert.Equal("Lib.TargetSink.Commit", shortest.Steps[^1].ToSymbol);

        // Recursive cycle must terminate safely with no path to an unrelated symbol.
        var cyclic = await engine.Router.HandleAsync(
            new EngineRequest.SymbolPath(new SymbolPathRequest("App.Coordinator.RecurseA", "Lib.TargetSink.Commit", MaxDepth: 8, MaxPaths: 5)),
            ct);
        var cyclicAnswered = Assert.IsType<EngineResponse.SymbolPathAnswered>(cyclic);
        Assert.Empty(cyclicAnswered.Report.Paths);
    }

    [Fact]
    public async Task Refs_callers_with_depth_returns_transitive_callers_across_interfaces()
    {
        using var engine = await StartGraphRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var response = await engine.Router.HandleAsync(
            new EngineRequest.SymbolRefs(new SymbolRefsRequest(
                new SymbolTargetSpec.BySymbol("Lib.TargetSink.Commit"),
                IncludeImplementations: false,
                MaxReferences: 50,
                Depth: 4,
                CallersOnly: true)),
            ct);

        var answered = Assert.IsType<EngineResponse.SymbolRefsAnswered>(response);
        Assert.Contains(answered.Report.References, r => r.Depth == 1 && r.CallerSymbol is not null && r.CallerSymbol.Contains("SqlAdapter.Execute", StringComparison.Ordinal));
        Assert.Contains(answered.Report.References, r => r.Depth == 2 && r.CallerSymbol is not null && r.CallerSymbol.Contains("Coordinator.Handle", StringComparison.Ordinal));
        Assert.Contains(answered.Report.References, r => r.Depth == 3 && r.CallerSymbol is not null && r.CallerSymbol.Contains("Coordinator.Entry", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Impact_with_symbol_returns_transitive_symbols_and_files()
    {
        using var engine = await StartGraphRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var response = await engine.Router.HandleAsync(
            new EngineRequest.Impact([], Symbol: "Lib.TargetSink.Commit"),
            ct);

        var answered = Assert.IsType<EngineResponse.ImpactAnswered>(response);
        Assert.Equal("Lib.TargetSink.Commit", answered.Report.Symbol);
        Assert.NotNull(answered.Report.AffectedSymbols);
        Assert.Contains(answered.Report.AffectedSymbols, s => s.Contains("SqlAdapter.Execute", StringComparison.Ordinal));
        Assert.Contains(answered.Report.AffectedSymbols, s => s.Contains("Coordinator.Entry", StringComparison.Ordinal));
        Assert.Contains(answered.Report.AffectedFiles, f => f.EndsWith("App/Coordinator.cs", StringComparison.Ordinal));
        Assert.Contains("App", answered.Report.AffectedProjects);
    }

    [Fact]
    public async Task SymbolEdgeIndex_releases_memory_on_idle_and_reloads_from_disk()
    {
        using var engine = await StartGraphRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var first = await engine.Router.HandleAsync(
            new EngineRequest.SymbolPath(new SymbolPathRequest("App.Coordinator.Entry", "Lib.TargetSink.Commit")),
            ct);
        Assert.NotEmpty(Assert.IsType<EngineResponse.SymbolPathAnswered>(first).Report.Paths);

        var dropped = SymbolEdgeIndex.ReleaseIdleAll();
        Assert.True(dropped > 0);

        var second = await engine.Router.HandleAsync(
            new EngineRequest.SymbolPath(new SymbolPathRequest("App.Coordinator.Entry", "Lib.TargetSink.Commit")),
            ct);
        Assert.NotEmpty(Assert.IsType<EngineResponse.SymbolPathAnswered>(second).Report.Paths);
    }

    [Fact]
    public async Task SymbolPath_returns_SymbolNotFound_when_symbol_does_not_exist()
    {
        using var engine = await StartGraphRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var response = await engine.Router.HandleAsync(
            new EngineRequest.SymbolPath(new SymbolPathRequest("DoesNotExist.Foo", "Lib.TargetSink.Commit")),
            ct);
        var unanswered = Assert.IsType<EngineResponse.Unanswered>(response);
        Assert.Equal(ErrorCode.SymbolNotFound, unanswered.Code);
    }
}
