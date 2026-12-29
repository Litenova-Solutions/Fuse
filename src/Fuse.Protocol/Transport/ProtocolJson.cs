using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Check.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
namespace Fuse.Protocol.Transport;

/// <summary>Source-generated serialization for the engine pipe protocol.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(EngineRequest))]
[JsonSerializable(typeof(WatchScope))]
[JsonSerializable(typeof(EngineResponse))]
[JsonSerializable(typeof(DiagnosticRelatedLocation))]
[JsonSerializable(typeof(DiagnosticRelatedLocation[]))]
[JsonSerializable(typeof(ReportedRepairPacket))]
[JsonSerializable(typeof(ReportedSession))]
[JsonSerializable(typeof(ReportedSession[]))]
[JsonSerializable(typeof(JudgeRequest))]
[JsonSerializable(typeof(JudgeReport))]
[JsonSerializable(typeof(GraphReport))]
[JsonSerializable(typeof(GraphReport.CrossStackEdgeEntry), TypeInfoPropertyName = "GraphCrossStackEdgeEntry")]
[JsonSerializable(typeof(GraphReport.CrossStackEdgeEntry[]), TypeInfoPropertyName = "GraphCrossStackEdgeEntryArray")]
[JsonSerializable(typeof(ImpactReport))]
[JsonSerializable(typeof(ImpactReport.CrossStackEdgeEntry), TypeInfoPropertyName = "ImpactCrossStackEdgeEntry")]
[JsonSerializable(typeof(ImpactReport.CrossStackEdgeEntry[]), TypeInfoPropertyName = "ImpactCrossStackEdgeEntryArray")]
[JsonSerializable(typeof(ImpactReport.AssetReferenceEntry), TypeInfoPropertyName = "ImpactAssetReferenceEntry")]
[JsonSerializable(typeof(ImpactReport.AssetReferenceEntry[]), TypeInfoPropertyName = "ImpactAssetReferenceEntryArray")]
[JsonSerializable(typeof(WatchEvent))]
[JsonSerializable(typeof(WatchEvent.CheckUpdated))]
[JsonSerializable(typeof(WatchEvent.SessionUpdated))]
[JsonSerializable(typeof(WatchEvent.GuardViolated))]
[JsonSerializable(typeof(WatchEvent.Reloaded))]
[JsonSerializable(typeof(WatchEvent.Heartbeat))]
[JsonSerializable(typeof(WatchEvent.Waiting))]
[JsonSerializable(typeof(WatchEvent.Gap))]
[JsonSerializable(typeof(WatchEvent.SessionBegan))]
[JsonSerializable(typeof(WatchEvent.SessionEnded))]
[JsonSerializable(typeof(WatchEvent.Line), TypeInfoPropertyName = "WatchEventLine")]
[JsonSerializable(typeof(SessionRegistrationSpec))]
[JsonSerializable(typeof(SessionRegistrationSpec[]))]
[JsonSerializable(typeof(ReportedGuard))]
[JsonSerializable(typeof(ReportedGuard[]))]
[JsonSerializable(typeof(FreezeGuardRequest))]
[JsonSerializable(typeof(OutlineRequest))]
[JsonSerializable(typeof(OutlineReport))]
[JsonSerializable(typeof(OutlinedFile))]
[JsonSerializable(typeof(OutlinedDeclaration))]
[JsonSerializable(typeof(SymbolTargetSpec))]
[JsonSerializable(typeof(SymbolTargetSpec.AtLocation))]
[JsonSerializable(typeof(SymbolTargetSpec.BySymbol))]
[JsonSerializable(typeof(SymbolTargetSpec.ByFile))]
[JsonSerializable(typeof(SymbolRefsRequest))]
[JsonSerializable(typeof(SymbolRefsReport))]
[JsonSerializable(typeof(ReportedSymbolLocation))]
[JsonSerializable(typeof(FindRequest))]
[JsonSerializable(typeof(FindReport))]
[JsonSerializable(typeof(FindReport.FindMatch), TypeInfoPropertyName = "FindReportMatch")]
[JsonSerializable(typeof(FindReport.FindMatch[]), TypeInfoPropertyName = "FindReportMatchArray")]
[JsonSerializable(typeof(SymbolPathRequest))]
[JsonSerializable(typeof(SymbolPathReport))]
[JsonSerializable(typeof(SymbolPathReport.PathEntry), TypeInfoPropertyName = "SymbolPathEntry")]
[JsonSerializable(typeof(SymbolPathReport.PathEntry[]), TypeInfoPropertyName = "SymbolPathEntryArray")]
[JsonSerializable(typeof(SymbolPathReport.PathStep), TypeInfoPropertyName = "SymbolPathStep")]
[JsonSerializable(typeof(SymbolPathReport.PathStep[]), TypeInfoPropertyName = "SymbolPathStepArray")]
[JsonSerializable(typeof(RefactorPlanRequest))]
[JsonSerializable(typeof(RefactorOpSpec))]
[JsonSerializable(typeof(RefactorOpSpec.Rename))]
[JsonSerializable(typeof(RefactorOpSpec.Move))]
[JsonSerializable(typeof(RefactorOpSpec.AdjustNamespaces))]
[JsonSerializable(typeof(RefactorOpSpec.FixUsings))]
[JsonSerializable(typeof(RefactorOpSpec.Batch))]
[JsonSerializable(typeof(RefactorPlanReport))]
[JsonSerializable(typeof(PlannedEdit))]
[JsonSerializable(typeof(PlannedMove))]
[JsonSerializable(typeof(TextSpanEdit))]
[JsonSerializable(typeof(ReportedRefactorConflict))]
[JsonSerializable(typeof(BuildVerifyRequest))]
[JsonSerializable(typeof(BuildVerifyReport))]
[JsonSerializable(typeof(BuildVerifyReport.DiagnosticItem))]
[JsonSerializable(typeof(AutoFixRequest))]
[JsonSerializable(typeof(BriefRequest))]
[JsonSerializable(typeof(BriefReport))]
[JsonSerializable(typeof(BriefReport.SymbolEntry))]
[JsonSerializable(typeof(BriefReport.TestFixtureEntry))]
[JsonSerializable(typeof(PartitionRequest))]
[JsonSerializable(typeof(PartitionReport))]
[JsonSerializable(typeof(PartitionReport.WaveEntry))]
[JsonSerializable(typeof(PartitionReport.SliceEntry))]
[JsonSerializable(typeof(PlanReport))]
[JsonSerializable(typeof(PlanReport.SliceEntry), TypeInfoPropertyName = "PlanSliceEntry")]
[JsonSerializable(typeof(PlanReport.SliceEntry[]), TypeInfoPropertyName = "PlanSliceEntryArray")]
[JsonSerializable(typeof(PlanReport.CutEdgeEntry))]
[JsonSerializable(typeof(PlanReport.CutEdgeEntry[]))]
[JsonSerializable(typeof(PlanReport.ClaimEntry))]
[JsonSerializable(typeof(JudgeBisectReport))]
[JsonSerializable(typeof(LspRange))]
[JsonSerializable(typeof(LspLocation))]
[JsonSerializable(typeof(LspLocation[]))]
[JsonSerializable(typeof(LspDiagnosticItem))]
[JsonSerializable(typeof(LspDiagnosticItem[]))]
[JsonSerializable(typeof(LspSymbolItem))]
[JsonSerializable(typeof(LspSymbolItem[]))]
[JsonSerializable(typeof(LspInlayHintItem))]
[JsonSerializable(typeof(LspInlayHintItem[]))]
[JsonSerializable(typeof(LspCodeLensItem))]
[JsonSerializable(typeof(LspCodeLensItem[]))]
[JsonSerializable(typeof(LspCallHierarchyNode))]
[JsonSerializable(typeof(LspCallHierarchyNode[]))]
[JsonSerializable(typeof(LspTextEdit))]
[JsonSerializable(typeof(LspTextEdit[]))]
[JsonSerializable(typeof(LspFileEdit))]
[JsonSerializable(typeof(LspFileEdit[]))]
[JsonSerializable(typeof(LspCodeActionItem))]
[JsonSerializable(typeof(LspCodeActionItem[]))]
[JsonSerializable(typeof(LspHoverPayload))]
[JsonSerializable(typeof(LspRenamePayload))]
internal sealed partial class ProtocolJson : JsonSerializerContext
{
    private static readonly string BuildIdProperty = JsonNamingPolicy.CamelCase.ConvertName(nameof(Fuse.Protocol.Requests.EngineRequest.BuildId));

