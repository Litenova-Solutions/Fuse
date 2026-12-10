using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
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
[JsonSerializable(typeof(ReportedRepairPacket))]
[JsonSerializable(typeof(ReportedSession))]
[JsonSerializable(typeof(ReportedSession[]))]
[JsonSerializable(typeof(JudgeRequest))]
[JsonSerializable(typeof(JudgeReport))]
[JsonSerializable(typeof(GraphReport))]
[JsonSerializable(typeof(ImpactReport))]
[JsonSerializable(typeof(WatchEvent))]
[JsonSerializable(typeof(WatchEvent.CheckUpdated))]
[JsonSerializable(typeof(WatchEvent.SessionUpdated))]
[JsonSerializable(typeof(WatchEvent.GuardViolated))]
[JsonSerializable(typeof(WatchEvent.Reloaded))]
[JsonSerializable(typeof(WatchEvent.Heartbeat))]
[JsonSerializable(typeof(WatchEvent.Waiting))]
[JsonSerializable(typeof(WatchEvent.Line), TypeInfoPropertyName = "WatchEventLine")]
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
[JsonSerializable(typeof(JudgeBisectReport))]
internal sealed partial class ProtocolJson : JsonSerializerContext
{
    private static readonly string BuildIdProperty = JsonNamingPolicy.CamelCase.ConvertName(nameof(Fuse.Protocol.Requests.EngineRequest.BuildId));

    public static string Serialize(EngineRequest request) => JsonSerializer.Serialize(request, Default.EngineRequest);

    public static string Serialize(EngineResponse response) => JsonSerializer.Serialize(response, Default.EngineResponse);

    /// <summary>
    ///     The build id a request line carries, read without reading the request's case, so an engine can answer
    ///     <see cref="EngineResponse.Restart"/> to a request whose case its own build does not have. Null when the line is a
    ///     JSON object without a build id, as a request from a build that named it differently is.
    /// </summary>
    /// <exception cref="JsonException">The line is not a JSON object.</exception>
    public static string? ReadBuildId(string line)
    {
        using var document = JsonDocument.Parse(line);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("an engine request is a JSON object");
        return document.RootElement.TryGetProperty(BuildIdProperty, out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
    }

    /// <summary>Reads a request of this build. Its case property has to come first, as <see cref="Serialize(EngineRequest)"/> writes it.</summary>
    public static EngineRequest? ReadRequest(string line) => JsonSerializer.Deserialize(line, Default.EngineRequest);

    /// <summary>Reads a response. Its case property has to come first, as <see cref="Serialize(EngineResponse)"/> writes it.</summary>
    public static EngineResponse? ReadResponse(string line) => JsonSerializer.Deserialize(line, Default.EngineResponse);
}
