namespace Fuse.Protocol.Swarm;

/// <summary>Result of engine-coordinated build verification (<see cref="BuildVerifyRequest"/>).</summary>
/// <param name="Eligible">True when the engine verified the build; false when the client should fall back to local MSBuild.</param>
/// <param name="Mode">Verification mode: <c>roslyn-virtual</c>, <c>coalesced-msbuild</c>, or <c>fallback</c>.</param>
/// <param name="Succeeded">True when the verified build exited cleanly with zero errors.</param>
/// <param name="ElapsedMs">Elapsed verification time in milliseconds.</param>
/// <param name="FallbackReason">Why the engine declined to answer directly, or empty when <paramref name="Eligible"/> is true.</param>
/// <param name="TreeHash">Working-tree stamp at verification time, or null.</param>
/// <param name="TreeFiles">Number of changed files covered by <paramref name="TreeHash"/>.</param>
/// <param name="WarningCount">Total warning count found across verified projects.</param>
/// <param name="UpstreamDeclarationsUnchanged">True when every upstream project reference outside the target leaf projects declares the same surface as HEAD and has valid outputs on disk.</param>
/// <param name="Errors">Compiler and analyzer errors found.</param>
/// <param name="Warnings">Listed warnings when requested.</param>
internal sealed record BuildVerifyReport(
    bool Eligible,
    string Mode,
    bool Succeeded,
    long ElapsedMs,
    string FallbackReason = "",
    string? TreeHash = null,
    int TreeFiles = 0,
    int WarningCount = 0,
    bool UpstreamDeclarationsUnchanged = false,
    BuildVerifyReport.DiagnosticItem[]? Errors = null,
    BuildVerifyReport.DiagnosticItem[]? Warnings = null)
{
    /// <summary>Verification mode string.</summary>
    public string Mode { get; init; } = Mode ?? "";

    /// <summary>Fallback reason, or empty.</summary>
    public string FallbackReason { get; init; } = FallbackReason ?? "";

    /// <summary>Compiler and analyzer errors found.</summary>
    public DiagnosticItem[] Errors { get; init; } = Errors ?? [];

    /// <summary>Compiler and analyzer warnings listed when requested.</summary>
    public DiagnosticItem[] Warnings { get; init; } = Warnings ?? [];

    /// <summary>One build error or warning diagnostic.</summary>
    /// <param name="File">Repository-relative file path.</param>
    /// <param name="Line">One-based line number.</param>
    /// <param name="Column">One-based column number.</param>
    /// <param name="Code">Diagnostic id such as <c>CS1061</c>.</param>
    /// <param name="Message">Diagnostic text.</param>
    /// <param name="Project">Owning project name, or empty.</param>
    public sealed record DiagnosticItem(
        string File,
        int Line,
        int Column,
        string Code,
        string Message,
        string Project = "")
    {
        /// <summary>Repository-relative file path.</summary>
        public string File { get; init; } = File ?? "";

        /// <summary>Diagnostic id.</summary>
        public string Code { get; init; } = Code ?? "";

        /// <summary>Diagnostic message text.</summary>
        public string Message { get; init; } = Message ?? "";

        /// <summary>Owning project name.</summary>
        public string Project { get; init; } = Project ?? "";
    }
}
