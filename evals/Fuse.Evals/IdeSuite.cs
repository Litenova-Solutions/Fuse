using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Evals;

/// <summary>
///     Measures <c>fuse lsp</c> over real stdio LSP 3.17 framing on a repository: cold start, warm persisted-cache
///     restart, warm interactive request latencies (hover, CodeLens, implementation, declaration, definition,
///     workspace/symbol, semanticTokens full and delta, incremental unsaved-buffer diagnostics), shared-engine PID
///     reuse alongside <c>fuse check</c>, memory, and optional head-to-head external C# LSP baseline.
/// </summary>
internal static class IdeSuite
{
    private const int WarmRounds = 5;
    private static readonly string[] HoverContentFormats = ["markdown", "plaintext"];

    private sealed record IdeTargets(
        string BaseFile,
        string BaseSymbolName,
        int BaseLine,
        int BaseCol,
        string ConsumerFile,
        int ConsumerTypeLine,
        int ConsumerTypeCol,
        int BaseRefLine,
        int BaseRefCol,
        int EditLine,
        int EditCol,
        string WorkspaceQuery);

    public static async Task<IdeResult> RunAsync(
        EvalRepo repo,
        SolutionInfo solution,
        string? compareLspPath = null,
        string? compareLspArgs = null)
    {
        if (!await repo.IsCleanAsync())
            throw new InvalidOperationException($"{repo.Root} has uncommitted changes; the suite needs a clean tree");
        var head = await repo.BuildAsync();
        if (head.ExitCode != 0)
            throw new InvalidOperationException($"HEAD does not build: {string.Join("; ", head.Errors.Take(3))}");

        var targets = PickTargets(solution);
        var relBase = Path.GetRelativePath(repo.Root, targets.BaseFile).Replace('\\', '/');
        var relConsumer = Path.GetRelativePath(repo.Root, targets.ConsumerFile).Replace('\\', '/');
        Console.WriteLine(
            $"[ide] {repo.Name} ({solution.Projects.Count} projects): base {relBase}:{targets.BaseLine + 1}:{targets.BaseCol + 1} ({targets.BaseSymbolName}), " +
            $"consumer {relConsumer}:{targets.ConsumerTypeLine + 1}:{targets.ConsumerTypeCol + 1}, query '{targets.WorkspaceQuery}'");

        var baseText = await File.ReadAllTextAsync(targets.BaseFile);
        var consumerText = await File.ReadAllTextAsync(targets.ConsumerFile);
        var baseUri = new Uri(targets.BaseFile).AbsoluteUri;
        var consumerUri = new Uri(targets.ConsumerFile).AbsoluteUri;
        var rootUri = new Uri(repo.Root).AbsoluteUri;

        // Phase 1: True cold start (stop engine + clear persisted .zst indexes and stored graph).
        await repo.KillEngineAsync();
        ClearPersistedIndexes(repo);
        double coldReadyMs;
        await using (var coldClient = LspStdioClient.Start(repo.Fuse, ["lsp"], repo.Root))
        {
            var sw = Stopwatch.StartNew();
            await InitializeAndOpenAsync(coldClient, rootUri, baseUri, baseText, consumerUri, consumerText);
            await WaitUntilReadyAsync(coldClient, baseUri, targets.WorkspaceQuery, TimeSpan.FromSeconds(180));
            coldReadyMs = sw.Elapsed.TotalMilliseconds;
            // Allow background index persistence (.zst writes) a brief moment to flush on shutdown.
            await Task.Delay(1500);
            await coldClient.ShutdownAsync();
        }
        Console.WriteLine($"[ide] cold ready: {coldReadyMs:0} ms");

        // Phase 2: Warm-cache restart (stop engine, keep persisted .zst indexes + stored graph on disk).
        await repo.KillEngineAsync();
        double warmCacheReadyMs;
        var hoverSamples = new List<double>();
        var codeLensSamples = new List<double>();
        var implSamples = new List<double>();
        var declSamples = new List<double>();
        var defSamples = new List<double>();
        var wsSymSamples = new List<double>();
        var semFullSamples = new List<double>();
        var semDeltaSamples = new List<double>();
        var diagSamples = new List<double>();
        var codeLensCount = 0;
        var implCount = 0;
        var declCount = 0;
        var wsSymCount = 0;
        var introducedVerified = false;
        var sharedPid = 0;
        var cliSharedSamePid = false;
        double cliCheckMs = 0;
        double workingSetMb = 0;
        double peakWorkingSetMb = 0;

        await using (var lsp = LspStdioClient.Start(repo.Fuse, ["lsp"], repo.Root))
        {
            var sw = Stopwatch.StartNew();
            await InitializeAndOpenAsync(lsp, rootUri, baseUri, baseText, consumerUri, consumerText);
            await WaitUntilReadyAsync(lsp, baseUri, targets.WorkspaceQuery, TimeSpan.FromSeconds(180));
            warmCacheReadyMs = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine($"[ide] warm-cache restart ready: {warmCacheReadyMs:0} ms");

            // Warmup pass for every interactive verb before timed rounds.
            await lsp.RequestAsync("textDocument/hover", PositionParams(baseUri, targets.BaseLine, targets.BaseCol), TimeSpan.FromSeconds(30));
            await lsp.RequestAsync("textDocument/codeLens", DocParams(baseUri), TimeSpan.FromSeconds(30));
            await lsp.RequestAsync("textDocument/implementation", PositionParams(baseUri, targets.BaseLine, targets.BaseCol), TimeSpan.FromSeconds(30));
            await lsp.RequestAsync("textDocument/declaration", PositionParams(consumerUri, targets.ConsumerTypeLine, targets.ConsumerTypeCol), TimeSpan.FromSeconds(30));
            await lsp.RequestAsync("textDocument/definition", PositionParams(consumerUri, targets.BaseRefLine, targets.BaseRefCol), TimeSpan.FromSeconds(30));
            await lsp.RequestAsync("workspace/symbol", new { query = targets.WorkspaceQuery }, TimeSpan.FromSeconds(30));
            var baseSem = await lsp.RequestAsync("textDocument/semanticTokens/full", DocParams(consumerUri), TimeSpan.FromSeconds(30));
            var lastResultId = TryGetString(baseSem, "resultId");

            for (var r = 0; r < WarmRounds; r++)
            {
                var (tHover, _) = await TimedRequestAsync(lsp, "textDocument/hover", PositionParams(baseUri, targets.BaseLine, targets.BaseCol));
                hoverSamples.Add(tHover);

                var (tLens, lensResp) = await TimedRequestAsync(lsp, "textDocument/codeLens", DocParams(baseUri));
                codeLensSamples.Add(tLens);
                codeLensCount = ArrayLength(lensResp);

                var (tImpl, implResp) = await TimedRequestAsync(lsp, "textDocument/implementation", PositionParams(baseUri, targets.BaseLine, targets.BaseCol));
                implSamples.Add(tImpl);
                implCount = ArrayLength(implResp);

                var (tDecl, declResp) = await TimedRequestAsync(lsp, "textDocument/declaration", PositionParams(consumerUri, targets.ConsumerTypeLine, targets.ConsumerTypeCol));
                declSamples.Add(tDecl);
                declCount = ArrayLength(declResp);

                var (tDef, _) = await TimedRequestAsync(lsp, "textDocument/definition", PositionParams(consumerUri, targets.BaseRefLine, targets.BaseRefCol));
                defSamples.Add(tDef);

                var (tSym, symResp) = await TimedRequestAsync(lsp, "workspace/symbol", new { query = targets.WorkspaceQuery });
                wsSymSamples.Add(tSym);
                wsSymCount = ArrayLength(symResp);

                var (tFull, fullResp) = await TimedRequestAsync(lsp, "textDocument/semanticTokens/full", DocParams(consumerUri));
                semFullSamples.Add(tFull);
                lastResultId = TryGetString(fullResp, "resultId") ?? lastResultId;
            }

            // Semantic tokens delta + incremental [introduced] diagnostics over unsaved buffer overlays (zero disk writes).
            var version = 2;
            for (var r = 0; r < WarmRounds; r++)
            {
                var insertedComment = $"/* fuse-eval-{r} */ ";
                await lsp.NotifyAsync("textDocument/didChange", IncrementalChange(consumerUri, version++, targets.EditLine, targets.EditCol, targets.EditLine, targets.EditCol, insertedComment));
                if (!string.IsNullOrEmpty(lastResultId))
                {
                    var (tDelta, deltaResp) = await TimedRequestAsync(
                        lsp,
                        "textDocument/semanticTokens/full/delta",
                        new { textDocument = new { uri = consumerUri }, previousResultId = lastResultId });
                    semDeltaSamples.Add(tDelta);
                    lastResultId = TryGetString(deltaResp, "resultId") ?? lastResultId;
                }

                // Revert comment.
                await lsp.NotifyAsync("textDocument/didChange", IncrementalChange(consumerUri, version++, targets.EditLine, targets.EditCol, targets.EditLine, targets.EditCol + insertedComment.Length, ""));

                // Introduce an undeclared symbol error in the unsaved overlay and time publishDiagnostics.
                lsp.DrainDiagnostics();
                var brokenStmt = $"_ = __fuseEvalMissing{r}__; ";
                var diagSw = Stopwatch.StartNew();
                await lsp.NotifyAsync("textDocument/didChange", IncrementalChange(consumerUri, version++, targets.EditLine, targets.EditCol, targets.EditLine, targets.EditCol, brokenStmt));
                var diag = await lsp.WaitForDiagnosticAsync(
                    consumerUri,
                    msg => msg.Contains("__fuseEvalMissing", StringComparison.Ordinal) || msg.Contains("CS0103", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(15));
                if (diag is not null)
                {
                    diagSamples.Add(diagSw.Elapsed.TotalMilliseconds);
                    if (diag.Contains("[introduced]", StringComparison.Ordinal))
                        introducedVerified = true;
                }

                // Revert broken statement back to clean unsaved overlay.
                await lsp.NotifyAsync("textDocument/didChange", IncrementalChange(consumerUri, version++, targets.EditLine, targets.EditCol, targets.EditLine, targets.EditCol + brokenStmt.Length, ""));
                await Task.Delay(80);
            }

            // Phase 4: Shared engine PID proof + memory snapshot while LSP is open.
            var beforeStatus = await repo.StatusEngineAsync();
            if (beforeStatus is { } st)
            {
                sharedPid = st.Pid;
                workingSetMb = Math.Round(st.WorkingSetBytes / (1024.0 * 1024.0), 1);
                peakWorkingSetMb = Math.Round(st.PeakWorkingSetBytes / (1024.0 * 1024.0), 1);
            }

            var checkRun = await repo.FuseTimedAsync("check");
            cliCheckMs = Math.Round(checkRun.Milliseconds, 1);
            var afterStatus = await repo.StatusEngineAsync();
            if (afterStatus is { } st2)
            {
                cliSharedSamePid = sharedPid > 0 && st2.Pid == sharedPid;
                peakWorkingSetMb = Math.Max(peakWorkingSetMb, Math.Round(st2.PeakWorkingSetBytes / (1024.0 * 1024.0), 1));
            }

            await lsp.ShutdownAsync();
        }

        // Wait for background warming + the engine's 30 s idle compaction so idle RSS matches the latency suite.
        await Task.Delay(TimeSpan.FromSeconds(55));
        var idleStatus = await repo.StatusEngineAsync();
        var idleMb = idleStatus is { } ist ? Math.Round(ist.WorkingSetBytes / (1024.0 * 1024.0), 1) : workingSetMb;
        if (idleStatus is { } istPeak)
            peakWorkingSetMb = Math.Max(peakWorkingSetMb, Math.Round(istPeak.PeakWorkingSetBytes / (1024.0 * 1024.0), 1));
        peakWorkingSetMb = Math.Max(peakWorkingSetMb, idleMb);

        // Phase 5: Optional head-to-head external C# LSP baseline.
        IdeResult.BaselineLspMeasure? baseline = null;
        if (!string.IsNullOrWhiteSpace(compareLspPath))
        {
            await repo.KillEngineAsync();
            baseline = await MeasureExternalLspAsync(compareLspPath, compareLspArgs, repo.Root, targets, baseUri, baseText, consumerUri, consumerText, rootUri);
        }

        var treeClean = await repo.IsCleanAsync();
        var gateFailures = new List<string>();
        if (codeLensCount <= 0)
            gateFailures.Add("codeLens returned 0 lenses");
        if (wsSymCount <= 0)
            gateFailures.Add($"workspace/symbol returned 0 matches for '{targets.WorkspaceQuery}'");
        if (!introducedVerified)
            gateFailures.Add("incremental didChange did not emit an [introduced] diagnostic");
        if (!cliSharedSamePid)
            gateFailures.Add("fuse check did not share the same engine PID as fuse lsp");
        if (!treeClean)
            gateFailures.Add("working tree was modified by LSP session");

        var result = new IdeResult(
            "ide",
            repo.Name,
            await repo.HeadAsync(),
            await repo.VersionAsync(),
            await repo.SdkVersionAsync(),
            solution.Projects.Count,
            relBase,
            targets.BaseSymbolName,
            relConsumer,
            Math.Round(coldReadyMs, 1),
            Math.Round(warmCacheReadyMs, 1),
            LatencyStats.Of(hoverSamples),
            LatencyStats.Of(codeLensSamples),
            codeLensCount,
            LatencyStats.Of(implSamples),
            implCount,
            LatencyStats.Of(declSamples),
            declCount,
            LatencyStats.Of(defSamples),
            LatencyStats.Of(wsSymSamples),
            wsSymCount,
            LatencyStats.Of(semFullSamples),
            LatencyStats.Of(semDeltaSamples),
            LatencyStats.Of(diagSamples),
            introducedVerified,
            sharedPid,
            cliSharedSamePid,
            cliCheckMs,
            workingSetMb,
            peakWorkingSetMb,
            idleMb,
            baseline,
            treeClean,
            gateFailures);

        Console.WriteLine(
            $"[ide] {repo.Name}: cold {result.ColdReadyMs:0} ms, warm-cache {result.WarmCacheReadyMs:0} ms | " +
            $"hover {result.Hover.P50:0.0} ms, codeLens {result.CodeLens.P50:0.0} ms ({result.CodeLensCount}), " +
            $"impl {result.Implementation.P50:0.0} ms ({result.ImplementationCount}), decl {result.Declaration.P50:0.0} ms, " +
            $"wsSym {result.WorkspaceSymbol.P50:0.0} ms ({result.WorkspaceSymbolCount}), semDelta {result.SemanticTokensDelta.P50:0.0} ms, " +
            $"diag {result.IncrementalDiagnostic.P50:0.0} ms (introduced={result.IntroducedDiagnosticVerified}) | " +
            $"sharedPID={result.CliCheckSharedSamePid} (check {result.CliCheckWhileLspOpenMs:0} ms), RSS {result.EngineWorkingSetMb:0} / peak {result.EnginePeakWorkingSetMb:0} / idle {result.EngineIdleWorkingSetMb:0} MB");
        if (baseline is not null)
        {
            Console.WriteLine(
                $"[ide] baseline {baseline.Name} {baseline.Version}: cold {baseline.ColdReadyMs:0} ms, " +
                $"hover {baseline.Hover.P50:0.0} ms, impl {baseline.Implementation.P50:0.0} ms ({baseline.ImplementationCount}), " +
                $"wsSym {baseline.WorkspaceSymbol.P50:0.0} ms ({baseline.WorkspaceSymbolCount}), RSS {baseline.WorkingSetMb:0} / peak {baseline.PeakWorkingSetMb:0} MB");
        }

        return result;
    }

    private static async Task<IdeResult.BaselineLspMeasure> MeasureExternalLspAsync(
        string binaryPath,
        string? rawArgs,
        string repoRoot,
        IdeTargets targets,
        string baseUri,
        string baseText,
        string consumerUri,
        string consumerText,
        string rootUri)
    {
        var name = Path.GetFileNameWithoutExtension(binaryPath);
        var version = await TryReadVersionAsync(binaryPath);
        var args = string.IsNullOrWhiteSpace(rawArgs) ? Array.Empty<string>() : rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hoverSamples = new List<double>();
        var implSamples = new List<double>();
        var wsSymSamples = new List<double>();
        var implCount = 0;
        var wsSymCount = 0;
        double coldReadyMs = 0;
        double rssMb = 0;
        double peakRssMb = 0;
        bool supportsCodeLens = false;
        string? note = null;

        try
        {
            await using var client = LspStdioClient.Start(binaryPath, args, repoRoot);
            var sw = Stopwatch.StartNew();
            var init = await InitializeAndOpenAsync(client, rootUri, baseUri, baseText, consumerUri, consumerText, TimeSpan.FromSeconds(60));
            if (init.ValueKind == JsonValueKind.Object && init.TryGetProperty("capabilities", out var caps))
                supportsCodeLens = caps.TryGetProperty("codeLensProvider", out var cl) && cl.ValueKind is JsonValueKind.Object or JsonValueKind.True;

            // Poll hover/workspaceSymbol until the external server finishes loading the solution (up to 180 s).
            var deadline = DateTime.UtcNow.AddSeconds(180);
            var ready = false;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var h = await client.RequestAsync("textDocument/hover", PositionParams(baseUri, targets.BaseLine, targets.BaseCol), TimeSpan.FromSeconds(30));
                    var s = await client.RequestAsync("workspace/symbol", new { query = targets.WorkspaceQuery }, TimeSpan.FromSeconds(30));
                    if (h.ValueKind == JsonValueKind.Object || ArrayLength(s) > 0)
                    {
                        ready = true;
                        break;
                    }
                }
                catch (TimeoutException)
                {
                }
                await Task.Delay(250);
            }

            coldReadyMs = sw.Elapsed.TotalMilliseconds;
            if (!ready)
                note = "baseline LSP did not return hover or workspace/symbol within 180 s";
            else
            {
                for (var r = 0; r < WarmRounds; r++)
                {
                    var (tH, _) = await TimedRequestAsync(client, "textDocument/hover", PositionParams(baseUri, targets.BaseLine, targets.BaseCol));
                    hoverSamples.Add(tH);

                    var (tI, iResp) = await TimedRequestAsync(client, "textDocument/implementation", PositionParams(baseUri, targets.BaseLine, targets.BaseCol));
                    implSamples.Add(tI);
                    implCount = ArrayLength(iResp);

                    var (tS, sResp) = await TimedRequestAsync(client, "workspace/symbol", new { query = targets.WorkspaceQuery });
                    wsSymSamples.Add(tS);
                    wsSymCount = ArrayLength(sResp);
                }
            }

            (rssMb, peakRssMb) = ReadProcessMemoryMb(client.Pid);
            await client.ShutdownAsync();
        }
        catch (Exception e)
        {
            note = $"baseline LSP failed: {e.Message}";
        }

