using System.Buffers;
using System.Text.Json;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
namespace Fuse.Lsp;

/// <summary>
///     Zero-reflection, NativeAOT-clean JSON-RPC 2.0 / LSP 3.17 writer backed by <see cref="Utf8JsonWriter"/>.
/// </summary>
internal sealed class LspResponseWriter
{
    private readonly LspUriMapper _uriMapper;

    public LspResponseWriter(LspUriMapper uriMapper)
    {
        ArgumentNullException.ThrowIfNull(uriMapper);
        _uriMapper = uriMapper;
    }

    internal byte[] WriteResult(JsonElement id, Action<Utf8JsonWriter> writeResult)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        id.WriteTo(writer);
        writer.WritePropertyName("result");
        writeResult(writer);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WriteError(JsonElement id, int code, string message)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        id.WriteTo(writer);
        writer.WriteStartObject("error");
        writer.WriteNumber("code", code);
        writer.WriteString("message", message);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WriteLogMessage(int type, string message)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", "window/logMessage");
        writer.WriteStartObject("params");
        writer.WriteNumber("type", type);
        writer.WriteString("message", message);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WriteWorkDoneProgressCreate(string requestId, string token)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("id", requestId);
        writer.WriteString("method", "window/workDoneProgress/create");
        writer.WriteStartObject("params");
        writer.WriteString("token", token);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WriteCodeLensRefresh(string requestId)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("id", requestId);
        writer.WriteString("method", "workspace/codeLens/refresh");
        writer.WriteNull("params");
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WriteProgressBegin(string token, string title, string? message = null, int? percentage = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", "$/progress");
        writer.WriteStartObject("params");
        writer.WriteString("token", token);
        writer.WriteStartObject("value");
        writer.WriteString("kind", "begin");
        writer.WriteString("title", title);
        writer.WriteBoolean("cancellable", false);
        if (!string.IsNullOrEmpty(message))
            writer.WriteString("message", message);
        if (percentage is { } pct)
            writer.WriteNumber("percentage", Math.Clamp(pct, 0, 100));
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WriteProgressReport(string token, string? message = null, int? percentage = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", "$/progress");
        writer.WriteStartObject("params");
        writer.WriteString("token", token);
        writer.WriteStartObject("value");
        writer.WriteString("kind", "report");
        if (!string.IsNullOrEmpty(message))
            writer.WriteString("message", message);
        if (percentage is { } pct)
            writer.WriteNumber("percentage", Math.Clamp(pct, 0, 100));
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WriteProgressEnd(string token, string? message = null)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", "$/progress");
        writer.WriteStartObject("params");
        writer.WriteString("token", token);
        writer.WriteStartObject("value");
        writer.WriteString("kind", "end");
        if (!string.IsNullOrEmpty(message))
            writer.WriteString("message", message);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal byte[] WritePublishDiagnostics(string filePath, int version, LspDiagnosticItem[] diagnostics)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", "textDocument/publishDiagnostics");
        writer.WriteStartObject("params");
        writer.WriteString("uri", _uriMapper.ToUri(filePath));
        if (version > 0)
            writer.WriteNumber("version", version);
        writer.WriteStartArray("diagnostics");
        foreach (var item in diagnostics)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("range");
            WriteRange(writer, item.Range);
            writer.WriteNumber("severity", item.Severity);
            writer.WriteString("code", item.Code);
            writer.WriteString("source", item.Source);
            writer.WriteString("message", item.Message);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal void WriteInitializeResult(Utf8JsonWriter writer, string productVersion)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("capabilities");

        writer.WriteStartObject("textDocumentSync");
        writer.WriteBoolean("openClose", true);
        writer.WriteNumber("change", 2); // Incremental text sync
        writer.WriteStartObject("save");
        writer.WriteBoolean("includeText", true);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WriteBoolean("definitionProvider", true);
        writer.WriteBoolean("declarationProvider", true);
        writer.WriteBoolean("typeDefinitionProvider", true);
        writer.WriteBoolean("implementationProvider", true);
        writer.WriteBoolean("referencesProvider", true);
        writer.WriteBoolean("hoverProvider", true);
        writer.WriteBoolean("documentSymbolProvider", true);
        writer.WriteBoolean("workspaceSymbolProvider", true);
        writer.WriteBoolean("inlayHintProvider", true);
        writer.WriteBoolean("callHierarchyProvider", true);

        writer.WriteStartObject("codeLensProvider");
        writer.WriteBoolean("resolveProvider", false);
        writer.WriteEndObject();

        writer.WriteStartObject("renameProvider");
        writer.WriteBoolean("prepareProvider", true);
        writer.WriteEndObject();

        writer.WriteBoolean("codeActionProvider", true);

        writer.WriteStartObject("semanticTokensProvider");
        writer.WriteStartObject("legend");
        writer.WriteStartArray("tokenTypes");
        foreach (var tokenType in LspSemanticTokenLegend.TokenTypes)
            writer.WriteStringValue(tokenType);
        writer.WriteEndArray();
        writer.WriteStartArray("tokenModifiers");
        foreach (var modifier in LspSemanticTokenLegend.TokenModifiers)
            writer.WriteStringValue(modifier);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteStartObject("full");
        writer.WriteBoolean("delta", true);
        writer.WriteEndObject();
        writer.WriteBoolean("range", true);
        writer.WriteEndObject();

        writer.WriteEndObject(); // capabilities

        writer.WriteStartObject("serverInfo");
        writer.WriteString("name", "fuse");
        writer.WriteString("version", productVersion);
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    internal void WriteLocations(Utf8JsonWriter writer, LspLocation[] locations)
    {
        writer.WriteStartArray();
        foreach (var loc in locations)
        {
            writer.WriteStartObject();
            writer.WriteString("uri", _uriMapper.ToUri(loc.FilePath));
            writer.WritePropertyName("range");
            WriteRange(writer, loc.Range);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    internal void WriteHover(Utf8JsonWriter writer, LspHoverPayload? hover)
    {
        if (hover is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteStartObject("contents");
        writer.WriteString("kind", "markdown");
        writer.WriteString("value", hover.Markdown);
        writer.WriteEndObject();
        if (hover.Range is not null)
        {
            writer.WritePropertyName("range");
            WriteRange(writer, hover.Range);
        }

        writer.WriteEndObject();
    }

    internal void WriteDocumentSymbols(Utf8JsonWriter writer, LspSymbolItem[] symbols)
    {
        writer.WriteStartArray();
        foreach (var symbol in symbols)
            WriteDocumentSymbol(writer, symbol);
        writer.WriteEndArray();
    }

    internal void WriteWorkspaceSymbols(Utf8JsonWriter writer, LspSymbolItem[] symbols)
    {
        writer.WriteStartArray();
        foreach (var symbol in symbols)
        {
            writer.WriteStartObject();
            writer.WriteString("name", symbol.Name);
            writer.WriteNumber("kind", symbol.Kind);
            if (!string.IsNullOrEmpty(symbol.Detail))
                writer.WriteString("containerName", symbol.Detail);
            writer.WriteStartObject("location");
            writer.WriteString("uri", _uriMapper.ToUri(symbol.FilePath ?? ""));
            writer.WritePropertyName("range");
            WriteRange(writer, symbol.Range);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    internal void WriteSemanticTokens(Utf8JsonWriter writer, int[] data, string? resultId = null)
    {
        writer.WriteStartObject();
        if (!string.IsNullOrEmpty(resultId))
            writer.WriteString("resultId", resultId);
        writer.WriteStartArray("data");
        foreach (var value in data)
            writer.WriteNumberValue(value);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    internal void WriteSemanticTokensDelta(
        Utf8JsonWriter writer,
        string resultId,
        int start,
        int deleteCount,
        ReadOnlySpan<int> insertedData,
        bool hasEdit)
    {
        writer.WriteStartObject();
        writer.WriteString("resultId", resultId);
        writer.WriteStartArray("edits");
        if (hasEdit)
        {
            writer.WriteStartObject();
            writer.WriteNumber("start", start);
            writer.WriteNumber("deleteCount", deleteCount);
            if (insertedData.Length > 0)
            {
                writer.WriteStartArray("data");
                foreach (var value in insertedData)
                    writer.WriteNumberValue(value);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    internal void WriteInlayHints(Utf8JsonWriter writer, LspInlayHintItem[] hints)
    {
        writer.WriteStartArray();
        foreach (var hint in hints)
        {
            writer.WriteStartObject();
            writer.WriteStartObject("position");
            writer.WriteNumber("line", hint.Line);
            writer.WriteNumber("character", hint.Character);
            writer.WriteEndObject();
            writer.WriteString("label", hint.Label);
            writer.WriteNumber("kind", hint.Kind);
            writer.WriteBoolean("paddingLeft", hint.PaddingLeft);
            writer.WriteBoolean("paddingRight", hint.PaddingRight);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    internal void WriteCodeLenses(Utf8JsonWriter writer, LspCodeLensItem[] lenses)
    {
        writer.WriteStartArray();
        foreach (var lens in lenses)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("range");
            WriteRange(writer, lens.Range);
            writer.WriteStartObject("command");
            writer.WriteString("title", lens.Title);
            writer.WriteString("command", lens.Command);
            if (!string.IsNullOrEmpty(lens.Command) && lens.Locations.Length > 0)
            {
                writer.WriteStartArray("arguments");
                writer.WriteStringValue(_uriMapper.ToUri(string.IsNullOrEmpty(lens.FilePath) ? lens.Locations[0].FilePath : lens.FilePath));
                writer.WriteStartObject();
                writer.WriteNumber("line", lens.Range.StartLine);
                writer.WriteNumber("character", lens.Range.StartCharacter);
                writer.WriteEndObject();
                WriteLocations(writer, lens.Locations);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    internal void WriteCallHierarchyPrepare(Utf8JsonWriter writer, LspCallHierarchyNode[] nodes)
    {
        writer.WriteStartArray();
        foreach (var node in nodes)
            WriteCallHierarchyItem(writer, node);
        writer.WriteEndArray();
    }

    internal void WriteCallHierarchyCalls(Utf8JsonWriter writer, LspCallHierarchyNode[] nodes, bool incoming)
    {
        writer.WriteStartArray();
        foreach (var node in nodes)
        {
            writer.WriteStartObject();
            writer.WritePropertyName(incoming ? "from" : "to");
            WriteCallHierarchyItem(writer, node);
            writer.WriteStartArray("fromRanges");
            foreach (var range in node.FromRanges)
                WriteRange(writer, range);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    internal void WritePrepareRename(Utf8JsonWriter writer, LspRenamePayload? payload)
    {
        if (payload?.PrepareRange is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WritePropertyName("range");
        WriteRange(writer, payload.PrepareRange);
        writer.WriteString("placeholder", payload.Placeholder ?? "");
        writer.WriteEndObject();
    }

    internal void WriteWorkspaceEdit(Utf8JsonWriter writer, LspFileEdit[] edits)
    {
        if (edits.Length == 0)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteStartObject("changes");
        foreach (var file in edits)
        {
            writer.WriteStartArray(_uriMapper.ToUri(file.FilePath));
            foreach (var edit in file.Edits)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("range");
                WriteRange(writer, edit.Range);
                writer.WriteString("newText", edit.NewText);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    internal void WriteCodeActions(Utf8JsonWriter writer, LspCodeActionItem[] actions)
    {
        writer.WriteStartArray();
        foreach (var action in actions)
        {
            writer.WriteStartObject();
            writer.WriteString("title", action.Title);
            writer.WriteString("kind", action.Kind);
            writer.WritePropertyName("edit");
            WriteWorkspaceEdit(writer, action.Edits);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private void WriteDocumentSymbol(Utf8JsonWriter writer, LspSymbolItem symbol)
    {
        writer.WriteStartObject();
        writer.WriteString("name", symbol.Name);
        if (!string.IsNullOrEmpty(symbol.Detail))
            writer.WriteString("detail", symbol.Detail);
        writer.WriteNumber("kind", symbol.Kind);
        writer.WritePropertyName("range");
        WriteRange(writer, symbol.Range);
        writer.WritePropertyName("selectionRange");
        WriteRange(writer, symbol.SelectionRange);
        if (symbol.Children.Length > 0)
        {
            writer.WriteStartArray("children");
            foreach (var child in symbol.Children)
                WriteDocumentSymbol(writer, child);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private void WriteCallHierarchyItem(Utf8JsonWriter writer, LspCallHierarchyNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("name", node.Name);
        writer.WriteNumber("kind", node.Kind);
        if (!string.IsNullOrEmpty(node.Detail))
            writer.WriteString("detail", node.Detail);
        writer.WriteString("uri", _uriMapper.ToUri(node.FilePath));
        writer.WritePropertyName("range");
        WriteRange(writer, node.Range);
        writer.WritePropertyName("selectionRange");
        WriteRange(writer, node.SelectionRange);
        writer.WriteString("data", node.SymbolId);
        writer.WriteEndObject();
    }

    private static void WriteRange(Utf8JsonWriter writer, LspRange range)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("start");
        writer.WriteNumber("line", range.StartLine);
        writer.WriteNumber("character", range.StartCharacter);
        writer.WriteEndObject();
        writer.WriteStartObject("end");
        writer.WriteNumber("line", range.EndLine);
        writer.WriteNumber("character", range.EndCharacter);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
