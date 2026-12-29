using System.Text.Json.Serialization;
using Fuse.Failures;
using Fuse.Protocol.Check;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Testing;
namespace Fuse.Protocol.Analysis;

/// <summary>
///     The engine's answer to one <see cref="EngineRequest"/>. The JSON names the case in a <c>status</c> property,
///     written first, which System.Text.Json reads to choose the record to create.
/// </summary>
/// <remarks>
///     <see cref="Restart"/> is written <c>{"status":"Restart"}</c>, as an engine of an earlier build writes it too, so a
///     client reads a Restart from an engine of any build. It has to stay that way: it is how a client learns that it
///     must replace the engine.
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "status")]
[JsonDerivedType(typeof(Acknowledged), nameof(Acknowledged))]
[JsonDerivedType(typeof(CheckAnswered), nameof(CheckAnswered))]
[JsonDerivedType(typeof(PlanAnswered), nameof(PlanAnswered))]
[JsonDerivedType(typeof(Unanswered), nameof(Unanswered))]
[JsonDerivedType(typeof(Restart), nameof(Restart))]
[JsonDerivedType(typeof(ChangedBuildAnswered), nameof(ChangedBuildAnswered))]
[JsonDerivedType(typeof(StatusAnswered), nameof(StatusAnswered))]
[JsonDerivedType(typeof(Busy), nameof(Busy))]
[JsonDerivedType(typeof(MemoryYielded), nameof(MemoryYielded))]
[JsonDerivedType(typeof(JudgeAnswered), nameof(JudgeAnswered))]
[JsonDerivedType(typeof(GraphAnswered), nameof(GraphAnswered))]
[JsonDerivedType(typeof(ImpactAnswered), nameof(ImpactAnswered))]
[JsonDerivedType(typeof(WatchEventPushed), nameof(WatchEventPushed))]
[JsonDerivedType(typeof(OutlineAnswered), nameof(OutlineAnswered))]
[JsonDerivedType(typeof(SymbolRefsAnswered), nameof(SymbolRefsAnswered))]
[JsonDerivedType(typeof(FindAnswered), nameof(FindAnswered))]
[JsonDerivedType(typeof(SymbolPathAnswered), nameof(SymbolPathAnswered))]
[JsonDerivedType(typeof(RefactorPlanned), nameof(RefactorPlanned))]
[JsonDerivedType(typeof(BuildVerified), nameof(BuildVerified))]
[JsonDerivedType(typeof(BriefAnswered), nameof(BriefAnswered))]
[JsonDerivedType(typeof(PartitionAnswered), nameof(PartitionAnswered))]
[JsonDerivedType(typeof(GuardsListed), nameof(GuardsListed))]
[JsonDerivedType(typeof(PlanReportAnswered), nameof(PlanReportAnswered))]
[JsonDerivedType(typeof(LspDiagnosticsAnswered), nameof(LspDiagnosticsAnswered))]
[JsonDerivedType(typeof(LspLocationsAnswered), nameof(LspLocationsAnswered))]
[JsonDerivedType(typeof(LspHoverAnswered), nameof(LspHoverAnswered))]
[JsonDerivedType(typeof(LspSymbolsAnswered), nameof(LspSymbolsAnswered))]
[JsonDerivedType(typeof(LspSemanticTokensAnswered), nameof(LspSemanticTokensAnswered))]
[JsonDerivedType(typeof(LspInlayHintsAnswered), nameof(LspInlayHintsAnswered))]
[JsonDerivedType(typeof(LspCodeLensesAnswered), nameof(LspCodeLensesAnswered))]
[JsonDerivedType(typeof(LspCallHierarchyAnswered), nameof(LspCallHierarchyAnswered))]
[JsonDerivedType(typeof(LspRenameAnswered), nameof(LspRenameAnswered))]
[JsonDerivedType(typeof(LspCodeActionsAnswered), nameof(LspCodeActionsAnswered))]
internal abstract record EngineResponse
{
    private EngineResponse()
    {
    }

    /// <summary>
    ///     Echo of the caller's <see cref="EngineRequest.RequestId"/> when present, omitted on the wire when null so
    ///     <see cref="Restart"/> keeps the exact minimal <c>{"status":"Restart"}</c> shape.
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>The answer to <see cref="EngineRequest.Ping"/>, <see cref="EngineRequest.ShutDown"/> and the session requests.</summary>
    public sealed record Acknowledged : EngineResponse;

    /// <summary>The answer to a check: the errors the changes introduced and what the check covered.</summary>
    public sealed record CheckAnswered(CheckReport Report) : EngineResponse;

    /// <summary>The answer to a plan request: the runs to start and the summary to print.</summary>
    public sealed record PlanAnswered(TestPlan Plan) : EngineResponse;

    /// <summary>Fuse could not answer. The client prints the message and exits with code 2.</summary>
    /// <param name="Code">Why, as a code a surface can act on: a hook reports <see cref="ErrorCode.RestoreNeeded"/> and stays silent on the rest.</param>
    /// <param name="Message">One line that names the command to run next, where there is one.</param>
    public sealed record Unanswered(ErrorCode Code, string Message) : EngineResponse
    {
        /// <summary>True when the failure was transient (for example, a truncated EOF or brief pipe drop) and the client may retry safely.</summary>
        public bool Retryable { get; init; }
    }

