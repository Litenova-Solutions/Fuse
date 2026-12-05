namespace Fuse.Protocol.Navigation;

/// <summary>Wire answer for <c>fuse outline</c>.</summary>
/// <param name="TypesOnly">True when rendered in compact type-index mode.</param>
/// <param name="FileCount">How many C# files were outlined.</param>
/// <param name="TypeCount">How many types were outlined across all files.</param>
/// <param name="ElapsedMs">Server execution time in milliseconds.</param>
/// <param name="Files">Outlined files sorted by repository-relative path.</param>
internal sealed record OutlineReport(
    bool TypesOnly,
    int FileCount,
    int TypeCount,
    long ElapsedMs,
    OutlinedFile[] Files)
{
    /// <summary>Outlined files, never null after deserialization.</summary>
    public OutlinedFile[] Files { get; init; } = Files ?? [];
}
