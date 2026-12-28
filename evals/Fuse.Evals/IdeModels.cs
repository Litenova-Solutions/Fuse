namespace Fuse.Evals;

/// <summary>
///     Measurements from the <c>ide</c> eval suite: real stdio LSP 3.17 session latencies, persisted warm-cache
///     restart speed, incremental <c>[introduced]</c> diagnostics on unsaved buffers, shared-engine PID reuse with CLI
///     checks, working-set memory, and optional head-to-head comparison against an external C# language server.
/// </summary>
internal sealed record IdeResult(
    string Suite,
    string Repo,
    string Commit,
    string FuseBuild,
    string DotnetSdk,
    int Projects,
    string TargetFile,
    string TargetSymbol,
    string ConsumerFile,
    double ColdReadyMs,
    double WarmCacheReadyMs,
    LatencyStats Hover,
    LatencyStats CodeLens,
    int CodeLensCount,
    LatencyStats Implementation,
    int ImplementationCount,
    LatencyStats Declaration,
    int DeclarationCount,
    LatencyStats Definition,
    LatencyStats WorkspaceSymbol,
    int WorkspaceSymbolCount,
    LatencyStats SemanticTokensFull,
    LatencyStats SemanticTokensDelta,
    LatencyStats IncrementalDiagnostic,
    bool IntroducedDiagnosticVerified,
    int SharedEnginePid,
    bool CliCheckSharedSamePid,
    double CliCheckWhileLspOpenMs,
    double EngineWorkingSetMb,
    double EnginePeakWorkingSetMb,
    double EngineIdleWorkingSetMb,
    IdeResult.BaselineLspMeasure? BaselineLsp,
    bool TreeCleanAfter,
    IReadOnlyList<string> GateFailures)
{
    /// <summary>Head-to-head comparison against an external C# language server on the exact same repository and target.</summary>
    internal sealed record BaselineLspMeasure(
        string Name,
        string Version,
        double ColdReadyMs,
        LatencyStats Hover,
        LatencyStats Implementation,
        int ImplementationCount,
        LatencyStats WorkspaceSymbol,
        int WorkspaceSymbolCount,
        double WorkingSetMb,
        double PeakWorkingSetMb,
        bool SupportsCodeLens,
        bool SupportsHeadDeltaDiagnostics,
        string? Note);
}
