namespace Fuse.Protocol.Swarm;

/// <summary>Input for <c>fuse brief</c>: builds a token-budgeted, compiler-distilled context pack for a worker slice.</summary>
/// <param name="Paths">Files, directories, or glob patterns owned by the worker slice.</param>
/// <param name="BudgetBytes">Maximum output byte budget (2,048 to 131,072; default 16,384).</param>
internal sealed record BriefRequest(
    string[] Paths,
    int BudgetBytes = 16384)
{
    /// <summary>Slice path specifications.</summary>
    public string[] Paths { get; init; } = Paths ?? [];
}