        return new IdeResult.BaselineLspMeasure(
            name,
            version,
            Math.Round(coldReadyMs, 1),
            LatencyStats.Of(hoverSamples),
            LatencyStats.Of(implSamples),
            implCount,
            LatencyStats.Of(wsSymSamples),
            wsSymCount,
            rssMb,
            peakRssMb,
            supportsCodeLens,
            SupportsHeadDeltaDiagnostics: false,
            note);
    }

    private static async Task<string> TryReadVersionAsync(string binaryPath)
    {
        try
        {
            var r = await Fuse.Dotnet.Processes.ProcessRunner.RunAsync(binaryPath, ["--version"], Path.GetTempPath(), CancellationToken.None);
            return r.ExitCode == 0 ? r.Output.Trim().Split('\n')[0].Trim() : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    private static (double RssMb, double PeakRssMb) ReadProcessMemoryMb(int pid)
    {
        if (!OperatingSystem.IsLinux())
        {
            try
            {
                var p = Process.GetProcessById(pid);
                return (Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1), Math.Round(p.PeakWorkingSet64 / (1024.0 * 1024.0), 1));
            }
            catch
            {
                return (0, 0);
            }
        }

        try
        {
            double rssKb = 0, hwmKb = 0;
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            {
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    rssKb = ParseProcKb(line);
                else if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                    hwmKb = ParseProcKb(line);
            }

            return (Math.Round(rssKb / 1024.0, 1), Math.Round(Math.Max(rssKb, hwmKb) / 1024.0, 1));
        }
        catch
        {
            return (0, 0);
        }
    }

    private static double ParseProcKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && double.TryParse(parts[1], CultureInfo.InvariantCulture, out var kb) ? kb : 0;
    }

    private static void ClearPersistedIndexes(EvalRepo repo)
    {
        var root = RepoRoot.Find(repo.Root);
        if (root is null)
            return;
        foreach (var dir in new[]
        {
            LocalState.GraphDirectory(root.SharedStateDirectory),
            Path.Combine(root.SharedStateDirectory, "ide-type-index"),
            Path.Combine(root.SharedStateDirectory, "ide-symbol-catalog"),
            Path.Combine(root.SharedStateDirectory, "syntax-index"),
        })
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async Task<JsonElement> InitializeAndOpenAsync(
        LspStdioClient client,
        string rootUri,
        string baseUri,
        string baseText,
        string consumerUri,
        string consumerText,
        TimeSpan? timeout = null)
    {
        var init = await client.RequestAsync(
            "initialize",
            new
            {
                processId = Environment.ProcessId,
                rootUri,
                workspaceFolders = new[] { new { uri = rootUri, name = Path.GetFileName(new Uri(rootUri).LocalPath) } },
                capabilities = new
                {
                    textDocument = new
                    {
                        hover = new { contentFormat = HoverContentFormats },
                        codeLens = new { dynamicRegistration = false },
                        semanticTokens = new { requests = new { full = new { delta = true } } },
                        publishDiagnostics = new { relatedInformation = true },
                    },
                    workspace = new { symbol = new { dynamicRegistration = false } },
                    window = new { workDoneProgress = true },
                },
            },
            timeout ?? TimeSpan.FromSeconds(60));
        await client.NotifyAsync("initialized", new { });
        await client.NotifyAsync("textDocument/didOpen", new { textDocument = new { uri = baseUri, languageId = "csharp", version = 1, text = baseText } });
        await client.NotifyAsync("textDocument/didOpen", new { textDocument = new { uri = consumerUri, languageId = "csharp", version = 1, text = consumerText } });
        return init;
    }

    private static async Task WaitUntilReadyAsync(LspStdioClient client, string baseUri, string query, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var lens = await client.RequestAsync("textDocument/codeLens", DocParams(baseUri), TimeSpan.FromSeconds(90));
            var syms = await client.RequestAsync("workspace/symbol", new { query }, TimeSpan.FromSeconds(90));
            if (ArrayLength(lens) > 0 && ArrayLength(syms) > 0)
                return;
            await Task.Delay(200);
        }
    }

    private static async Task<(double Ms, JsonElement Result)> TimedRequestAsync(LspStdioClient client, string method, object @params)
    {
        var sw = Stopwatch.StartNew();
        var result = await client.RequestAsync(method, @params, TimeSpan.FromSeconds(60));
        return (sw.Elapsed.TotalMilliseconds, result);
    }

    private static object PositionParams(string uri, int line, int col) =>
        new { textDocument = new { uri }, position = new { line, character = col } };

    private static object DocParams(string uri) =>
        new { textDocument = new { uri } };

    private static object IncrementalChange(string uri, int version, int startLine, int startCol, int endLine, int endCol, string text) =>
        new
        {
            textDocument = new { uri, version },
            contentChanges = new[]
            {
                new
                {
                    range = new
                    {
                        start = new { line = startLine, character = startCol },
                        end = new { line = endLine, character = endCol },
                    },
                    text,
                },
            },
        };

    private static int ArrayLength(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.GetArrayLength() : 0;

    private static string? TryGetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var p)
        && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    /// <summary>
    ///     Deterministically picks a widely implemented public interface/abstract class as the base target and a
    ///     concrete implementor with a block-bodied method as the consumer/editing target.
    /// </summary>
    private static IdeTargets PickTargets(SolutionInfo solution)
    {
        var baseCandidates = new Dictionary<string, (string File, int Line, int Col, bool IsInterface)>(StringComparer.Ordinal);
        var consumers = new List<(string BaseName, string File, int TypeLine, int TypeCol, int BaseRefLine, int BaseRefCol, int EditLine, int EditCol)>();

        foreach (var file in solution.CodeSources().OrderBy(f => f, StringComparer.Ordinal))
        {
            var text = File.ReadAllText(file);
            var tree = CSharpSyntaxTree.ParseText(text);
            var root = tree.GetRoot();
            foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (decl.Parent is TypeDeclarationSyntax)
                    continue;
                if (!decl.Modifiers.Any(SyntaxKind.PublicKeyword))
                    continue;

                var name = decl.Identifier.Text;
                if (name.Length < 5)
                    continue;

                var isInterface = decl is InterfaceDeclarationSyntax;
                var isAbstract = decl.Modifiers.Any(SyntaxKind.AbstractKeyword);
                if ((isInterface || isAbstract) && !baseCandidates.ContainsKey(name))
                {
                    var span = decl.Identifier.GetLocation().GetLineSpan().StartLinePosition;
                    baseCandidates[name] = (file, span.Line, span.Character, isInterface);
                }

                if (decl is ClassDeclarationSyntax cls && !isAbstract && cls.BaseList is { Types.Count: > 0 })
                {
                    var editMethod = cls.Members.OfType<MethodDeclarationSyntax>()
                        .FirstOrDefault(m => m.Body is { OpenBraceToken.IsMissing: false });
                    if (editMethod?.Body is null)
                        continue;

                    var braceEnd = editMethod.Body.OpenBraceToken.GetLocation().GetLineSpan().EndLinePosition;
                    var typePos = cls.Identifier.GetLocation().GetLineSpan().StartLinePosition;
                    foreach (var bt in cls.BaseList.Types)
                    {
                        var rawBase = bt.Type switch
                        {
                            IdentifierNameSyntax id => id.Identifier,
                            GenericNameSyntax gn => gn.Identifier,
                            QualifiedNameSyntax qn => qn.Right.Identifier,
                            _ => default,
                        };
                        if (rawBase == default)
                            continue;
                        var refPos = rawBase.GetLocation().GetLineSpan().StartLinePosition;
                        consumers.Add((rawBase.Text, file, typePos.Line, typePos.Character, refPos.Line, refPos.Character, braceEnd.Line, braceEnd.Character));
                    }
                }
            }
        }

        // Pick the base type with the most concrete consumers (preferring interfaces/abstract classes in a different file).
        var best = consumers
            .Where(c => baseCandidates.ContainsKey(c.BaseName) && !string.Equals(baseCandidates[c.BaseName].File, c.File, StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.BaseName, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault();

        if (best is not null)
        {
            var b = baseCandidates[best.Key];
            var c = best.OrderBy(x => x.File, StringComparer.Ordinal).First();
            return new IdeTargets(b.File, best.Key, b.Line, b.Col, c.File, c.TypeLine, c.TypeCol, c.BaseRefLine, c.BaseRefCol, c.EditLine, c.EditCol, best.Key);
        }

        // Fallback: any public class with a block-bodied method.
        foreach (var file in solution.CodeSources().OrderBy(f => f, StringComparer.Ordinal))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            var cls = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .FirstOrDefault(c => c.Modifiers.Any(SyntaxKind.PublicKeyword) && c.Members.OfType<MethodDeclarationSyntax>().Any(m => m.Body is not null));
            if (cls is null)
                continue;
            var pos = cls.Identifier.GetLocation().GetLineSpan().StartLinePosition;
            var body = cls.Members.OfType<MethodDeclarationSyntax>().First(m => m.Body is not null).Body!;
            var brace = body.OpenBraceToken.GetLocation().GetLineSpan().EndLinePosition;
            return new IdeTargets(file, cls.Identifier.Text, pos.Line, pos.Character, file, pos.Line, pos.Character, pos.Line, pos.Character, brace.Line, brace.Character, cls.Identifier.Text);
        }

        throw new InvalidOperationException($"no suitable IDE benchmark target found in {solution.Root}");
    }

    private sealed class LspStdioClient : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Stream _stdin;
        private readonly Stream _stdout;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly Channel<(string Uri, string FullText)> _diagnostics = Channel.CreateUnbounded<(string, string)>();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _readLoop;
        private int _nextId;

        private LspStdioClient(Process process)
        {
            _process = process;
            _stdin = process.StandardInput.BaseStream;
            _stdout = process.StandardOutput.BaseStream;
            _readLoop = Task.Run(ReadLoopAsync);
        }

        public int Pid => _process.Id;

        public static LspStdioClient Start(string executable, string[] args, string workingDirectory)
        {
            var psi = new ProcessStartInfo(executable)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            var process = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {executable}");
            // Drain stderr so the child process never blocks on a full stderr pipe.
            _ = Task.Run(async () =>
            {
                try
                {
                    await process.StandardError.ReadToEndAsync();
                }
                catch
                {
                }
            });
            return new LspStdioClient(process);
        }

        public async Task<JsonElement> RequestAsync(string method, object @params, TimeSpan timeout)
        {
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            await SendMessageAsync(new { jsonrpc = "2.0", id, method, @params });
            using var cancel = new CancellationTokenSource(timeout);
            await using var reg = cancel.Token.Register(() => tcs.TrySetException(new TimeoutException($"LSP {method} timed out after {timeout.TotalSeconds:0} s")));
            return await tcs.Task;
        }

        public Task NotifyAsync(string method, object @params) =>
            SendMessageAsync(new { jsonrpc = "2.0", method, @params });

        public void DrainDiagnostics()
        {
            while (_diagnostics.Reader.TryRead(out _))
            {
            }
        }

        public async Task<string?> WaitForDiagnosticAsync(string uri, Func<string, bool> match, TimeSpan timeout)
        {
            using var cancel = new CancellationTokenSource(timeout);
            try
            {
                await foreach (var (dUri, text) in _diagnostics.Reader.ReadAllAsync(cancel.Token))
                {
                    if (string.Equals(dUri, uri, StringComparison.OrdinalIgnoreCase) && match(text))
                        return text;
                }
            }
            catch (OperationCanceledException)
            {
            }

            return null;
        }

        public async Task ShutdownAsync()
        {
            try
            {
                await RequestAsync("shutdown", new { }, TimeSpan.FromSeconds(5));
                await NotifyAsync("exit", new { });
            }
            catch
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            try
            {
                await _readLoop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            _process.Dispose();
            _writeLock.Dispose();
            _cts.Dispose();
        }

        private async Task SendMessageAsync(object payload)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(payload);
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await _writeLock.WaitAsync();
            try
            {
                await _stdin.WriteAsync(header);
                await _stdin.WriteAsync(body);
                await _stdin.FlushAsync();
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var contentLength = await ReadContentLengthAsync(_stdout, _cts.Token);
                    if (contentLength <= 0)
                        break;
                    var buffer = new byte[contentLength];
                    var offset = 0;
                    while (offset < contentLength)
                    {
                        var read = await _stdout.ReadAsync(buffer.AsMemory(offset, contentLength - offset), _cts.Token);
                        if (read == 0)
                            return;
                        offset += read;
                    }

                    using var doc = JsonDocument.Parse(buffer);
                    var root = doc.RootElement;
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var hasMethod = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;

                    if (hasId && hasMethod)
                    {
                        // Server-to-client request (e.g. window/workDoneProgress/create, workspace/configuration): reply cleanly.
                        var reqId = idEl.ValueKind == JsonValueKind.Number ? (object)idEl.GetInt32() : idEl.GetString()!;
                        await SendMessageAsync(new { jsonrpc = "2.0", id = reqId, result = (object?)null });
                    }
                    else if (hasId && !hasMethod && idEl.ValueKind == JsonValueKind.Number)
                    {
                        var id = idEl.GetInt32();
                        if (_pending.TryRemove(id, out var tcs))
                        {
                            if (root.TryGetProperty("result", out var res))
                                tcs.TrySetResult(res.Clone());
                            else
                                tcs.TrySetResult(default);
                        }
                    }
                    else if (hasMethod && methodEl.GetString() == "textDocument/publishDiagnostics" && root.TryGetProperty("params", out var p))
                    {
                        var uri = p.TryGetProperty("uri", out var u) ? u.GetString() ?? "" : "";
                        _diagnostics.Writer.TryWrite((uri, p.GetRawText()));
                    }
                }
            }
            catch
            {
            }
            finally
            {
                foreach (var kv in _pending)
                    kv.Value.TrySetCanceled();
            }
        }

        private static async Task<int> ReadContentLengthAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new List<byte>(128);
            var single = new byte[1];
            while (true)
            {
                var n = await stream.ReadAsync(single, ct);
                if (n == 0)
                    return -1;
                headerBytes.Add(single[0]);
                var c = headerBytes.Count;
                if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    break;
            }

            var text = Encoding.ASCII.GetString(headerBytes.ToArray());
            foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture, out var len))
                    return len;
            }

            return -1;
        }
    }
}
