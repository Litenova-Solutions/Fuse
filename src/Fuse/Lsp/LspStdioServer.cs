using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Fuse.Client;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
namespace Fuse.Lsp;

/// <summary>
///     NativeAOT-clean LSP 3.17 stdio bridge connecting an editor (such as Zed) to Fuse's shared warm
///     <c>Fuse.Engine</c> daemon over <see cref="IEngineTransport"/>. Dispatches read requests concurrently,
///     honors <c>$/cancelRequest</c>, supersedes stale hover/lens/action queries, and orders document syncs per file.
/// </summary>
internal sealed class LspStdioServer : IDisposable
{
    private const int RequestCancelledErrorCode = -32800;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DelayedProgressThreshold = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan EditDiagnosticsDebounce = TimeSpan.FromMilliseconds(80);

    private readonly LspFrameTransport _transport;
    private readonly IEngineTransport _engine;
    private readonly LspUriMapper _uriMapper;
    private readonly LspResponseWriter _writer;
    private readonly string _clientId;
    private readonly CancellationTokenSource _sessionCancel = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlightRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _supersedable = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string ResultId, int[] Data)> _lastSemanticTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _docSyncChains = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _docMutationChains = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _docSyncLock = new();
    private readonly ConcurrentDictionary<long, Task> _activeTasks = new();
    private long _taskSequence;
    private long _semanticTokenSequence;
    private RepoRoot? _root;
    private bool _shutdownRequested;
    private bool _supportsWorkDoneProgress;
    private bool _supportsCodeLensRefresh;
    private int _progressSequence;
    private int _refreshSequence;
    private int _disposed;
    private volatile int _warmupActive;
    private Task? _warmupTask;

    public LspStdioServer(
        Stream input,
        Stream output,
        IEngineTransport engine,
        RepoRoot? initialRoot = null,
        string? clientId = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(engine);
        _transport = new LspFrameTransport(input, output);
        _engine = engine;
        _uriMapper = new LspUriMapper();
        _writer = new LspResponseWriter(_uriMapper);
        _root = initialRoot;
        _clientId = string.IsNullOrWhiteSpace(clientId)
            ? "lsp-" + Guid.NewGuid().ToString("N")[..12]
            : clientId;
    }

    internal async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await _transport.ReadMessageAsync(cancellationToken).ConfigureAwait(false);
                if (frame is null)
                    break;
                if (frame.Length == 0)
                    continue;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(frame);
                }
                catch (JsonException)
                {
                    continue;
                }

                string? method;
                bool hasId;
                JsonElement clonedId = default;
                JsonElement clonedParams = default;
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    method = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String
                        ? methodProp.GetString()
                        : null;
                    if (method is null)
                        continue;

                    hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Undefined;
                    if (hasId)
                        clonedId = idProp.Clone();
                    if (root.TryGetProperty("params", out var paramsProp) && paramsProp.ValueKind == JsonValueKind.Object)
                        clonedParams = paramsProp.Clone();
                }

                if (string.Equals(method, "exit", StringComparison.Ordinal))
                    return _shutdownRequested ? 0 : 1;

                if (string.Equals(method, "$/cancelRequest", StringComparison.Ordinal))
                {
                    CancelInFlightRequest(clonedParams);
                    continue;
                }

                if (hasId)
                {
                    if (string.Equals(method, "initialize", StringComparison.Ordinal)
                        || string.Equals(method, "shutdown", StringComparison.Ordinal))
                    {
                        await HandleRequestAsync(clonedId, method, clonedParams, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        DispatchConcurrentRequest(clonedId, method, clonedParams, cancellationToken);
                    }
                }
                else
                {
                    DispatchNotification(method, clonedParams, cancellationToken);
                }
            }
        }
        finally
        {
            await _sessionCancel.CancelAsync().ConfigureAwait(false);
            await DrainActiveTasksAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            if (_warmupTask is not null)
            {
                try
                {
                    await _warmupTask.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Warmup finishes or cancels on shutdown.
                }
            }

            await CleanupOverlayAsync().ConfigureAwait(false);
        }

        return _shutdownRequested ? 0 : 0;
    }

    private void CancelInFlightRequest(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("id", out var idEl))
            return;
        var key = idEl.GetRawText();
        if (_inFlightRequests.TryGetValue(key, out var cts))
            cts.Cancel();
    }

    private void DispatchConcurrentRequest(JsonElement id, string method, JsonElement parameters, CancellationToken sessionToken)
    {
        var idKey = id.GetRawText();
        var requestCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, _sessionCancel.Token);
        _inFlightRequests[idKey] = requestCts;

        var supersedeKey = SupersedeKeyOf(method, parameters);
        if (supersedeKey is not null)
        {
            if (_supersedable.TryGetValue(supersedeKey, out var previous) && !ReferenceEquals(previous, requestCts))
                previous.Cancel();
            _supersedable[supersedeKey] = requestCts;
        }

        var targetPath = ReadTextDocumentPath(parameters);
        TrackBackgroundTask(Task.Run(async () =>
        {
            try
            {
                if (!string.IsNullOrEmpty(targetPath))
                    await WaitForPendingDocumentMutationAsync(targetPath, requestCts.Token).ConfigureAwait(false);
                await HandleRequestAsync(id, method, parameters, requestCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!sessionToken.IsCancellationRequested && !_sessionCancel.IsCancellationRequested)
            {
                try
                {
                    await _transport.WriteMessageAsync(
                        _writer.WriteError(id, RequestCancelledErrorCode, "Request cancelled"),
                        sessionToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Stream already closed.
                }
            }
            finally
            {
                _inFlightRequests.TryRemove(new KeyValuePair<string, CancellationTokenSource>(idKey, requestCts));
                if (supersedeKey is not null)
                    _supersedable.TryRemove(new KeyValuePair<string, CancellationTokenSource>(supersedeKey, requestCts));
                requestCts.Dispose();
            }
        }, CancellationToken.None));
    }

    private void DispatchNotification(string method, JsonElement parameters, CancellationToken sessionToken)
    {
        if (string.Equals(method, "initialized", StringComparison.Ordinal))
        {
            StartWarmupProgress(sessionToken);
            return;
        }

        if (parameters.ValueKind != JsonValueKind.Object)
            return;

        if (method is "textDocument/didOpen" or "textDocument/didChange" or "textDocument/didSave" or "textDocument/didClose")
        {
            var filePath = parameters.TryGetProperty("textDocument", out var doc) && doc.ValueKind == JsonValueKind.Object
                ? _uriMapper.ToFilePath(ReadString(doc, "uri"))
                : "";
            if (string.IsNullOrEmpty(filePath))
                return;

            var isMutation = method is "textDocument/didChange" or "textDocument/didSave" or "textDocument/didClose";
            EnqueueDocumentNotification(filePath, isMutation, ct => HandleNotificationAsync(method, parameters, ct), sessionToken);
            return;
        }

        TrackBackgroundTask(Task.Run(() => HandleNotificationAsync(method, parameters, _sessionCancel.Token), CancellationToken.None));
    }

    private void EnqueueDocumentNotification(
        string filePath,
        bool isMutation,
        Func<CancellationToken, Task> work,
        CancellationToken sessionToken)
    {
        Task next;
        lock (_docSyncLock)
        {
            var previous = _docSyncChains.TryGetValue(filePath, out var existing) ? existing : Task.CompletedTask;
            next = RunChainedAsync(previous, work, sessionToken);
            _docSyncChains[filePath] = next;
            if (isMutation)
                _docMutationChains[filePath] = next;
        }

        TrackBackgroundTask(next);
    }

    private async Task RunChainedAsync(Task previous, Func<CancellationToken, Task> work, CancellationToken sessionToken)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Prior notification failure must not stall subsequent edits.
        }

        if (sessionToken.IsCancellationRequested || _sessionCancel.IsCancellationRequested)
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, _sessionCancel.Token);
        try
        {
            await work(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task WaitForPendingDocumentMutationAsync(string filePath, CancellationToken cancellationToken)
    {
        Task? pending;
        lock (_docSyncLock)
            _docMutationChains.TryGetValue(filePath, out pending);

        if (pending is null || pending.IsCompleted)
            return Task.CompletedTask;

        return pending.WaitAsync(cancellationToken);
    }

    private string? SupersedeKeyOf(string method, JsonElement parameters) => method switch
    {
        "textDocument/hover" => "hover",
        "textDocument/codeAction" => "codeAction",
        "workspace/symbol" => "workspaceSymbol",
        "textDocument/codeLens" => "codeLens|" + ReadTextDocumentPath(parameters),
        "textDocument/semanticTokens/full" or "textDocument/semanticTokens/full/delta" or "textDocument/semanticTokens/range" => "semanticTokens|" + ReadTextDocumentPath(parameters),
        "textDocument/inlayHint" => "inlayHint|" + ReadTextDocumentPath(parameters),
        _ => null,
    };

    private void TrackBackgroundTask(Task task)
    {
        var taskId = Interlocked.Increment(ref _taskSequence);
        _activeTasks[taskId] = task;
        _ = task.ContinueWith(
            t => _activeTasks.TryRemove(new KeyValuePair<long, Task>(taskId, t)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task DrainActiveTasksAsync(TimeSpan timeout)
    {
        var tasks = _activeTasks.Values.ToArray();
        if (tasks.Length == 0)
            return;
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Bounded drain on shutdown or exit.
        }
    }

    private async Task HandleRequestAsync(
        JsonElement id,
        string method,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (method)
            {
                case "initialize":
                    ResolveRootFromInitialize(parameters);
                    _supportsWorkDoneProgress = ClientSupportsWorkDoneProgress(parameters);
                    _supportsCodeLensRefresh = ClientSupportsCodeLensRefresh(parameters);
                    await _transport.WriteMessageAsync(
                        _writer.WriteResult(id, w => _writer.WriteInitializeResult(w, EngineVersion.Product)),
                        cancellationToken).ConfigureAwait(false);
                    await LogInfoAsync(
                        string.Create(CultureInfo.InvariantCulture, $"initialized fuse {EngineVersion.Product} (root={_root?.Path ?? "pending"}, progress={_supportsWorkDoneProgress}, codeLensRefresh={_supportsCodeLensRefresh}, engineLog={(_root is null ? "pending" : Path.Combine(_root.StateDirectory, "engine.log"))})"),
                        cancellationToken).ConfigureAwait(false);
                    return;

                case "shutdown":
                    _shutdownRequested = true;
                    await _sessionCancel.CancelAsync().ConfigureAwait(false);
                    await DrainActiveTasksAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    await CleanupOverlayAsync().ConfigureAwait(false);
                    await _transport.WriteMessageAsync(
                        _writer.WriteResult(id, static w => w.WriteNullValue()),
                        cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/definition":
                    await HandleLocationsAsync(id, "definition", parameters, includeDeclaration: false, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/declaration":
                    await HandleLocationsAsync(id, "declaration", parameters, includeDeclaration: false, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/typeDefinition":
                    await HandleLocationsAsync(id, "typeDefinition", parameters, includeDeclaration: false, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/implementation":
                    await HandleLocationsAsync(id, "implementation", parameters, includeDeclaration: false, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/references":
                    {
                        var includeDecl = parameters.ValueKind == JsonValueKind.Object
                            && parameters.TryGetProperty("context", out var ctx)
                            && ctx.ValueKind == JsonValueKind.Object
                            && ctx.TryGetProperty("includeDeclaration", out var inc)
                            && inc.ValueKind == JsonValueKind.True;
                        await HandleLocationsAsync(id, "references", parameters, includeDecl, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                case "textDocument/hover":
                    await HandleHoverAsync(id, parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/documentSymbol":
                    await HandleDocumentSymbolsAsync(id, parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "workspace/symbol":
                    await HandleWorkspaceSymbolsAsync(id, parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/semanticTokens/full":
                    await HandleSemanticTokensAsync(id, parameters, ranged: false, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/semanticTokens/full/delta":
                    await HandleSemanticTokensDeltaAsync(id, parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/semanticTokens/range":
                    await HandleSemanticTokensAsync(id, parameters, ranged: true, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/inlayHint":
                    await HandleInlayHintsAsync(id, parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/codeLens":
                    await HandleCodeLensAsync(id, parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/prepareCallHierarchy":
                    await HandleCallHierarchyAsync(id, "prepare", parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "callHierarchy/incomingCalls":
                    await HandleCallHierarchyAsync(id, "incoming", parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "callHierarchy/outgoingCalls":
                    await HandleCallHierarchyAsync(id, "outgoing", parameters, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/prepareRename":
                    await HandleRenameAsync(id, parameters, prepareOnly: true, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/rename":
                    await HandleRenameAsync(id, parameters, prepareOnly: false, cancellationToken).ConfigureAwait(false);
                    return;

                case "textDocument/codeAction":
                    await HandleCodeActionAsync(id, parameters, cancellationToken).ConfigureAwait(false);
                    return;

                default:
                    await _transport.WriteMessageAsync(
                        _writer.WriteError(id, -32601, "Method not found: " + method),
                        cancellationToken).ConfigureAwait(false);
                    return;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await LogErrorAsync(method + " failed: " + e.Message, cancellationToken).ConfigureAwait(false);
            await _transport.WriteMessageAsync(
                _writer.WriteError(id, -32603, e.Message),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleNotificationAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (string.Equals(method, "initialized", StringComparison.Ordinal))
        {
            StartWarmupProgress(cancellationToken);
            return;
        }

        if (parameters.ValueKind != JsonValueKind.Object)
            return;

        switch (method)
        {
            case "textDocument/didOpen":
                {
                    if (!parameters.TryGetProperty("textDocument", out var doc) || doc.ValueKind != JsonValueKind.Object)
                        return;
                    var filePath = _uriMapper.ToFilePath(ReadString(doc, "uri"));
                    var text = ReadString(doc, "text");
                    var version = ReadInt(doc, "version");
                    await SyncOverlayOnlyAsync(filePath, "open", text, version, changes: null, cancellationToken).ConfigureAwait(false);
                    ScheduleDiagnostics(filePath, version, debounce: TimeSpan.Zero);
                    break;
                }

            case "textDocument/didChange":
                {
                    if (!parameters.TryGetProperty("textDocument", out var doc) || doc.ValueKind != JsonValueKind.Object)
                        return;
                    var filePath = _uriMapper.ToFilePath(ReadString(doc, "uri"));
                    var version = ReadInt(doc, "version");
                    string? fullText = null;
                    List<LspTextEdit>? incremental = null;
                    if (parameters.TryGetProperty("contentChanges", out var changesEl) && changesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var change in changesEl.EnumerateArray())
                        {
                            if (change.ValueKind != JsonValueKind.Object)
                                continue;
                            var changeText = change.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
                                ? textEl.GetString() ?? ""
                                : "";
                            if (change.TryGetProperty("range", out var rangeEl) && rangeEl.ValueKind == JsonValueKind.Object)
                            {
                                incremental ??= [];
                                incremental.Add(new LspTextEdit
                                {
                                    Range = ReadRange(rangeEl),
                                    NewText = changeText,
                                });
                            }
                            else
                            {
                                // Full-document replacement resets any preceding incremental edits in this batch.
                                fullText = changeText;
                                incremental = null;
                            }
                        }
                    }

                    await SyncOverlayOnlyAsync(
                        filePath,
                        "change",
                        fullText,
                        version,
                        incremental is { Count: > 0 } ? [.. incremental] : null,
                        cancellationToken).ConfigureAwait(false);
                    ScheduleDiagnostics(filePath, version, EditDiagnosticsDebounce);
                    break;
                }

            case "textDocument/didSave":
                {
                    if (!parameters.TryGetProperty("textDocument", out var doc) || doc.ValueKind != JsonValueKind.Object)
                        return;
                    var filePath = _uriMapper.ToFilePath(ReadString(doc, "uri"));
                    var text = parameters.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
                        ? textEl.GetString()
                        : null;
                    await SyncOverlayOnlyAsync(filePath, "save", text, 0, changes: null, cancellationToken).ConfigureAwait(false);
                    ScheduleDiagnostics(filePath, 0, debounce: TimeSpan.Zero);
                    break;
                }

            case "textDocument/didClose":
                {
                    if (!parameters.TryGetProperty("textDocument", out var doc) || doc.ValueKind != JsonValueKind.Object)
                        return;
                    var filePath = _uriMapper.ToFilePath(ReadString(doc, "uri"));
                    CancelPendingDiagnostics(filePath);
                    _lastSemanticTokens.TryRemove(filePath, out _);
                    await SyncOverlayOnlyAsync(filePath, "close", null, 0, changes: null, cancellationToken).ConfigureAwait(false);
                    await _transport.WriteMessageAsync(
                        _writer.WritePublishDiagnostics(filePath, version: 0, []),
                        cancellationToken).ConfigureAwait(false);
                    break;
                }
        }
    }

    private async Task SyncOverlayOnlyAsync(
        string filePath,
        string action,
        string? text,
        int version,
        LspTextEdit[]? changes,
        CancellationToken cancellationToken)
    {
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
            return;

        try
        {
            _ = await _engine.SendAsync(
                root,
                new EngineRequest.LspSyncDocument(_clientId, filePath, action, text, version, ComputeDiagnostics: false, Changes: changes),
                RequestTimeout,
                onBusy: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Keep the LSP notification stream alive even if the engine restarts transiently.
        }
    }

    private void CancelPendingDiagnostics(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return;
        if (_pendingDiagnostics.TryRemove(filePath, out var existing))
        {
            existing.Cancel();
            existing.Dispose();
        }
    }

    private void ScheduleDiagnostics(string filePath, int version, TimeSpan debounce)
    {
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
            return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCancel.Token);
        if (_pendingDiagnostics.TryGetValue(filePath, out var previous))
            previous.Cancel();
        _pendingDiagnostics[filePath] = cts;

        TrackBackgroundTask(Task.Run(async () =>
        {
            try
            {
                if (debounce > TimeSpan.Zero)
                    await Task.Delay(debounce, cts.Token).ConfigureAwait(false);

                await WaitForPendingDocumentMutationAsync(filePath, cts.Token).ConfigureAwait(false);

                Task<EngineResponse> SendDiag() => _engine.SendAsync(
                    root,
                    new EngineRequest.LspSyncDocument(_clientId, filePath, "diagnostics", Text: null, version, ComputeDiagnostics: true),
                    RequestTimeout,
                    onBusy: null,
                    cts.Token);

                var response = _warmupActive != 0
                    ? await SendDiag().ConfigureAwait(false)
                    : await RunWithDelayedProgressAsync(
                        "Fuse",
                        "Analyzing " + Path.GetFileName(filePath) + "...",
                        SendDiag,
                        cts.Token).ConfigureAwait(false);
                if (cts.Token.IsCancellationRequested)
                    return;

                var diagnostics = response is EngineResponse.LspDiagnosticsAnswered answered
                    ? answered.Diagnostics
                    : [];
                await _transport.WriteMessageAsync(
                    _writer.WritePublishDiagnostics(filePath, version, diagnostics),
                    cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer edit or session shutdown.
            }
            catch (Exception)
            {
                // Keep the LSP notification stream alive even if the engine restarts transiently.
            }
            finally
            {
                _pendingDiagnostics.TryRemove(new KeyValuePair<string, CancellationTokenSource>(filePath, cts));
                cts.Dispose();
            }
        }, CancellationToken.None));
    }

    private async Task HandleLocationsAsync(JsonElement id, string kind, JsonElement parameters, bool includeDeclaration, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var (filePath, line, character) = ReadTextDocumentPosition(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteLocations(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = await RunWithDelayedProgressAsync(
            "Fuse",
            FormatLocationProgressMessage(kind),
            () => _engine.SendAsync(
                root,
                new EngineRequest.LspLocations(_clientId, kind, filePath, line, character, includeDeclaration),
                RequestTimeout,
                onBusy: null,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var locations = response is EngineResponse.LspLocationsAnswered answered ? answered.Locations : [];
        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteLocations(w, locations)), cancellationToken).ConfigureAwait(false);
        await LogInfoAsync(
            string.Create(CultureInfo.InvariantCulture, $"textDocument/{kind} {Path.GetFileName(filePath)}:{line + 1}:{character + 1} -> {locations.Length} result(s) in {sw.ElapsedMilliseconds} ms"),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleHoverAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var (filePath, line, character) = ReadTextDocumentPosition(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, static w => w.WriteNullValue()), cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspHover(_clientId, filePath, line, character),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        if (response is EngineResponse.Unanswered unanswered)
            await LogErrorAsync($"textDocument/hover refused ({unanswered.Code}): {unanswered.Message}", cancellationToken).ConfigureAwait(false);
        var hover = response is EngineResponse.LspHoverAnswered answered ? answered.Hover : null;
        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteHover(w, hover)), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDocumentSymbolsAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var filePath = ReadTextDocumentPath(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteDocumentSymbols(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspDocumentSymbol(_clientId, filePath),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        var symbols = response is EngineResponse.LspSymbolsAnswered answered ? answered.Symbols : [];
        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteDocumentSymbols(w, symbols)), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleWorkspaceSymbolsAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var query = ReadString(parameters, "query");
        var root = ResolveRoot(null);
        if (root is null)
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteWorkspaceSymbols(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = await RunWithDelayedProgressAsync(
            "Fuse",
            "Searching workspace symbols...",
            () => _engine.SendAsync(
                root,
                new EngineRequest.LspWorkspaceSymbol(query),
                RequestTimeout,
                onBusy: null,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var symbols = response is EngineResponse.LspSymbolsAnswered answered ? answered.Symbols : [];
        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteWorkspaceSymbols(w, symbols)), cancellationToken).ConfigureAwait(false);
        await LogInfoAsync(
            string.Create(CultureInfo.InvariantCulture, $"workspace/symbol \"{query}\" -> {symbols.Length} result(s) in {sw.ElapsedMilliseconds} ms"),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSemanticTokensAsync(JsonElement id, JsonElement parameters, bool ranged, CancellationToken cancellationToken)
    {
        var filePath = ReadTextDocumentPath(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteSemanticTokens(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        int? startLine = null;
        int? endLine = null;
        if (ranged && parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("range", out var rangeEl))
        {
            var range = ReadRange(rangeEl);
            startLine = range.StartLine;
            endLine = range.EndLine;
        }

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspSemanticTokens(_clientId, filePath, startLine, endLine),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        var data = response is EngineResponse.LspSemanticTokensAnswered answered ? answered.Data : [];
        string? resultId = null;
        if (!ranged)
        {
            resultId = Interlocked.Increment(ref _semanticTokenSequence).ToString(CultureInfo.InvariantCulture);
            _lastSemanticTokens[filePath] = (resultId, data);
        }

        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteSemanticTokens(w, data, resultId)), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSemanticTokensDeltaAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var filePath = ReadTextDocumentPath(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteSemanticTokens(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        var previousResultId = ReadString(parameters, "previousResultId");
        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspSemanticTokens(_clientId, filePath, StartLine: null, EndLine: null),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        var nextData = response is EngineResponse.LspSemanticTokensAnswered answered ? answered.Data : [];
        var nextResultId = Interlocked.Increment(ref _semanticTokenSequence).ToString(CultureInfo.InvariantCulture);
        _lastSemanticTokens.TryGetValue(filePath, out var previous);
        _lastSemanticTokens[filePath] = (nextResultId, nextData);

        if (previous.Data is not null
            && !string.IsNullOrEmpty(previousResultId)
            && string.Equals(previous.ResultId, previousResultId, StringComparison.Ordinal))
        {
            var oldData = previous.Data;
            var minLen = Math.Min(oldData.Length, nextData.Length);
            var prefix = 0;
            while (prefix < minLen && oldData[prefix] == nextData[prefix])
                prefix++;

            var suffix = 0;
            var maxSuffix = minLen - prefix;
            while (suffix < maxSuffix && oldData[oldData.Length - 1 - suffix] == nextData[nextData.Length - 1 - suffix])
                suffix++;

            var deleteCount = oldData.Length - prefix - suffix;
            var insertCount = nextData.Length - prefix - suffix;
            var hasEdit = deleteCount > 0 || insertCount > 0;
            await _transport.WriteMessageAsync(
                _writer.WriteResult(id, w => _writer.WriteSemanticTokensDelta(
                    w,
                    nextResultId,
                    prefix,
                    deleteCount,
                    insertCount > 0 ? nextData.AsSpan(prefix, insertCount) : default,
                    hasEdit)),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteSemanticTokens(w, nextData, nextResultId)), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleInlayHintsAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var filePath = ReadTextDocumentPath(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteInlayHints(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        var range = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("range", out var rangeEl)
            ? ReadRange(rangeEl)
            : new LspRange { StartLine = 0, StartCharacter = 0, EndLine = int.MaxValue, EndCharacter = 0 };

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspInlayHints(_clientId, filePath, range.StartLine, range.EndLine),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        var hints = response is EngineResponse.LspInlayHintsAnswered answered ? answered.Hints : [];
        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteInlayHints(w, hints)), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCodeLensAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var filePath = ReadTextDocumentPath(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteCodeLenses(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspCodeLens(_clientId, filePath),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        if (response is EngineResponse.Unanswered unanswered)
            await LogErrorAsync($"textDocument/codeLens refused ({unanswered.Code}): {unanswered.Message}", cancellationToken).ConfigureAwait(false);
        var lenses = response is EngineResponse.LspCodeLensesAnswered answered ? answered.Lenses : [];
        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteCodeLenses(w, lenses)), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCallHierarchyAsync(JsonElement id, string stage, JsonElement parameters, CancellationToken cancellationToken)
    {
        string filePath;
        int line;
        int character;
        string? symbolId = null;

        if (string.Equals(stage, "prepare", StringComparison.Ordinal))
        {
            (filePath, line, character) = ReadTextDocumentPosition(parameters);
        }
        else if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
        {
            filePath = _uriMapper.ToFilePath(ReadString(item, "uri"));
            var sel = item.TryGetProperty("selectionRange", out var selEl) ? ReadRange(selEl)
                : item.TryGetProperty("range", out var rangeEl) ? ReadRange(rangeEl)
                : new LspRange { StartLine = 0, StartCharacter = 0, EndLine = 0, EndCharacter = 0 };
            line = sel.StartLine;
            character = sel.StartCharacter;
            if (item.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.String)
                symbolId = dataEl.GetString();
        }
        else
        {
            filePath = "";
            line = 0;
            character = 0;
        }

        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, static w => { w.WriteStartArray(); w.WriteEndArray(); }), cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspCallHierarchy(_clientId, stage, filePath, line, character, symbolId),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        var nodes = response is EngineResponse.LspCallHierarchyAnswered answered ? answered.Nodes : [];
        if (string.Equals(stage, "prepare", StringComparison.Ordinal))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteCallHierarchyPrepare(w, nodes)), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var incoming = string.Equals(stage, "incoming", StringComparison.Ordinal);
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteCallHierarchyCalls(w, nodes, incoming)), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleRenameAsync(JsonElement id, JsonElement parameters, bool prepareOnly, CancellationToken cancellationToken)
    {
        var (filePath, line, character) = ReadTextDocumentPosition(parameters);
        var newName = prepareOnly ? null : ReadString(parameters, "newName");
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, static w => w.WriteNullValue()), cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspRename(_clientId, filePath, line, character, newName, prepareOnly),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        var payload = response is EngineResponse.LspRenameAnswered answered ? answered.Rename : null;
        if (prepareOnly)
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WritePrepareRename(w, payload)), cancellationToken).ConfigureAwait(false);
        else
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteWorkspaceEdit(w, payload?.Edits ?? [])), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCodeActionAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var filePath = ReadTextDocumentPath(parameters);
        var root = ResolveRoot(filePath);
        if (root is null || string.IsNullOrEmpty(filePath))
        {
            await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteCodeActions(w, [])), cancellationToken).ConfigureAwait(false);
            return;
        }

        var range = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("range", out var rangeEl)
            ? ReadRange(rangeEl)
            : new LspRange { StartLine = 0, StartCharacter = 0, EndLine = 0, EndCharacter = 0 };

        var response = await _engine.SendAsync(
            root,
            new EngineRequest.LspCodeAction(_clientId, filePath, range),
            RequestTimeout,
            onBusy: null,
            cancellationToken).ConfigureAwait(false);
        var actions = response is EngineResponse.LspCodeActionsAnswered answered ? answered.Actions : [];
        await _transport.WriteMessageAsync(_writer.WriteResult(id, w => _writer.WriteCodeActions(w, actions)), cancellationToken).ConfigureAwait(false);
    }

    private void ResolveRootFromInitialize(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            return;

        if (parameters.TryGetProperty("rootUri", out var rootUriEl) && rootUriEl.ValueKind == JsonValueKind.String
            && TrySetRootFromPath(_uriMapper.ToFilePath(rootUriEl.GetString() ?? "")))
            return;

        if (parameters.TryGetProperty("rootPath", out var rootPathEl) && rootPathEl.ValueKind == JsonValueKind.String
            && TrySetRootFromPath(rootPathEl.GetString() ?? ""))
            return;

        if (parameters.TryGetProperty("workspaceFolders", out var foldersEl) && foldersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var folder in foldersEl.EnumerateArray())
            {
                if (folder.ValueKind == JsonValueKind.Object && folder.TryGetProperty("uri", out var uriEl) && uriEl.ValueKind == JsonValueKind.String
                    && TrySetRootFromPath(_uriMapper.ToFilePath(uriEl.GetString() ?? "")))
                    return;
            }
        }
    }

    private bool TrySetRootFromPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var found = RepoRoot.Find(path);
        if (found is null)
            return false;
        _root = found;
        return true;
    }

    private RepoRoot? ResolveRoot(string? filePath)
    {
        if (_root is not null)
            return _root;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir) && RepoRoot.Find(dir) is { } fromFile)
            {
                _root = fromFile;
                return fromFile;
            }
        }

        _root = RepoRoot.Find(Environment.CurrentDirectory);
        return _root;
    }

    private async Task CleanupOverlayAsync()
    {
        if (_root is null)
            return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _engine.SendAsync(
                _root,
                new EngineRequest.LspSyncDocument(_clientId, "", "closeClient"),
                TimeSpan.FromSeconds(2),
                onBusy: null,
                cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort cleanup on shutdown.
        }
    }

    private string ReadTextDocumentPath(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("textDocument", out var doc)
            || doc.ValueKind != JsonValueKind.Object)
            return "";
        return _uriMapper.ToFilePath(ReadString(doc, "uri"));
    }

    private (string FilePath, int Line, int Character) ReadTextDocumentPosition(JsonElement parameters)
    {
        var path = ReadTextDocumentPath(parameters);
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("position", out var pos)
            && pos.ValueKind == JsonValueKind.Object)
            return (path, ReadInt(pos, "line"), ReadInt(pos, "character"));
        return (path, 0, 0);
    }

    private static LspRange ReadRange(JsonElement rangeEl)
    {
        if (rangeEl.ValueKind != JsonValueKind.Object)
            return new LspRange { StartLine = 0, StartCharacter = 0, EndLine = 0, EndCharacter = 0 };
        var hasStart = rangeEl.TryGetProperty("start", out var start) && start.ValueKind == JsonValueKind.Object;
        var hasEnd = rangeEl.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.Object;
        return new LspRange
        {
            StartLine = hasStart ? ReadInt(start, "line") : 0,
            StartCharacter = hasStart ? ReadInt(start, "character") : 0,
            EndLine = hasEnd ? ReadInt(end, "line") : 0,
            EndCharacter = hasEnd ? ReadInt(end, "character") : 0,
        };
    }

    private static string ReadString(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(property, out var el)
        && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";

    private static int ReadInt(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(property, out var el)
        && el.ValueKind == JsonValueKind.Number
        && el.TryGetInt32(out var val)
            ? val
            : 0;

    private void StartWarmupProgress(CancellationToken cancellationToken)
    {
        if (!_supportsWorkDoneProgress || _warmupTask is not null)
            return;

        var root = ResolveRoot(null);
        if (root is null)
            return;

        _warmupActive = 1;
        _warmupTask = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCancel.Token);
            var ct = linked.Token;
            var token = NextProgressToken();
            var started = false;
            var sw = Stopwatch.StartNew();
            var currentPct = 1;
            try
            {
                // Omit message on warmup progress so Zed renders only "Fuse 21%" instead of duplicating
                // the percentage and truncating phase labels in its narrow status bar slot.
                await BeginProgressAsync(token, "Fuse", message: null, percentage: currentPct, ct).ConfigureAwait(false);
                started = true;

                async Task StepSmoothlyToAsync(int targetPct, int totalDurationMs)
                {
                    targetPct = Math.Clamp(targetPct, currentPct, 100);
                    var steps = targetPct - currentPct;
                    if (steps <= 0)
                        return;
                    var delayMs = Math.Clamp(totalDurationMs / steps, 5, 35);
                    while (currentPct < targetPct && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                        currentPct++;
                        await ReportProgressAsync(token, message: null, currentPct, ct).ConfigureAwait(false);
                    }
                }

                // Initial Status waits for solution graph evaluation on a cold start; advance smoothly
                // 1% at a time along an asymptotic curve toward 70% so progress never jumps or stalls.
                var initialStatusTask = _engine.SendAsync(root, new EngineRequest.Status(), RequestTimeout, onBusy: null, ct);
                while (!initialStatusTask.IsCompleted && !ct.IsCancellationRequested)
                {
                    var delay = Task.Delay(50, ct);
                    if (await Task.WhenAny(initialStatusTask, delay).ConfigureAwait(false) == initialStatusTask)
                        break;
                    var elapsedSec = sw.Elapsed.TotalSeconds;
                    var curveTarget = Math.Clamp(1 + (int)Math.Floor(69.0 * (1.0 - Math.Exp(-elapsedSec / 2.2))), 1, 70);
                    if (curveTarget > currentPct)
                    {
                        currentPct++;
                        await ReportProgressAsync(token, message: null, currentPct, ct).ConfigureAwait(false);
                    }
                }

                var response = await initialStatusTask.ConfigureAwait(false);
                if (response is EngineResponse.StatusAnswered { Engine: var status })
                {
                    var lastLoaded = status.ProjectsLoaded;
                    var totalProjects = status.ProjectsEvaluated;
                    if (totalProjects > 0)
                    {
                        var pct = ComputeWarmupPercentage(lastLoaded, totalProjects, currentPct);
                        await StepSmoothlyToAsync(pct, totalDurationMs: 120).ConfigureAwait(false);

                        // Poll while background project loading is actively advancing; stop immediately if
                        // the workspace is already idle (for example a clean repo awaiting first file open).
                        var idlePolls = 0;
                        var pollDeadline = sw.Elapsed + TimeSpan.FromSeconds(20);
                        while (lastLoaded < totalProjects && sw.Elapsed < pollDeadline && !ct.IsCancellationRequested)
                        {
                            await Task.Delay(250, ct).ConfigureAwait(false);
                            var pollResponse = await _engine.SendAsync(root, new EngineRequest.Status(), RequestTimeout, onBusy: null, ct).ConfigureAwait(false);
                            if (pollResponse is not EngineResponse.StatusAnswered { Engine: var polled })
                                break;

                            totalProjects = Math.Max(totalProjects, polled.ProjectsEvaluated);
                            if (polled.ProjectsLoaded > lastLoaded)
                            {
                                lastLoaded = polled.ProjectsLoaded;
                                idlePolls = 0;
                                var updatedPct = ComputeWarmupPercentage(lastLoaded, totalProjects, currentPct);
                                await StepSmoothlyToAsync(updatedPct, totalDurationMs: 160).ConfigureAwait(false);
                            }
                            else if (polled.GateHolder is not null)
                            {
                                idlePolls = 0;
                                if (currentPct < 95)
                                {
                                    currentPct++;
                                    await ReportProgressAsync(token, message: null, currentPct, ct).ConfigureAwait(false);
                                }
                            }
                            else if (++idlePolls >= 2)
                            {
                                break;
                            }

                            status = polled;
                        }
                    }

                    await StepSmoothlyToAsync(100, totalDurationMs: 300).ConfigureAwait(false);
                    await LogInfoAsync(
                        string.Create(CultureInfo.InvariantCulture, $"workspace ready in {sw.ElapsedMilliseconds} ms ({status.ProjectsEvaluated} projects evaluated, {status.ProjectsLoaded} loaded)"),
                        ct).ConfigureAwait(false);
                }
                else
                {
                    await StepSmoothlyToAsync(100, totalDurationMs: 250).ConfigureAwait(false);
                }

                await EndProgressAsync(token, message: null, ct).ConfigureAwait(false);
                if (_supportsCodeLensRefresh)
                    await RequestCodeLensRefreshAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (started)
            {
                try
                {
                    await EndProgressAsync(token, message: null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Stream already closed.
                }
            }
            catch (Exception)
            {
                // Best-effort warmup indicator.
            }
            finally
            {
                _warmupActive = 0;
            }
        }, CancellationToken.None);
    }

    private static int ComputeWarmupPercentage(int loaded, int total, int floor)
    {
        if (total <= 0)
            return Math.Max(floor, 95);
        var ratio = Math.Clamp((double)loaded / total, 0.0, 1.0);
        return Math.Clamp(Math.Max(floor, 25 + (int)Math.Round(70.0 * ratio)), 25, 95);
    }

    private static string FormatLocationProgressMessage(string kind)
    {
        if (string.Equals(kind, "implementation", StringComparison.OrdinalIgnoreCase))
            return "Finding derived types & implementations...";
        if (string.Equals(kind, "declaration", StringComparison.OrdinalIgnoreCase))
            return "Finding base symbols...";
        if (string.Equals(kind, "references", StringComparison.OrdinalIgnoreCase))
            return "Finding references...";
        if (string.Equals(kind, "typedefinition", StringComparison.OrdinalIgnoreCase))
            return "Finding type definition...";
        return "Finding definition...";
    }

    private async Task<T> RunWithDelayedProgressAsync<T>(
        string title,
        string message,
        Func<Task<T>> operation,
        CancellationToken cancellationToken)
    {
        if (!_supportsWorkDoneProgress)
            return await operation().ConfigureAwait(false);

        var opTask = operation();
        var delayTask = Task.Delay(DelayedProgressThreshold, cancellationToken);
        var first = await Task.WhenAny(opTask, delayTask).ConfigureAwait(false);
        if (first == opTask)
            return await opTask.ConfigureAwait(false);

        var token = NextProgressToken();
        var begun = false;
        try
        {
            await BeginProgressAsync(token, title, message, percentage: null, cancellationToken).ConfigureAwait(false);
            begun = true;
            return await opTask.ConfigureAwait(false);
        }
        finally
        {
            if (begun)
            {
                try
                {
                    await EndProgressAsync(token, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Stream closed.
                }
            }
        }
    }

    private string NextProgressToken() =>
        string.Create(CultureInfo.InvariantCulture, $"fuse/progress-{Interlocked.Increment(ref _progressSequence)}");

    private async Task BeginProgressAsync(string token, string title, string? message, int? percentage, CancellationToken cancellationToken)
    {
        var reqId = "create-" + token;
        await _transport.WriteMessageAsync(_writer.WriteWorkDoneProgressCreate(reqId, token), cancellationToken).ConfigureAwait(false);
        await _transport.WriteMessageAsync(_writer.WriteProgressBegin(token, title, message, percentage), cancellationToken).ConfigureAwait(false);
    }

    private Task ReportProgressAsync(string token, string? message, int? percentage, CancellationToken cancellationToken) =>
        _transport.WriteMessageAsync(_writer.WriteProgressReport(token, message, percentage), cancellationToken);

    private Task EndProgressAsync(string token, string? message, CancellationToken cancellationToken) =>
        _transport.WriteMessageAsync(_writer.WriteProgressEnd(token, message), cancellationToken);

    private Task RequestCodeLensRefreshAsync(CancellationToken cancellationToken)
    {
        var reqId = string.Create(CultureInfo.InvariantCulture, $"codelens-refresh-{Interlocked.Increment(ref _refreshSequence)}");
        return _transport.WriteMessageAsync(_writer.WriteCodeLensRefresh(reqId), cancellationToken);
    }

    private static bool ClientSupportsWorkDoneProgress(JsonElement initializeParams) =>
        initializeParams.ValueKind == JsonValueKind.Object
        && initializeParams.TryGetProperty("capabilities", out var caps)
        && caps.ValueKind == JsonValueKind.Object
        && caps.TryGetProperty("window", out var window)
        && window.ValueKind == JsonValueKind.Object
        && window.TryGetProperty("workDoneProgress", out var flag)
        && flag.ValueKind == JsonValueKind.True;

    private static bool ClientSupportsCodeLensRefresh(JsonElement initializeParams) =>
        initializeParams.ValueKind == JsonValueKind.Object
        && initializeParams.TryGetProperty("capabilities", out var caps)
        && caps.ValueKind == JsonValueKind.Object
        && caps.TryGetProperty("workspace", out var workspace)
        && workspace.ValueKind == JsonValueKind.Object
        && workspace.TryGetProperty("codeLens", out var codeLens)
        && codeLens.ValueKind == JsonValueKind.Object
        && codeLens.TryGetProperty("refreshSupport", out var flag)
        && flag.ValueKind == JsonValueKind.True;

    private Task LogInfoAsync(string message, CancellationToken cancellationToken) =>
        _transport.WriteMessageAsync(_writer.WriteLogMessage(3, "[fuse] " + message), cancellationToken);

    private Task LogErrorAsync(string message, CancellationToken cancellationToken) =>
        _transport.WriteMessageAsync(_writer.WriteLogMessage(1, "[fuse] " + message), cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _sessionCancel.Cancel();
        _transport.Dispose();
        _sessionCancel.Dispose();
    }
}
