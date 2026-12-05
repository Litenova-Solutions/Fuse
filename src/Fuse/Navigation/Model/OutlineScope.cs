namespace Fuse.Navigation.Model;

/// <summary>Scope requested for a syntax-only C# outline.</summary>
/// <param name="Paths">Repository-relative or absolute paths, directories, or glob patterns.</param>
/// <param name="Project">Optional project name or project path filter.</param>
/// <param name="Mode">Skeleton or compact types-only index mode.</param>
internal sealed record OutlineScope(
    IReadOnlyList<string> Paths,
    string? Project,
    OutlineMode Mode);