    /// <summary>The engine is from another build and is exiting. The client starts an engine of its own build and sends the request again.</summary>
    public sealed record Restart : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.PlanChangedBuild"/>: the projects to build and the tree they were planned from.</summary>
    public sealed record ChangedBuildAnswered(ChangedBuildPlan Plan) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.Status"/>: the engine and the tree it watches.</summary>
    public sealed record StatusAnswered(EngineStatus Engine) : EngineResponse;

    /// <summary>The engine is busy and the request did not start: its queue position and how long the scheduler estimates before a reader takes it.</summary>
    /// <param name="Position">How many requests will start before this one, counting the next reader as 1.</param>
    /// <param name="EstimatedWaitMs">The estimated wait before a reader takes the request, in milliseconds.</param>
    public sealed record Busy(int Position, long EstimatedWaitMs) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.YieldMemory"/>: how many bytes were reclaimed by shedding and compacting GC.</summary>
    /// <param name="ReclaimedBytes">Working set reduction in bytes (0 or positive).</param>
    /// <param name="WorkingSetAfterBytes">Engine process working set after GC in bytes.</param>
    public sealed record MemoryYielded(long ReclaimedBytes, long WorkingSetAfterBytes) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.Judge"/>: ranked evaluation verdicts and conflicts.</summary>
    public sealed record JudgeAnswered(JudgeReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.Graph"/>: project DAG, clusters, and test ownership.</summary>
    public sealed record GraphAnswered(GraphReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.Impact"/>: owning and affected projects, files, and tests.</summary>
    public sealed record ImpactAnswered(ImpactReport Report) : EngineResponse;

    /// <summary>One pushed event on a <see cref="EngineRequest.WatchStream"/> pipe connection.</summary>
    public sealed record WatchEventPushed(WatchEvent Event) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.Outline"/>: outlined C# files and declarations.</summary>
    public sealed record OutlineAnswered(OutlineReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.SymbolRefs"/>: definitions, implementations, and references.</summary>
    public sealed record SymbolRefsAnswered(SymbolRefsReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.Find"/>: ranked syntax-only symbol matches.</summary>
    public sealed record FindAnswered(FindReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.SymbolPath"/>: shortest directed call and dependency paths.</summary>
    public sealed record SymbolPathAnswered(SymbolPathReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.PlanRefactor"/> and <see cref="EngineRequest.PlanAutoFix"/>: verified refactoring or auto-fix plan.</summary>
    public sealed record RefactorPlanned(RefactorPlanReport Plan) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.VerifyBuild"/>: virtual Roslyn or coalesced MSBuild verification result.</summary>
    public sealed record BuildVerified(BuildVerifyReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.ContextBrief"/>: compiler-distilled context pack for a worker slice.</summary>
    public sealed record BriefAnswered(BriefReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.Partition"/>: conflict-free worker slice and wave partition plan.</summary>
    public sealed record PartitionAnswered(PartitionReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.ListGuards"/>: all active frozen contract surface guards.</summary>
    public sealed record GuardsListed(ReportedGuard[] Guards) : EngineResponse;

    /// <summary>The answer to <c>EngineRequest.Plan*</c> operations: compiled plan, validation, status, claim, or land summary.</summary>
    public sealed record PlanReportAnswered(PlanReport Report) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspSyncDocument"/>: current diagnostics for the open document.</summary>
    public sealed record LspDiagnosticsAnswered(LspDiagnosticItem[] Diagnostics) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspLocations"/>: resolved source or decompiled navigation targets.</summary>
    public sealed record LspLocationsAnswered(LspLocation[] Locations) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspHover"/>: Markdown hover card, or null when no symbol sits at the cursor.</summary>
    public sealed record LspHoverAnswered(LspHoverPayload? Hover) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspDocumentSymbol"/> and <see cref="EngineRequest.LspWorkspaceSymbol"/>.</summary>
    public sealed record LspSymbolsAnswered(LspSymbolItem[] Symbols) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspSemanticTokens"/>: LSP 3.17 delta-encoded semantic token data.</summary>
    public sealed record LspSemanticTokensAnswered(int[] Data) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspInlayHints"/>: inferred types and parameter-name hints.</summary>
    public sealed record LspInlayHintsAnswered(LspInlayHintItem[] Hints) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspCodeLens"/>: implementation, reference, and frontend-caller counts.</summary>
    public sealed record LspCodeLensesAnswered(LspCodeLensItem[] Lenses) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspCallHierarchy"/>: prepared item, incoming callers, or outgoing callees.</summary>
    public sealed record LspCallHierarchyAnswered(LspCallHierarchyNode[] Nodes) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspRename"/>: prepare range or verified workspace edits.</summary>
    public sealed record LspRenameAnswered(LspRenamePayload? Rename) : EngineResponse;

    /// <summary>The answer to <see cref="EngineRequest.LspCodeAction"/>: verified quick-fix and refactor workspace edits.</summary>
    public sealed record LspCodeActionsAnswered(LspCodeActionItem[] Actions) : EngineResponse;
}
