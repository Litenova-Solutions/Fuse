using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Fuse.Client;
using Fuse.Ide.Navigation;
using Fuse.Ide.Support;
using Fuse.Lsp;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Ide;

public class WorkspaceSymbolCatalogTests
{
    [Fact]
    public void CamelHumps_and_ranking_match_rider_search_everywhere_queries()
    {
        Assert.True(WorkspaceSymbolCatalog.TryScore("IVatRatesRulebook", "IVRR", isType: true, out var camelRank));
        Assert.True(WorkspaceSymbolCatalog.TryScore("VatRateRow", "VatRow", isType: true, out var humpPrefixRank));
        Assert.True(WorkspaceSymbolCatalog.TryScore("Country", "Country", isType: true, out var exactRank));
        Assert.True(WorkspaceSymbolCatalog.TryScore("CountryService", "Country", isType: true, out var prefixRank));
        Assert.True(WorkspaceSymbolCatalog.TryScore("GetCountry", "Country", isType: false, out var subRank));

        Assert.True(exactRank < prefixRank);
        Assert.True(prefixRank < camelRank);
        Assert.True(camelRank < subRank);
        Assert.True(humpPrefixRank < subRank);
        Assert.False(WorkspaceSymbolCatalog.TryScore("Country", "XYZ", isType: true, out _));
    }

    [Fact]
    public async Task WorkspaceSymbolCatalog_persists_zstd_cache_and_reloads_on_fresh_instance()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await InProcessEngine.StartAsync();
        var generation = engine.Workspace.PinGeneration();

        var first = new WorkspaceSymbolCatalog(new LspRangeMapper(), new IdeSymbolKindMapper());
        var firstHits = await first.SearchAsync(engine.Repo.Root, generation, assetIndex: null, "Calc", ct);
        Assert.Contains(firstHits, h => h.Name == "Calc");

        var cachePath = Path.Combine(engine.Repo.Root.SharedStateDirectory, "ide-symbol-catalog", "symbols.v1.zst");
        Assert.True(File.Exists(cachePath));
        Assert.True(new FileInfo(cachePath).Length > 0);

        // Fresh catalog instance reloads directly from symbols.v1.zst and serves the exact same symbol.
        var second = new WorkspaceSymbolCatalog(new LspRangeMapper(), new IdeSymbolKindMapper());
        var secondHits = await second.SearchAsync(engine.Repo.Root, generation, assetIndex: null, "Calc", ct);
        Assert.Contains(secondHits, h => h.Name == "Calc");
    }

    [Fact]
    public async Task Lsp_server_emits_work_done_progress_begin_and_end_when_client_supports_progress()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fuse-progress-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
        try
        {
            var root = RepoRoot.Find(tempDir)!;
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            using var server = new LspStdioServer(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream(),
                new StubStatusTransport(),
                root,
                clientId: "progress-test");

            var ct = TestContext.Current.CancellationToken;
            var serverTask = Task.Run(() => server.RunAsync(ct), ct);

            await using var writer = clientToServer.Writer.AsStream();
            await using var reader = serverToClient.Reader.AsStream();

            await SendAsync(writer, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    rootUri = new Uri(root.Path).AbsoluteUri,
                    capabilities = new { window = new { workDoneProgress = true } },
                },
            }, ct);
            await SendAsync(writer, new { jsonrpc = "2.0", method = "initialized", @params = new { } }, ct);

            var sawCreate = false;
            var sawBegin = false;
            var sawEnd = false;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!(sawCreate && sawBegin && sawEnd) && DateTime.UtcNow < deadline)
            {
                using var doc = await ReadFrameAsync(reader, ct);
                var elem = doc.RootElement;
                if (!elem.TryGetProperty("method", out var m))
                    continue;
                var method = m.GetString();
                if (method == "window/workDoneProgress/create")
                    sawCreate = true;
                else if (method == "$/progress")
                {
                    var kind = elem.GetProperty("params").GetProperty("value").GetProperty("kind").GetString();
                    if (kind == "begin")
                        sawBegin = true;
                    if (kind == "end")
                        sawEnd = true;
                }
            }

            Assert.True(sawCreate, "Expected window/workDoneProgress/create request.");
            Assert.True(sawBegin, "Expected $/progress begin notification.");
            Assert.True(sawEnd, "Expected $/progress end notification.");

            await SendAsync(writer, new { jsonrpc = "2.0", id = 2, method = "shutdown", @params = new { } }, ct);
            await SendAsync(writer, new { jsonrpc = "2.0", method = "exit", @params = new { } }, ct);
            Assert.Equal(0, await serverTask);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task SendAsync(Stream stream, object payload, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        var header = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Content-Length: {bytes.Length}\r\n\r\n"));
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<JsonDocument> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var len = -1;
        var lineBytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one, ct);
            Assert.True(n > 0);
            if (one[0] == '\n')
            {
                var count = lineBytes.Count;
                if (count > 0 && lineBytes[count - 1] == '\r')
                    count--;
                if (count == 0 && len >= 0)
                    break;
                var line = Encoding.ASCII.GetString(lineBytes.ToArray(), 0, count);
                lineBytes.Clear();
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    len = int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
            }
            else
            {
                lineBytes.Add(one[0]);
            }
        }

        var body = new byte[len];
        var offset = 0;
        while (offset < len)
        {
            var n = await stream.ReadAsync(body.AsMemory(offset, len - offset), ct);
            Assert.True(n > 0);
            offset += n;
        }

        return JsonDocument.Parse(body);
    }

    private sealed class StubStatusTransport : IEngineTransport
    {
        public Task<EngineResponse> SendAsync(
            RepoRoot root,
            EngineRequest request,
            TimeSpan timeout,
            Action<EngineResponse.Busy>? onBusy,
            CancellationToken cancellationToken)
        {
            EngineResponse response = request is EngineRequest.Status
                ? new EngineResponse.StatusAnswered(new EngineStatus(1, 0, 0, "abc", "000000000000")
                {
                    ProjectsEvaluated = 84,
                    ProjectsLoaded = 21,
                })
                : new EngineResponse.Acknowledged();
            return Task.FromResult(response);
        }
    }
}
