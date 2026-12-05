using Fuse.Paths;
namespace Fuse.Navigation.Model;

/// <summary>One candidate symbol reported when a symbol lookup is ambiguous.</summary>
/// <param name="DisplayName">Minimally qualified display signature.</param>
/// <param name="Path">Declaring repository path.</param>
/// <param name="Line">1-based line number.</param>
/// <param name="Column">1-based column number.</param>
/// <param name="Project">Owning project name.</param>
internal sealed record SymbolCandidate(
    string DisplayName,
    RepoPath Path,
    int Line,
    int Column,
    string Project);
