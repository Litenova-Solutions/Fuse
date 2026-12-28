using Fuse.Navigation.Model;
using Fuse.Paths;
namespace Fuse.Refactor.Model;

/// <summary>Domain representation of a semantic C# refactoring command.</summary>
internal abstract record RefactorCommand
{
    private RefactorCommand()
    {
    }

    /// <summary>Renames the addressed symbol to <paramref name="NewName"/>.</summary>
    public sealed record Rename(
        NavigationTarget Target,
        string NewName,
        bool KeepFileName,
        bool RenameOverloads,
        bool RenameInComments) : RefactorCommand;

    /// <summary>Moves C# files or directories to <paramref name="Destination"/> and updates namespaces and references.</summary>
    public sealed record Move(
        IReadOnlyList<RepoPath> Sources,
        RepoPath Destination,
        bool UpdateNamespace) : RefactorCommand;

    /// <summary>Adjusts namespaces under <paramref name="Paths"/> to match MSBuild <c>RootNamespace</c> and folder layout.</summary>
    public sealed record AdjustNamespaces(IReadOnlyList<RepoPath> Paths) : RefactorCommand;

    /// <summary>Adds unambiguous missing usings and prunes unused usings in <paramref name="Paths"/>.</summary>
    public sealed record FixUsings(IReadOnlyList<RepoPath> Paths) : RefactorCommand;

    /// <summary>Runs an ordered sequence of refactoring commands as one atomic transaction.</summary>
    public sealed record Batch(IReadOnlyList<RefactorCommand> Operations) : RefactorCommand;
}
