namespace Fuse.Planning.Model;

/// <summary>One disjoint work slice inside a <see cref="CompiledPlan"/>.</summary>
/// <param name="SliceId">Stable slice identifier within the plan (for example, <c>w0-s1</c>).</param>
/// <param name="StableKey">Content-derived deterministic key stable across recompilations of unchanged structure.</param>
/// <param name="Wave">Zero-based wave index (Wave 0 holds shared contracts/DTOs/manifests).</param>
/// <param name="Role">Slice role (<c>contracts</c>, <c>backend</c>, <c>frontend</c>, <c>mixed</c>, or <c>tests</c>).</param>
/// <param name="Cost">Estimated work weight derived from source line counts.</param>
/// <param name="Dependencies">Upstream <c>SliceId</c> values that must land before this slice becomes ready.</param>
/// <param name="OwnedFiles">Exact repository-relative paths owned by this slice.</param>
/// <param name="CompressedPatterns">Directory-compressed glob patterns (at most 256) matching <paramref name="OwnedFiles"/> without claiming unowned siblings.</param>
/// <param name="Projects">Owning .NET project names or frontend package names.</param>
internal sealed record PlannedSlice(
    string SliceId,
    string StableKey,
    int Wave,
    string Role,
    int Cost,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> OwnedFiles,
    IReadOnlyList<string> CompressedPatterns,
    IReadOnlyList<string> Projects);
