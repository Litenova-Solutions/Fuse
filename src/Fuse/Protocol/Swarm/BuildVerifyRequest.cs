namespace Fuse.Protocol.Swarm;

/// <summary>
///     Input for engine-coordinated build verification (<c>fuse build</c>): lets the engine verify C#-only changes
///     directly via warm Roslyn emit or coalesce concurrent MSBuild builds into one traversal invocation.
/// </summary>
/// <param name="Projects">Absolute or repository-relative paths of target <c>.csproj</c> files to verify.</param>
/// <param name="Session">Optional session id of the requesting worker.</param>
/// <param name="IncludeWarnings">True to capture and return compiler and analyzer warnings alongside errors.</param>
/// <param name="ForceMsBuild">True to bypass virtual Roslyn build and request coalesced MSBuild execution.</param>
internal sealed record BuildVerifyRequest(
    string[] Projects,
    string? Session = null,
    bool IncludeWarnings = false,
    bool ForceMsBuild = false)
{
    /// <summary>Target project paths. A line without the list reads as empty.</summary>
    public string[] Projects { get; init; } = Projects ?? [];
}
