using Fuse.Paths;
namespace Fuse.Navigation.Model;

/// <summary>Domain representation of how a caller addresses a C# symbol.</summary>
internal abstract record NavigationTarget
{
    private NavigationTarget()
    {
    }

    /// <summary>Targets the symbol at 1-based <paramref name="Line"/> and <paramref name="Column"/> in <paramref name="Path"/>.</summary>
    public sealed record AtLocation(RepoPath Path, int Line, int Column) : NavigationTarget;

    /// <summary>Targets a type or member by its qualified name.</summary>
    public sealed record BySymbol(string QualifiedName) : NavigationTarget;

    /// <summary>Targets the single top-level type matching the stem of <paramref name="Path"/>.</summary>
    public sealed record ByFile(RepoPath Path) : NavigationTarget;
}