    private static readonly byte[] BuildIdPropertyUtf8 = Encoding.UTF8.GetBytes(BuildIdProperty);

    public static string Serialize(EngineRequest request) => JsonSerializer.Serialize(request, Default.EngineRequest);

    public static string Serialize(EngineResponse response) => JsonSerializer.Serialize(response, Default.EngineResponse);

    /// <summary>Serializes <paramref name="request"/> directly into UTF-8 bytes without an intermediate string allocation.</summary>
    public static void Serialize(IBufferWriter<byte> writer, EngineRequest request)
    {
        using var json = new Utf8JsonWriter(writer);
        JsonSerializer.Serialize(json, request, Default.EngineRequest);
    }

    /// <summary>Serializes <paramref name="response"/> directly into UTF-8 bytes without an intermediate string allocation.</summary>
    public static void Serialize(IBufferWriter<byte> writer, EngineResponse response)
    {
        using var json = new Utf8JsonWriter(writer);
        JsonSerializer.Serialize(json, response, Default.EngineResponse);
    }

    /// <summary>
    ///     The build id a request line carries, read in a single pass with <see cref="Utf8JsonReader"/> without reading
    ///     the request's case, so an engine can answer <see cref="EngineResponse.Restart"/> to a request whose case its
    ///     own build does not have. Null when the line is a JSON object without a build id.
    /// </summary>
    /// <exception cref="JsonException">The line is not a valid JSON object.</exception>
    public static string? ReadBuildId(string line) => ReadBuildId(Encoding.UTF8.GetBytes(line));

