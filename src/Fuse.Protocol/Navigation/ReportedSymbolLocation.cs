namespace Fuse.Protocol.Navigation;

/// <summary>One definition, implementation, override, or semantic reference location.</summary>
/// <param name="Path">Repository-relative file path.</param>
/// <param name="Line">1-based line number.</param>
/// <param name="Column">1-based column number.</param>
/// <param name="Project">Owning project name.</param>
/// <param name="Kind">Location kind such as definition, implementation, override, derived, call, read, write, type, base, attribute, using, or cref.</param>
/// <param name="Snippet">Trimmed source line containing the reference.</param>
/// <param name="Depth">Call depth when returned by transitive <c>fuse refs --callers --depth &lt;n&gt;</c>, or null for direct lookups.</param>
/// <param name="CallerSymbol">Enclosing caller symbol display name for transitive caller results, or null when omitted.</param>
internal sealed record ReportedSymbolLocation(
    string Path,
    int Line,
    int Column,
    string Project,
    string Kind,
    string Snippet,
    int? Depth = null,
    string? CallerSymbol = null);
