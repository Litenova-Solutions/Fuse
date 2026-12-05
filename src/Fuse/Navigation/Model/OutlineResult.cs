namespace Fuse.Navigation.Model;

/// <summary>Domain result of a syntax-only C# outline request.</summary>
/// <param name="Mode">Mode used to build the outline.</param>
/// <param name="FileCount">Number of C# files outlined.</param>
/// <param name="TypeCount">Total declared types across all outlined files.</param>
/// <param name="ElapsedMs">Elapsed execution time in milliseconds.</param>
/// <param name="Files">Outlined files sorted by repository-relative path.</param>
internal sealed record OutlineResult(
    OutlineMode Mode,
    int FileCount,
    int TypeCount,
    long ElapsedMs,
    IReadOnlyList<OutlinedFileResult> Files);