    /// <summary>Single-pass UTF-8 extraction of <c>buildId</c> from a JSON object without building a DOM.</summary>
    /// <exception cref="JsonException">The payload is not a JSON object.</exception>
    public static string? ReadBuildId(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("an engine request is a JSON object");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return null;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("an engine request is a JSON object");
            var isBuildId = reader.ValueTextEquals(BuildIdPropertyUtf8);
            if (!reader.Read())
                throw new JsonException("an engine request is truncated");
            if (isBuildId)
                return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            reader.Skip();
        }

        throw new JsonException("an engine request is truncated");
    }

    /// <summary>Reads a request of this build. Its case property has to come first, as <see cref="Serialize(EngineRequest)"/> writes it.</summary>
    public static EngineRequest? ReadRequest(string line) => JsonSerializer.Deserialize(line, Default.EngineRequest);

    /// <summary>Reads a request directly from UTF-8 bytes.</summary>
    public static EngineRequest? ReadRequest(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize(utf8, Default.EngineRequest);

    /// <summary>Reads a response. Its case property has to come first, as <see cref="Serialize(EngineResponse)"/> writes it.</summary>
    public static EngineResponse? ReadResponse(string line) => JsonSerializer.Deserialize(line, Default.EngineResponse);

    /// <summary>Reads a response directly from UTF-8 bytes.</summary>
    public static EngineResponse? ReadResponse(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize(utf8, Default.EngineResponse);
}
