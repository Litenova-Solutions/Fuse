using Fuse.Paths;
namespace Fuse.Navigation.Model;

/// <summary>One outlined C# source file in domain form.</summary>
/// <param name="Path">Canonical repository path of the file.</param>
/// <param name="Namespace">Primary namespace declared in the file, or null when global.</param>
/// <param name="Declarations">Top-level declarations in source order.</param>
internal sealed record OutlinedFileResult(
    RepoPath Path,
    string? Namespace,
    IReadOnlyList<OutlinedDeclarationResult> Declarations);
