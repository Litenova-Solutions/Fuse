using Fuse.Paths;
namespace Fuse.Navigation.Model;

/// <summary>One definition, implementation, override, or semantic reference location in domain form.</summary>
/// <param name="Path">Canonical repository path.</param>
/// <param name="Line">1-based line number.</param>
/// <param name="Column">1-based column number.</param>
/// <param name="Project">Owning project name.</param>
/// <param name="Kind">Location kind (definition, implementation, override, derived, call, read, write, type, base, attribute, using, cref).</param>
/// <param name="Snippet">Trimmed source line containing the location.</param>
internal sealed record SymbolLocationResult(
    RepoPath Path,
    int Line,
    int Column,
    string Project,
    string Kind,
    string Snippet);
