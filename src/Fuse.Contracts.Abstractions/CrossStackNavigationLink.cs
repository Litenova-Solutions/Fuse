using Fuse.Paths;
namespace Fuse.Contracts.Abstractions;

/// <summary>A cross-stack navigation link connecting an ASP.NET Core endpoint or DTO to a frontend client file.</summary>
public sealed class CrossStackNavigationLink
{
    /// <summary>Repository-relative file path of the linked endpoint or client site.</summary>
    public required RepoPath Path { get; init; }

    /// <summary>1-based line number inside <see cref="Path"/>.</summary>
    public required int Line { get; init; }

    /// <summary>Human-readable summary such as <c>POST /api/orders</c> or generated client operation name.</summary>
    public required string Label { get; init; }
}
