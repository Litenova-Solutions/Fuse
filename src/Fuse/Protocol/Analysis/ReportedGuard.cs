namespace Fuse.Protocol.Analysis;

/// <summary>One frozen contract surface guard returned by <see cref="EngineResponse.GuardsListed"/>.</summary>
/// <param name="Name">The guard name.</param>
/// <param name="Patterns">Repository-relative glob patterns frozen by this guard.</param>
internal sealed record ReportedGuard(string Name, string[] Patterns)
{
    /// <summary>The guard name. A line without it reads as empty.</summary>
    public string Name { get; init; } = Name ?? "";

    /// <summary>The frozen patterns. A line without them reads as empty.</summary>
    public string[] Patterns { get; init; } = Patterns ?? [];
}
