using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Fuse.Client;
using Fuse.Lsp;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Ide;

/// <summary>
///     Full Content-Length framed JSON-RPC 2.0 / LSP 3.17 end-to-end integration test exercising
///     <see cref="LspStdioServer"/> over real streams backed by <see cref="InProcessRequestRouter"/> and a real git repo.
/// </summary>
public class LspServerIntegrationTests
{
    [Fact]
    public async Task Full_lsp_317_review_first_session_exercises_all_capabilities_without_mutating_disk()
    {
        using var repo = FixtureRepo.CreateStandard();
        const string ideCode = """
            using System;
            using System.Collections.Generic;
            namespace Lib;

            /// <summary>Greets users across countries.</summary>
            public interface ICountryGreeter
            {
                /// <summary>Builds a greeting for the given date.</summary>
                string Greet(DateOnly onDate, bool uppercase);
            }

            public sealed class CountryGreeter : ICountryGreeter
            {
                public DateOnly LaunchDate { get; } = new DateOnly(2026, 1, 1);

                public string Greet(DateOnly onDate, bool uppercase)
                {
                    var text = FormatGreeting(onDate, uppercase);
                    return text;
                }

                private static string FormatGreeting(DateOnly date, bool uppercase)
                {
                    var raw = date.ToString("O");
                    return uppercase ? raw.ToUpperInvariant() : raw;
                }
            }

            public sealed class GreeterConsumer
            {
                private readonly ICountryGreeter _greeter;

                public GreeterConsumer(ICountryGreeter greeter)
                {
                    _greeter = greeter;
                }

                public string Run()
                {
                    var message = _greeter.Greet(new DateOnly(2026, 12, 28), true);
                    return message;
                }
            }
            """;

        repo.Write("Lib/CountryGreeter.cs", ideCode);
        repo.Commit("add CountryGreeter for IDE LSP integration test");

        await using var router = await InProcessRequestRouter.StartAsync(repo, InProcessRequestRouter.NeverShedding());
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var transport = new RouterEngineTransport(router);

        using var server = new LspStdioServer(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            transport,
            repo.Root,
            clientId: "test-lsp-client");

        var ct = TestContext.Current.CancellationToken;
        var serverTask = Task.Run(() => server.RunAsync(ct), ct);

        await using var clientOut = clientToServer.Writer.AsStream();
        await using var clientIn = serverToClient.Reader.AsStream();
        using var rpc = new LspTestClient(clientOut, clientIn);

        var rootUri = new Uri(repo.Root.Path).AbsoluteUri;
        var filePath = repo.Full("Lib/CountryGreeter.cs");
        var fileUri = new Uri(filePath).AbsoluteUri;

        // 1. initialize
        using var initResp = await rpc.RequestAsync("initialize", new { processId = 1, rootUri, capabilities = new { } }, ct);
        var caps = initResp.RootElement.GetProperty("result").GetProperty("capabilities");
        Assert.True(caps.GetProperty("definitionProvider").GetBoolean());
        Assert.True(caps.GetProperty("declarationProvider").GetBoolean());
        Assert.True(caps.GetProperty("typeDefinitionProvider").GetBoolean());
        Assert.True(caps.GetProperty("implementationProvider").GetBoolean());
        Assert.True(caps.GetProperty("referencesProvider").GetBoolean());
        Assert.True(caps.GetProperty("hoverProvider").GetBoolean());
        Assert.True(caps.GetProperty("documentSymbolProvider").GetBoolean());
        Assert.True(caps.GetProperty("workspaceSymbolProvider").GetBoolean());
        Assert.True(caps.GetProperty("inlayHintProvider").GetBoolean());
        Assert.True(caps.GetProperty("callHierarchyProvider").GetBoolean());
        Assert.True(caps.GetProperty("codeActionProvider").GetBoolean());
        Assert.True(caps.GetProperty("semanticTokensProvider").GetProperty("full").GetProperty("delta").GetBoolean());
        Assert.Equal(2, caps.GetProperty("textDocumentSync").GetProperty("change").GetInt32());

        await rpc.NotifyAsync("initialized", new { }, ct);

        // 2. didOpen -> publishDiagnostics
        await rpc.NotifyAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = fileUri, languageId = "csharp", version = 1, text = ideCode },
        }, ct);
        using var openDiag = await rpc.ReadNotificationAsync("textDocument/publishDiagnostics", ct);
        Assert.Equal(fileUri, openDiag.RootElement.GetProperty("params").GetProperty("uri").GetString());

        // 3. definition on project symbol: `_greeter.Greet(...)` -> jumps to ICountryGreeter.Greet (line 8)
        var (callLine, callChar) = FindPosition(ideCode, "Greet(new DateOnly");
        using var defResp = await rpc.RequestAsync("textDocument/definition", PosParams(fileUri, callLine, callChar), ct);
        var defArr = defResp.RootElement.GetProperty("result");
        Assert.True(defArr.GetArrayLength() >= 1);
        Assert.Equal(fileUri, defArr[0].GetProperty("uri").GetString());
        Assert.Equal(8, defArr[0].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());

        // 4. declaration aliases definition
        using var declResp = await rpc.RequestAsync("textDocument/declaration", PosParams(fileUri, callLine, callChar), ct);
        Assert.True(declResp.RootElement.GetProperty("result").GetArrayLength() >= 1);

        // 5. definition on external BCL DateOnly -> ILSpy metadata-as-source cached .cs file
        var (dateLine, dateChar) = FindPosition(ideCode, "DateOnly LaunchDate");
        using var bclDefResp = await rpc.RequestAsync("textDocument/definition", PosParams(fileUri, dateLine, dateChar), ct);
        var bclArr = bclDefResp.RootElement.GetProperty("result");
        Assert.True(bclArr.GetArrayLength() >= 1);
        var bclUri = bclArr[0].GetProperty("uri").GetString() ?? "";
        Assert.Contains("DateOnly", bclUri, StringComparison.Ordinal);
        Assert.EndsWith(".cs", bclUri, StringComparison.OrdinalIgnoreCase);

        // 6. typeDefinition on property `_greeter` -> jumps to ICountryGreeter
        var (fieldLine, fieldChar) = FindPosition(ideCode, "_greeter.Greet");
        using var typeDefResp = await rpc.RequestAsync("textDocument/typeDefinition", PosParams(fileUri, fieldLine, fieldChar), ct);
        var typeDefArr = typeDefResp.RootElement.GetProperty("result");
        Assert.True(typeDefArr.GetArrayLength() >= 1);
        Assert.Equal(5, typeDefArr[0].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());

        // 7. implementation on ICountryGreeter -> jumps to CountryGreeter
        var (ifaceLine, ifaceChar) = FindPosition(ideCode, "ICountryGreeter\n");
        using var implResp = await rpc.RequestAsync("textDocument/implementation", PosParams(fileUri, ifaceLine, ifaceChar), ct);
        var implArr = implResp.RootElement.GetProperty("result");
        Assert.True(implArr.GetArrayLength() >= 1);
        Assert.Contains(implArr.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == 11);

        // 8. references on ICountryGreeter
        using var refsResp = await rpc.RequestAsync("textDocument/references", new
        {
            textDocument = new { uri = fileUri },
            position = new { line = ifaceLine, character = ifaceChar },
            context = new { includeDeclaration = true },
        }, ct);
        Assert.True(refsResp.RootElement.GetProperty("result").GetArrayLength() >= 3);

        // 9. hover on ICountryGreeter (includes XML doc + project + reference count)
        using var hoverResp = await rpc.RequestAsync("textDocument/hover", PosParams(fileUri, ifaceLine, ifaceChar), ct);
        var hoverMarkdown = hoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString() ?? "";
        Assert.Contains("ICountryGreeter", hoverMarkdown, StringComparison.Ordinal);
        Assert.Contains("Greets users across countries.", hoverMarkdown, StringComparison.Ordinal);
        Assert.Contains("Project: `Lib`", hoverMarkdown, StringComparison.Ordinal);

        // 10. documentSymbol
        using var docSymResp = await rpc.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri = fileUri } }, ct);
        Assert.True(docSymResp.RootElement.GetProperty("result").GetArrayLength() >= 1);

        // 11. workspace/symbol
        using var wsSymResp = await rpc.RequestAsync("workspace/symbol", new { query = "CountryGreeter" }, ct);
        var wsSyms = wsSymResp.RootElement.GetProperty("result");
        Assert.Contains(wsSyms.EnumerateArray(), s => s.GetProperty("name").GetString() == "CountryGreeter");

        // 12. semanticTokens/full + semanticTokens/full/delta
        using var tokResp = await rpc.RequestAsync("textDocument/semanticTokens/full", new { textDocument = new { uri = fileUri } }, ct);
        var tokResult = tokResp.RootElement.GetProperty("result");
        var tokData = tokResult.GetProperty("data");
        var tokResultId = tokResult.GetProperty("resultId").GetString();
        Assert.False(string.IsNullOrEmpty(tokResultId));
        Assert.True(tokData.GetArrayLength() > 20);
        Assert.Equal(0, tokData.GetArrayLength() % 5);

        using var tokDeltaResp = await rpc.RequestAsync("textDocument/semanticTokens/full/delta", new
        {
            textDocument = new { uri = fileUri },
            previousResultId = tokResultId,
        }, ct);
        var tokDeltaResult = tokDeltaResp.RootElement.GetProperty("result");
        Assert.False(string.IsNullOrEmpty(tokDeltaResult.GetProperty("resultId").GetString()));
        Assert.Equal(0, tokDeltaResult.GetProperty("edits").GetArrayLength());

        // 13. inlayHint
        using var hintResp = await rpc.RequestAsync("textDocument/inlayHint", new
        {
            textDocument = new { uri = fileUri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 42, character = 0 } },
        }, ct);
        var hints = hintResp.RootElement.GetProperty("result");
        Assert.Contains(hints.EnumerateArray(), h => h.GetProperty("label").GetString() == ": string");

        // 14. codeLens
        using var lensResp = await rpc.RequestAsync("textDocument/codeLens", new { textDocument = new { uri = fileUri } }, ct);
        var lenses = lensResp.RootElement.GetProperty("result");
        Assert.Contains(lenses.EnumerateArray(), l => (l.GetProperty("command").GetProperty("title").GetString() ?? "").Contains("implementation", StringComparison.Ordinal));

        // 15. callHierarchy (prepare + incoming + outgoing on CountryGreeter.Greet)
        var (methodLine, methodChar) = FindPosition(ideCode, "string Greet(DateOnly onDate, bool uppercase)\n    {");
        methodChar += "string ".Length;
        using var prepChResp = await rpc.RequestAsync("textDocument/prepareCallHierarchy", PosParams(fileUri, methodLine, methodChar), ct);
        var prepItems = prepChResp.RootElement.GetProperty("result");
        Assert.Equal(1, prepItems.GetArrayLength());
        var itemJson = prepItems[0].Clone();

        using var outChResp = await rpc.RequestAsync("callHierarchy/outgoingCalls", new { item = itemJson }, ct);
        Assert.Contains(
            outChResp.RootElement.GetProperty("result").EnumerateArray(),
            c => (c.GetProperty("to").GetProperty("name").GetString() ?? "").Contains("FormatGreeting", StringComparison.Ordinal));

        // 16. prepareRename & rename (returns WorkspaceEdit without touching disk)
        var (fmtLine, fmtChar) = FindPosition(ideCode, "FormatGreeting(DateOnly");
        using var prepRenResp = await rpc.RequestAsync("textDocument/prepareRename", PosParams(fileUri, fmtLine, fmtChar), ct);
        Assert.Equal("FormatGreeting", prepRenResp.RootElement.GetProperty("result").GetProperty("placeholder").GetString());

        using var renResp = await rpc.RequestAsync("textDocument/rename", new
        {
            textDocument = new { uri = fileUri },
            position = new { line = fmtLine, character = fmtChar },
            newName = "BuildGreeting",
        }, ct);
        var changes = renResp.RootElement.GetProperty("result").GetProperty("changes");
        Assert.True(changes.TryGetProperty(fileUri, out var fileChanges) && fileChanges.GetArrayLength() >= 2);
        Assert.DoesNotContain("BuildGreeting", repo.Read("Lib/CountryGreeter.cs"), StringComparison.Ordinal);

        // 17. didChange unsaved buffer introducing a compile error -> publishDiagnostics flags [introduced]
        var brokenUnsaved = ideCode.Replace("return message;", "return unknownIdentifier;", StringComparison.Ordinal);
        await rpc.NotifyAsync("textDocument/didChange", new
        {
            textDocument = new { uri = fileUri, version = 2 },
            contentChanges = new[] { new { text = brokenUnsaved } },
        }, ct);
        using var brokenDiag = await rpc.ReadNotificationAsync("textDocument/publishDiagnostics", ct);
        var diagItems = brokenDiag.RootElement.GetProperty("params").GetProperty("diagnostics");
        Assert.Contains(
            diagItems.EnumerateArray(),
            d => d.GetProperty("code").GetString() == "CS0103"
                && (d.GetProperty("message").GetString() ?? "").StartsWith("[introduced] ", StringComparison.Ordinal));
        // Disk file stays untouched!
        Assert.Contains("return message;", repo.Read("Lib/CountryGreeter.cs"), StringComparison.Ordinal);

        // 18. codeAction on unsaved unused-using edit returns quickfix WorkspaceEdit without mutating disk
        await rpc.NotifyAsync("textDocument/didChange", new
        {
            textDocument = new { uri = fileUri, version = 3 },
            contentChanges = new[] { new { text = ideCode } },
        }, ct);
        using var cleanDiag = await rpc.ReadNotificationAsync("textDocument/publishDiagnostics", ct);
        using var actionResp = await rpc.RequestAsync("textDocument/codeAction", new
        {
            textDocument = new { uri = fileUri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 2, character = 0 } },
            context = new { diagnostics = Array.Empty<object>() },
        }, ct);
        var actions = actionResp.RootElement.GetProperty("result");
        Assert.True(actions.GetArrayLength() >= 1);
        Assert.Equal("quickfix", actions[0].GetProperty("kind").GetString());

        // 19. hover on predefined keyword `bool` resolves System.Boolean
        var (boolLine, boolChar) = FindPosition(ideCode, "bool uppercase");
        using var boolHoverResp = await rpc.RequestAsync("textDocument/hover", PosParams(fileUri, boolLine, boolChar), ct);
        Assert.Contains("bool", boolHoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString() ?? "", StringComparison.OrdinalIgnoreCase);

        // 20. codeAction on clean non-using line takes fast path and returns empty list
        var (cleanLine, cleanChar) = FindPosition(ideCode, "public sealed class CountryGreeter");
        using var cleanActionResp = await rpc.RequestAsync("textDocument/codeAction", new
        {
            textDocument = new { uri = fileUri },
            range = new { start = new { line = cleanLine, character = cleanChar }, end = new { line = cleanLine, character = cleanChar } },
            context = new { diagnostics = Array.Empty<object>() },
        }, ct);
        Assert.Equal(0, cleanActionResp.RootElement.GetProperty("result").GetArrayLength());

        // 21. shutdown & exit
        using var shutdownResp = await rpc.RequestAsync("shutdown", new { }, ct);
        Assert.Equal(JsonValueKind.Null, shutdownResp.RootElement.GetProperty("result").ValueKind);
        await rpc.NotifyAsync("exit", new { }, ct);

        var exitCode = await serverTask;
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task Lsp_server_handles_concurrent_requests_and_cancel_request()
    {
        using var repo = FixtureRepo.CreateStandard();
        await using var router = await InProcessRequestRouter.StartAsync(repo, InProcessRequestRouter.NeverShedding());
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new CancellableRouterEngineTransport(router, slowStarted, slowCancelled);

        using var server = new LspStdioServer(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            transport,
            repo.Root,
            clientId: "test-concurrent-client");

        var ct = TestContext.Current.CancellationToken;
        var serverTask = Task.Run(() => server.RunAsync(ct), ct);

        await using var clientOut = clientToServer.Writer.AsStream();
        await using var clientIn = serverToClient.Reader.AsStream();
        using var rpc = new LspTestClient(clientOut, clientIn);

        var rootUri = new Uri(repo.Root.Path).AbsoluteUri;
        var fileUri = new Uri(repo.Full("Lib/Calc.cs")).AbsoluteUri;

        using var initResp = await rpc.RequestAsync("initialize", new { processId = 1, rootUri, capabilities = new { } }, ct);
        await rpc.NotifyAsync("initialized", new { }, ct);

        // Send a deliberately slow workspace/symbol request (id = 2) WITHOUT awaiting it yet.
        var slowId = await rpc.SendRequestOnlyAsync("workspace/symbol", new { query = "__SLOW__" }, ct);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // While the slow request is in flight, a concurrent hover must complete immediately without head-of-line blocking.
        using var fastDocSym = await rpc.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri = fileUri } }, ct);
        Assert.True(fastDocSym.RootElement.GetProperty("result").GetArrayLength() >= 1);

        // Cancel the slow request via $/cancelRequest and confirm it cancels cleanly with -32800.
        await rpc.NotifyAsync("$/cancelRequest", new { id = slowId }, ct);
        await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        using var cancelResp = await rpc.ReadResponseForIdAsync(slowId, ct);
        Assert.Equal(-32800, cancelResp.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        using var shutdownResp = await rpc.RequestAsync("shutdown", new { }, ct);
        await rpc.NotifyAsync("exit", new { }, ct);
        Assert.Equal(0, await serverTask);
    }

    [Fact]
    public async Task Derived_types_base_symbols_clickable_codelens_and_percentage_progress_work_end_to_end()
    {
        using var repo = FixtureRepo.CreateStandard();
        const string hierarchyCode = """
            using System;
            namespace Lib;

            public interface IAuditable
            {
                DateTimeOffset CreatedAt { get; }
            }

            public interface IExtendedAuditable : IAuditable
            {
                string CreatedBy { get; }
            }

            public abstract class Entity<TId>
            {
                public TId Id { get; init; } = default!;

                public virtual string Describe() => typeof(TId).Name;
            }

            public class Order : Entity<Guid>, IAuditable
            {
                public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

                public override string Describe() => "Order";
            }

            public sealed class PriorityOrder : Order, IExtendedAuditable
            {
                public string CreatedBy => "system";
            }

            public sealed class UnusedHelper
            {
            }
            """;

        repo.Write("Lib/Entities.cs", hierarchyCode);
        repo.Commit("add entity inheritance hierarchy for IDE LSP tests");

        await using var router = await InProcessRequestRouter.StartAsync(repo, InProcessRequestRouter.NeverShedding());
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var transport = new RouterEngineTransport(router);

        using var server = new LspStdioServer(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            transport,
            repo.Root,
            clientId: "test-hierarchy-client");

        var ct = TestContext.Current.CancellationToken;
        var serverTask = Task.Run(() => server.RunAsync(ct), ct);

        await using var clientOut = clientToServer.Writer.AsStream();
        await using var clientIn = serverToClient.Reader.AsStream();
        using var rpc = new LspTestClient(clientOut, clientIn);

        var rootUri = new Uri(repo.Root.Path).AbsoluteUri;
        var filePath = repo.Full("Lib/Entities.cs");
        var fileUri = new Uri(filePath).AbsoluteUri;

        // 1. Initialize with workDoneProgress enabled to verify percentage progress reporting
        using var initResp = await rpc.RequestAsync(
            "initialize",
            new { processId = 1, rootUri, capabilities = new { window = new { workDoneProgress = true } } },
            ct);
        Assert.True(initResp.RootElement.GetProperty("result").GetProperty("capabilities").GetProperty("implementationProvider").GetBoolean());

        await rpc.NotifyAsync("initialized", new { }, ct);

        // Read progress notifications until end (expecting smooth +1% increments and no redundant message text)
        var sawProgressBeginPct = false;
        var sawProgressEnd = false;
        var lastPct = 0;
        while (!sawProgressEnd)
        {
            using var prog = await rpc.ReadNotificationAsync("$/progress", ct);
            var val = prog.RootElement.GetProperty("params").GetProperty("value");
            var kind = val.GetProperty("kind").GetString();
            Assert.False(val.TryGetProperty("message", out _));
            if (kind == "begin" && val.TryGetProperty("percentage", out var pctEl))
            {
                lastPct = pctEl.GetInt32();
                Assert.Equal(1, lastPct);
                sawProgressBeginPct = true;
            }
            else if (kind == "report" && val.TryGetProperty("percentage", out var reportPctEl))
            {
                var nextPct = reportPctEl.GetInt32();
                Assert.Equal(lastPct + 1, nextPct);
                lastPct = nextPct;
            }
            else if (kind == "end")
            {
                sawProgressEnd = true;
            }
        }

        Assert.True(sawProgressBeginPct);
        Assert.Equal(100, lastPct);

        // 2. didOpen
        await rpc.NotifyAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = fileUri, languageId = "csharp", version = 1, text = hierarchyCode },
        }, ct);
        using var openDiag = await rpc.ReadNotificationAsync("textDocument/publishDiagnostics", ct);

        // 3. textDocument/implementation on generic base class Entity<TId> -> finds BOTH Order and PriorityOrder
        var (entityLine, entityChar) = FindPosition(hierarchyCode, "Entity<TId>");
        var (orderLine, _) = FindPosition(hierarchyCode, "class Order :");
        var (priorityLine, _) = FindPosition(hierarchyCode, "class PriorityOrder :");
        using var entityImplResp = await rpc.RequestAsync("textDocument/implementation", PosParams(fileUri, entityLine, entityChar), ct);
        var entityImpls = entityImplResp.RootElement.GetProperty("result");
        Assert.Contains(entityImpls.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == orderLine);
        Assert.Contains(entityImpls.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == priorityLine);

        // 4. textDocument/implementation on IAuditable -> finds derived interface IExtendedAuditable + Order + PriorityOrder
        var (auditableLine, auditableChar) = FindPosition(hierarchyCode, "IAuditable\n");
        var (extAuditableLine, _) = FindPosition(hierarchyCode, "IExtendedAuditable :");
        using var ifaceImplResp = await rpc.RequestAsync("textDocument/implementation", PosParams(fileUri, auditableLine, auditableChar), ct);
        var ifaceImpls = ifaceImplResp.RootElement.GetProperty("result");
        Assert.Contains(ifaceImpls.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == extAuditableLine);
        Assert.Contains(ifaceImpls.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == orderLine);

        // 5. textDocument/declaration (Go to Base Symbols) on Order -> jumps upward to Entity<TId> and IAuditable
        var (orderTypeLine, orderTypeChar) = FindPosition(hierarchyCode, "Order : Entity<Guid>");
        using var baseTypeResp = await rpc.RequestAsync("textDocument/declaration", PosParams(fileUri, orderTypeLine, orderTypeChar), ct);
        var baseTypes = baseTypeResp.RootElement.GetProperty("result");
        Assert.Contains(baseTypes.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == entityLine);
        Assert.Contains(baseTypes.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == auditableLine);

        // 6. textDocument/declaration on overridden Order.Describe() -> jumps upward to Entity<TId>.Describe()
        var (baseDescribeLine, _) = FindPosition(hierarchyCode, "virtual string Describe()");
        var (overrideDescribeLine, overrideDescribeChar) = FindPosition(hierarchyCode, "override string Describe()");
        overrideDescribeChar += "override string ".Length;
        using var baseMethodResp = await rpc.RequestAsync("textDocument/declaration", PosParams(fileUri, overrideDescribeLine, overrideDescribeChar), ct);
        var baseMethods = baseMethodResp.RootElement.GetProperty("result");
        Assert.Contains(baseMethods.EnumerateArray(), loc => loc.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == baseDescribeLine);

        // 7. Hover on Entity<TId> shows derived types count + sample names; Hover on Order shows Inherits
        using var entityHoverResp = await rpc.RequestAsync("textDocument/hover", PosParams(fileUri, entityLine, entityChar), ct);
        var entityHover = entityHoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString() ?? "";
        Assert.Contains("2 derived types", entityHover, StringComparison.Ordinal);
        Assert.Contains("Order", entityHover, StringComparison.Ordinal);
        Assert.Contains("PriorityOrder", entityHover, StringComparison.Ordinal);

        using var orderHoverResp = await rpc.RequestAsync("textDocument/hover", PosParams(fileUri, orderTypeLine, orderTypeChar), ct);
        var orderHover = orderHoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString() ?? "";
        Assert.Contains("**Inherits:**", orderHover, StringComparison.Ordinal);
        Assert.Contains("Entity<TId>", orderHover, StringComparison.Ordinal);

        // 8. CodeLens emits separate clickable lenses with editor.action.showReferences + [uri, position, locations[]]
        using var lensResp = await rpc.RequestAsync("textDocument/codeLens", new { textDocument = new { uri = fileUri } }, ct);
        var lenses = lensResp.RootElement.GetProperty("result").EnumerateArray().ToList();

        var derivedLens = lenses.FirstOrDefault(l =>
            (l.GetProperty("command").GetProperty("title").GetString() ?? "") == "2 derived types");
        Assert.NotEqual(default, derivedLens);
        var derivedCmd = derivedLens.GetProperty("command");
        Assert.Equal("editor.action.showReferences", derivedCmd.GetProperty("command").GetString());
        var derivedArgs = derivedCmd.GetProperty("arguments");
        Assert.Equal(3, derivedArgs.GetArrayLength());
        Assert.Equal(fileUri, derivedArgs[0].GetString());
        Assert.Equal(2, derivedArgs[2].GetArrayLength());

        Assert.Contains(lenses, l =>
            (l.GetProperty("command").GetProperty("title").GetString() ?? "").StartsWith("base: Entity", StringComparison.Ordinal)
            && l.GetProperty("command").GetProperty("command").GetString() == "editor.action.showReferences");

        Assert.Contains(lenses, l =>
            (l.GetProperty("command").GetProperty("title").GetString() ?? "") == "overrides Entity.Describe"
            && l.GetProperty("command").GetProperty("command").GetString() == "editor.action.showReferences");

        Assert.Contains(lenses, l =>
            (l.GetProperty("command").GetProperty("title").GetString() ?? "") == "0 references");

        // 9. shutdown & exit
        using var shutdownResp = await rpc.RequestAsync("shutdown", new { }, ct);
        Assert.Equal(JsonValueKind.Null, shutdownResp.RootElement.GetProperty("result").ValueKind);
        await rpc.NotifyAsync("exit", new { }, ct);

        var exitCode = await serverTask;
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task Derived_types_include_dependent_projects_and_skip_object_override_reference_lens()
    {
        using var repo = FixtureRepo.CreateStandard();
        const string libEntityCode = """
            using System;
            namespace Lib;

            public abstract class AggregateRoot<TId>
            {
                public TId Id { get; init; } = default!;
            }
            """;
        const string appOrderCode = """
            using System;
            using Lib;
            namespace App;

            public sealed class AppOrder : AggregateRoot<Guid>
            {
                public override string ToString() => Id.ToString();
            }
            """;

        repo.Write("Lib/AggregateRoot.cs", libEntityCode);
        repo.Write("App/AppOrder.cs", appOrderCode);
        repo.Commit("add cross-project aggregate root and object override");

        await using var router = await InProcessRequestRouter.StartAsync(repo, InProcessRequestRouter.NeverShedding());
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var transport = new RouterEngineTransport(router);

        using var server = new LspStdioServer(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            transport,
            repo.Root,
            clientId: "test-cross-project-client");

        var ct = TestContext.Current.CancellationToken;
        var serverTask = Task.Run(() => server.RunAsync(ct), ct);

        await using var clientOut = clientToServer.Writer.AsStream();
        await using var clientIn = serverToClient.Reader.AsStream();
        using var rpc = new LspTestClient(clientOut, clientIn);

        var rootUri = new Uri(repo.Root.Path).AbsoluteUri;
        var libUri = new Uri(repo.Full("Lib/AggregateRoot.cs")).AbsoluteUri;
        var appUri = new Uri(repo.Full("App/AppOrder.cs")).AbsoluteUri;

        using var initResp = await rpc.RequestAsync("initialize", new { processId = 1, rootUri, capabilities = new { } }, ct);
        await rpc.NotifyAsync("initialized", new { }, ct);

        var (aggLine, aggChar) = FindPosition(libEntityCode, "AggregateRoot<TId>");
        using var implResp = await rpc.RequestAsync("textDocument/implementation", PosParams(libUri, aggLine, aggChar), ct);
        var impls = implResp.RootElement.GetProperty("result");
        Assert.Contains(impls.EnumerateArray(), loc => string.Equals(loc.GetProperty("uri").GetString(), appUri, StringComparison.OrdinalIgnoreCase));

        using var libLensResp = await rpc.RequestAsync("textDocument/codeLens", new { textDocument = new { uri = libUri } }, ct);
        Assert.Contains(
            libLensResp.RootElement.GetProperty("result").EnumerateArray(),
            l => (l.GetProperty("command").GetProperty("title").GetString() ?? "") == "1 derived type");

        // On AppOrder.cs, override ToString() must not trigger a noisy System.Object.ToString() reference lens.
        var (toStringLine, _) = FindPosition(appOrderCode, "override string ToString()");
        using var appLensResp = await rpc.RequestAsync("textDocument/codeLens", new { textDocument = new { uri = appUri } }, ct);
        var toStringLenses = appLensResp.RootElement.GetProperty("result").EnumerateArray()
            .Where(l => l.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == toStringLine)
            .Select(l => l.GetProperty("command").GetProperty("title").GetString() ?? "")
            .ToList();
        Assert.DoesNotContain(toStringLenses, t => t.Contains("reference", StringComparison.OrdinalIgnoreCase));

        using var shutdownResp = await rpc.RequestAsync("shutdown", new { }, ct);
        await rpc.NotifyAsync("exit", new { }, ct);
        Assert.Equal(0, await serverTask);
    }

    [Fact]
    public async Task Incremental_ranged_didChange_updates_hover_immediately_and_publishes_debounced_diagnostics()
    {
        using var repo = FixtureRepo.CreateStandard();
        const string initialCode = """
            namespace Lib;

            public sealed class Counter
            {
                public int CurrentValue => 1;

                public int Compute()
                {
                    return CurrentValue;
                }
            }
            """;

        repo.Write("Lib/Counter.cs", initialCode);
        repo.Commit("add Counter for incremental didChange test");

        await using var router = await InProcessRequestRouter.StartAsync(repo, InProcessRequestRouter.NeverShedding());
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var transport = new RouterEngineTransport(router);

        using var server = new LspStdioServer(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            transport,
            repo.Root,
            clientId: "test-incremental-client");

        var ct = TestContext.Current.CancellationToken;
        var serverTask = Task.Run(() => server.RunAsync(ct), ct);

        await using var clientOut = clientToServer.Writer.AsStream();
        await using var clientIn = serverToClient.Reader.AsStream();
        using var rpc = new LspTestClient(clientOut, clientIn);

        var rootUri = new Uri(repo.Root.Path).AbsoluteUri;
        var fileUri = new Uri(repo.Full("Lib/Counter.cs")).AbsoluteUri;

        using var initResp = await rpc.RequestAsync("initialize", new { processId = 1, rootUri, capabilities = new { } }, ct);
        await rpc.NotifyAsync("initialized", new { }, ct);

        await rpc.NotifyAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = fileUri, languageId = "csharp", version = 1, text = initialCode },
        }, ct);
        using var openDiag = await rpc.ReadNotificationAsync("textDocument/publishDiagnostics", ct);

        // Fetch baseline semanticTokens resultId before ranged edit.
        using var tokBefore = await rpc.RequestAsync("textDocument/semanticTokens/full", new { textDocument = new { uri = fileUri } }, ct);
        var prevResultId = tokBefore.RootElement.GetProperty("result").GetProperty("resultId").GetString();
        Assert.False(string.IsNullOrEmpty(prevResultId));

        // Apply a ranged incremental edit replacing `CurrentValue` on line 8 (`return CurrentValue;`) with `MissingSymbol`.
        var (retLine, retChar) = FindPosition(initialCode, "CurrentValue;");
        await rpc.NotifyAsync("textDocument/didChange", new
        {
            textDocument = new { uri = fileUri, version = 2 },
            contentChanges = new[]
            {
                new
                {
                    range = new
                    {
                        start = new { line = retLine, character = retChar },
                        end = new { line = retLine, character = retChar + "CurrentValue".Length },
                    },
                    text = "MissingSymbol",
                },
            },
        }, ct);

        // Hover on `Compute` immediately after ranged didChange sees the overlaid document without waiting on diagnostics.
        var (compLine, compChar) = FindPosition(initialCode, "Compute()");
        using var hoverResp = await rpc.RequestAsync("textDocument/hover", PosParams(fileUri, compLine, compChar), ct);
        var hoverText = hoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString() ?? "";
        Assert.Contains("Compute", hoverText, StringComparison.Ordinal);

        // Semantic tokens delta returns minimal edits rather than resending the full token array.
        using var tokAfterDelta = await rpc.RequestAsync("textDocument/semanticTokens/full/delta", new
        {
            textDocument = new { uri = fileUri },
            previousResultId = prevResultId,
        }, ct);
        Assert.True(tokAfterDelta.RootElement.GetProperty("result").GetProperty("edits").GetArrayLength() >= 1);

        // Debounced publishDiagnostics reports CS0103 for MissingSymbol from the ranged edit.
        using var editDiag = await rpc.ReadNotificationAsync("textDocument/publishDiagnostics", ct);
        Assert.Contains(
            editDiag.RootElement.GetProperty("params").GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == "CS0103");

        using var shutdownResp = await rpc.RequestAsync("shutdown", new { }, ct);
        await rpc.NotifyAsync("exit", new { }, ct);
        Assert.Equal(0, await serverTask);
    }

    private static object PosParams(string uri, int line, int character) => new
    {
        textDocument = new { uri },
        position = new { line, character },
    };

    private static (int Line, int Character) FindPosition(string source, string needle)
    {
        var normalizedSource = source.Replace("\r\n", "\n", StringComparison.Ordinal);
        var normalizedNeedle = needle.Replace("\r\n", "\n", StringComparison.Ordinal);
        var idx = normalizedSource.IndexOf(normalizedNeedle, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Could not find '{needle}' in test fixture.");
        var line = 0;
        var col = 0;
        for (var i = 0; i < idx; i++)
        {
            if (normalizedSource[i] == '\n')
            {
                line++;
                col = 0;
            }
            else
            {
                col++;
            }
        }

        return (line, col);
    }

    private sealed class RouterEngineTransport : IEngineTransport
    {
        private readonly InProcessRequestRouter _router;

        public RouterEngineTransport(InProcessRequestRouter router) => _router = router;

        public Task<EngineResponse> SendAsync(
            RepoRoot root,
            EngineRequest request,
            TimeSpan timeout,
            Action<EngineResponse.Busy>? onBusy,
            CancellationToken cancellationToken) =>
            _router.SendAsync(request, cancellationToken);
    }

    private sealed class CancellableRouterEngineTransport : IEngineTransport
    {
        private readonly InProcessRequestRouter _router;
        private readonly TaskCompletionSource _slowStarted;
        private readonly TaskCompletionSource _slowCancelled;

        public CancellableRouterEngineTransport(
            InProcessRequestRouter router,
            TaskCompletionSource slowStarted,
            TaskCompletionSource slowCancelled)
        {
            _router = router;
            _slowStarted = slowStarted;
            _slowCancelled = slowCancelled;
        }

        public async Task<EngineResponse> SendAsync(
            RepoRoot root,
            EngineRequest request,
            TimeSpan timeout,
            Action<EngineResponse.Busy>? onBusy,
            CancellationToken cancellationToken)
        {
            if (request is EngineRequest.LspWorkspaceSymbol ws && ws.Query == "__SLOW__")
            {
                _slowStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    _slowCancelled.TrySetResult();
                    throw;
                }
            }

            return await _router.SendAsync(request, cancellationToken);
        }
    }

    private sealed class LspTestClient : IDisposable
    {
        private readonly Stream _output;
        private readonly Stream _input;
        private readonly Dictionary<int, JsonDocument> _bufferedResponses = [];
        private readonly List<JsonDocument> _bufferedNotifications = [];
        private int _nextId = 1;

        public LspTestClient(Stream output, Stream input)
        {
            _output = output;
            _input = input;
        }

        public async Task<int> SendRequestOnlyAsync(string method, object parameters, CancellationToken ct)
        {
            var id = _nextId++;
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
            await SendFrameAsync(json, ct);
            return id;
        }

        public async Task<JsonDocument> RequestAsync(string method, object parameters, CancellationToken ct)
        {
            var id = await SendRequestOnlyAsync(method, parameters, ct);
            return await ReadResponseForIdAsync(id, ct);
        }

        public async Task<JsonDocument> ReadResponseForIdAsync(int id, CancellationToken ct)
        {
            if (_bufferedResponses.Remove(id, out var buffered))
                return buffered;

            while (true)
            {
                var doc = await ReadFrameAsync(ct);
                if (doc.RootElement.TryGetProperty("id", out var respId)
                    && respId.ValueKind == JsonValueKind.Number)
                {
                    var respIdValue = respId.GetInt32();
                    if (respIdValue == id)
                        return doc;

                    _bufferedResponses[respIdValue] = doc;
                    continue;
                }

                if (doc.RootElement.TryGetProperty("method", out var m)
                    && m.GetString() is "textDocument/publishDiagnostics" or "$/progress")
                {
                    _bufferedNotifications.Add(doc);
                    continue;
                }

                doc.Dispose();
            }
        }

        public async Task NotifyAsync(string method, object parameters, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters });
            await SendFrameAsync(json, ct);
        }

        public async Task<JsonDocument> ReadNotificationAsync(string expectedMethod, CancellationToken ct)
        {
            for (var i = 0; i < _bufferedNotifications.Count; i++)
            {
                var buffered = _bufferedNotifications[i];
                if (buffered.RootElement.TryGetProperty("method", out var bm) && bm.GetString() == expectedMethod)
                {
                    _bufferedNotifications.RemoveAt(i);
                    return buffered;
                }
            }

            while (true)
            {
                var doc = await ReadFrameAsync(ct);
                if (doc.RootElement.TryGetProperty("method", out var m))
                {
                    var methodName = m.GetString();
                    if (methodName == expectedMethod)
                        return doc;
                    if (methodName is "textDocument/publishDiagnostics" or "$/progress")
                    {
                        _bufferedNotifications.Add(doc);
                        continue;
                    }
                }

                if (doc.RootElement.TryGetProperty("id", out var respId) && respId.ValueKind == JsonValueKind.Number)
                {
                    _bufferedResponses[respId.GetInt32()] = doc;
                    continue;
                }

                doc.Dispose();
            }
        }

        private async Task SendFrameAsync(string json, CancellationToken ct)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var header = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Content-Length: {payload.Length}\r\n\r\n"));
            await _output.WriteAsync(header, ct);
            await _output.WriteAsync(payload, ct);
            await _output.FlushAsync(ct);
        }

        private async Task<JsonDocument> ReadFrameAsync(CancellationToken ct)
        {
            var length = -1;
            var lineBytes = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                var n = await _input.ReadAsync(one, ct);
                Assert.True(n > 0, "Unexpected EOF reading LSP frame.");
                if (one[0] == '\n')
                {
                    var len = lineBytes.Count;
                    if (len > 0 && lineBytes[len - 1] == '\r')
                        len--;
                    if (len == 0 && length >= 0)
                        break;
                    var line = Encoding.ASCII.GetString(lineBytes.ToArray(), 0, len);
                    lineBytes.Clear();
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
                }
                else
                {
                    lineBytes.Add(one[0]);
                }
            }

            var body = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = await _input.ReadAsync(body.AsMemory(read, length - read), ct);
                Assert.True(n > 0, "Unexpected EOF reading LSP body.");
                read += n;
            }

            return JsonDocument.Parse(body);
        }

        public void Dispose()
        {
            foreach (var doc in _bufferedResponses.Values)
                doc.Dispose();
            _bufferedResponses.Clear();
            foreach (var doc in _bufferedNotifications)
                doc.Dispose();
            _bufferedNotifications.Clear();
        }
    }
}
