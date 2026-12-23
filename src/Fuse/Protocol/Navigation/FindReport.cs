namespace Fuse.Protocol.Navigation;

/// <summary>Wire answer for <c>fuse find</c>.</summary>
/// <param name="TotalCount">How many declarations matched before the <c>--max</c> cap.</param>
/// <param name="Matches">The ranked matches, capped at <c>--max</c>.</param>
/// <param name="ElapsedMs">Server execution time in milliseconds.</param>
internal sealed record FindReport(int TotalCount, FindReport.FindMatch[] Matches, long ElapsedMs)
{
    /// <summary>The ranked matches, never null after deserialization.</summary>
    public FindReport.FindMatch[] Matches { get; init; } = Matches ?? [];

    /// <summary>One matched declaration.</summary>
    /// <param name="Symbol">The declared type or member name.</param>
    /// <param name="Kind">How it matched: <c>type</c>, <c>derived</c>, or <c>token</c>.</param>
    /// <param name="Path">Repository-relative file path.</param>
    /// <param name="Line">1-based line number, or 1 when the syntax parse could not place it.</param>
    /// <param name="Project">Owning project name when known.</param>
    /// <param name="BaseTypes">Declared base type simple names, or empty.</param>
    public sealed record FindMatch(string Symbol, string Kind, string Path, int Line, string? Project, string[] BaseTypes)
    {
        /// <summary>Declared base type simple names, never null after deserialization.</summary>
        public string[] BaseTypes { get; init; } = BaseTypes ?? [];
    }
}
