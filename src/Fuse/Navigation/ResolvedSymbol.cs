using Fuse.Navigation.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation;

/// <summary>What <c>fuse refs</c> address resolution answers for one <see cref="NavigationTarget"/>.</summary>
internal abstract record ResolvedSymbol
{
    private ResolvedSymbol()
    {
    }

    /// <summary>The target names one symbol in <paramref name="OwningProject"/>.</summary>
    /// <param name="Symbol">The resolved symbol.</param>
    /// <param name="OwningProject">The project whose compilation declares the symbol.</param>
    /// <param name="DeclaringFiles">Every source file declaring the symbol, including partial parts.</param>
    public sealed record Found(ISymbol Symbol, Project OwningProject, IReadOnlyList<RepoPath> DeclaringFiles) : ResolvedSymbol;

    /// <summary>The target names no symbol.</summary>
    /// <param name="Message">Why the target resolves to nothing, naming the target.</param>
    public sealed record NotFound(string Message) : ResolvedSymbol;

    /// <summary>The target names more than one symbol, so the caller picks one with <c>--at</c>.</summary>
    /// <param name="Message">Why the target is ambiguous, with how many candidates matched.</param>
    /// <param name="Candidates">Every matching symbol with its declaring location and signature.</param>
    public sealed record Ambiguous(string Message, IReadOnlyList<SymbolCandidate> Candidates) : ResolvedSymbol;
}
