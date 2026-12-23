using System.Diagnostics;
using Fuse.Engine.Routing;
using Fuse.Operations;
using Fuse.Operations.Navigation;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Indexing.Assets;
namespace Fuse.Tests.Navigation;

/// <summary>
///     Covers <see cref="WorkspaceAssetIndex"/>, all four non-C# asset scanners (TypeScript/Svelte, YAML specs,
///     Markdown docs, SQL migrations), <c>fuse find --all/--docs/--specs/--sql/--frontend</c>, incremental updates,
///     <c>.gitignore</c>/<c>.fuseignore</c> compliance, idle release, and cross-asset <c>fuse impact</c>.
/// </summary>
public class WorkspaceAssetIndexTests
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

    private static async Task<RouterFixture> StartPolyglotRepoAsync()
    {
        var repo = FixtureRepo.CreateStandard();
        repo.Write(".fuseignore", "ignored-specs/\n");
        repo.Write("Lib/OrderLedger.cs", """
            namespace Lib;

            public sealed class OrderLedger
            {
                public decimal Balance { get; set; }
            }
            """);
        repo.Write("specs/orders.yaml", """
            id: UC-ORDER-001
            type: UseCase
            useCase: PlaceOrder
            implements: Lib.OrderLedger
            proves: billing.order_ledger
            """);
        repo.Write("docs/adr-orders.md", """
            # OrderLedger Architecture

            ## Reconciliation Flow

            Uses `OrderLedger` backed by `billing.order_ledger`. See [OrderLedger](../Lib/OrderLedger.cs).
            """);
        repo.Write("db/001_init.sql", """
            CREATE TABLE billing.order_ledger (
                id UUID PRIMARY KEY,
                amount NUMERIC NOT NULL
            );

            CREATE INDEX idx_order_ledger_amount ON billing.order_ledger (amount);
            """);
        repo.Write("web/src/OrderLedgerView.svelte", """
            <script lang="ts">
              import type { OrderLedger } from "./types";
              let { ledger }: { ledger: OrderLedger } = $props();
            </script>
            <p>{ledger.balance}</p>
            """);
        repo.Write("web/src/types.ts", """
            export interface OrderLedger {
              balance: number;
            }
            """);
        repo.Write("ignored-specs/secret.yaml", """
            id: UC-IGNORED-999
            implements: OrderLedger
            """);
        repo.Write("node_modules/pkg/index.ts", """
            export interface OrderLedger {
              ignored: boolean;
            }
            """);

        var log = new EngineLog(repo.Root.StateDirectory);
        var router = new RequestRouter(repo.Root, log);
        await router.InitializeAsync(TestContext.Current.CancellationToken);
        return new RouterFixture(repo, router);
    }

    [Fact]
    public void FindArguments_parse_asset_scope_flags_and_reject_unknown_kinds()
    {
        var all = Assert.IsType<ParseResult<FindArguments>.Parsed>(FindArguments.Parse(["OrderLedger", "--all"]));
        Assert.True(all.Value.IncludeAll);
        Assert.Null(all.Value.AssetKinds);

        var filtered = Assert.IsType<ParseResult<FindArguments>.Parsed>(FindArguments.Parse(["OrderLedger", "--docs", "--specs", "--sql", "--frontend"]));
        Assert.False(filtered.Value.IncludeAll);
        Assert.NotNull(filtered.Value.AssetKinds);
        Assert.Contains("markdown", filtered.Value.AssetKinds);
        Assert.Contains("yaml", filtered.Value.AssetKinds);
        Assert.Contains("sql", filtered.Value.AssetKinds);
        Assert.Contains("frontend", filtered.Value.AssetKinds);

        Assert.IsType<ParseResult<FindArguments>.Refused>(FindArguments.Parse(["OrderLedger", "--assets", "unknown"]));
    }

    [Fact]
    public async Task Find_all_returns_grouped_matches_across_csharp_and_all_asset_scanners_and_honors_ignores()
    {
        using var fixture = await StartPolyglotRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var response = await fixture.Router.HandleAsync(
            new EngineRequest.Find(new FindRequest("OrderLedger", IncludeAll: true, Max: 100)),
            ct);
        var report = Assert.IsType<EngineResponse.FindAnswered>(response).Report;

        var categories = report.Matches.Select(m => m.Category).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("csharp", categories);
        Assert.Contains("ts/svelte", categories);
        Assert.Contains("yaml", categories);
        Assert.Contains("markdown", categories);
        Assert.DoesNotContain(report.Matches, m => m.Path.StartsWith("ignored-specs/", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Matches, m => m.Path.StartsWith("node_modules/", StringComparison.Ordinal));

        var rendered = FindRenderer.Render(report, json: false);
        Assert.Contains("\ncsharp:", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("\nyaml:", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("\nmarkdown:", rendered.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Find_with_asset_filters_narrows_to_requested_kind_and_updates_incrementally()
    {
        using var fixture = await StartPolyglotRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var sqlResp = await fixture.Router.HandleAsync(
            new EngineRequest.Find(new FindRequest("order_ledger", AssetKinds: ["sql"])),
            ct);
        var sqlReport = Assert.IsType<EngineResponse.FindAnswered>(sqlResp).Report;
        Assert.NotEmpty(sqlReport.Matches);
        Assert.All(sqlReport.Matches, m => Assert.Equal("sql", m.Category));
        Assert.Contains(sqlReport.Matches, m => m.Symbol == "billing.order_ledger" && m.Kind == "sql-table");

        // Incremental update: add a brand-new SQL view and verify next query picks it up immediately.
        fixture.Repo.Write("db/002_views.sql", """
            CREATE VIEW billing.active_orders_view AS
            SELECT * FROM billing.order_ledger;
            """);

        var sw = Stopwatch.StartNew();
        var viewResp = await fixture.Router.HandleAsync(
            new EngineRequest.Find(new FindRequest("active_orders_view", AssetKinds: ["sql"])),
            ct);
        sw.Stop();
        var viewReport = Assert.IsType<EngineResponse.FindAnswered>(viewResp).Report;
        Assert.Contains(viewReport.Matches, m => m.Symbol == "billing.active_orders_view" && m.Kind == "sql-view");
        Assert.True(sw.ElapsedMilliseconds < 2000, $"incremental refresh took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Impact_includes_cross_asset_text_refs_for_csharp_types_and_sql_tables()
    {
        using var fixture = await StartPolyglotRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var response = await fixture.Router.HandleAsync(
            new EngineRequest.Impact(["Lib/OrderLedger.cs"]),
            ct);
        var report = Assert.IsType<EngineResponse.ImpactAnswered>(response).Report;

        Assert.NotNull(report.AssetReferences);
        Assert.All(report.AssetReferences, r => Assert.Equal("text-ref", r.ReferenceKind));
        Assert.Contains(report.AssetReferences, r => r.Path == "specs/orders.yaml" && r.MatchedSymbol == "OrderLedger");
        Assert.Contains(report.AssetReferences, r => r.Path == "docs/adr-orders.md" && r.MatchedSymbol == "OrderLedger");
        Assert.Contains(report.AssetReferences, r => r.Path == "web/src/types.ts" && r.MatchedSymbol == "OrderLedger");
        Assert.DoesNotContain(report.AssetReferences, r => r.Path.StartsWith("ignored-specs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkspaceAssetIndex_releases_idle_memory_and_reloads_from_disk()
    {
        using var fixture = await StartPolyglotRepoAsync();
        var ct = TestContext.Current.CancellationToken;

        var first = await fixture.Router.HandleAsync(
            new EngineRequest.Find(new FindRequest("UC-ORDER-001", AssetKinds: ["yaml"])),
            ct);
        Assert.NotEmpty(Assert.IsType<EngineResponse.FindAnswered>(first).Report.Matches);

        var dropped = WorkspaceAssetIndex.ReleaseIdleAll();
        Assert.True(dropped > 0);

        var second = await fixture.Router.HandleAsync(
            new EngineRequest.Find(new FindRequest("UC-ORDER-001", AssetKinds: ["yaml"])),
            ct);
        Assert.NotEmpty(Assert.IsType<EngineResponse.FindAnswered>(second).Report.Matches);
    }
}
