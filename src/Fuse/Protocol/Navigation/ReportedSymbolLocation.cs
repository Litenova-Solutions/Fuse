namespace Fuse.Protocol.Navigation;

/// <summary>One definition, implementation, override, or semantic reference location.</summary>
/// <param name="Path">Repository-relative file path.</param>
/// <param name="Line">1-based line number.</param>
/// <param name="Column">1-based column number.</param>
/// <param name="Project">Owning project name.</param>
/// <param name="Kind">Location kind such as definition, implementation, override, derived, call, read, write, type, base, attribute, using, or cref.</param>
/// <param name="Snippet">Trimmed source line containing the reference.</param>
internal sealed record ReportedSymbolLocation(
    string Path,
    int Line,
    int Column,
    string Project,
    string Kind,
    string Snippet);
