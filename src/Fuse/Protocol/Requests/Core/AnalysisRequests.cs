using Fuse.Protocol.Analysis;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Swarm;
namespace Fuse.Protocol.Requests;

internal abstract partial record EngineRequest
{
    /// <summary>
    ///     The projects to build for the files changed since HEAD: the owners and their dependents, reduced to the
    ///     highest projects, with the tree they were planned from. Like a test plan, it always waits for the engine to
    ///     finish loading.
    /// </summary>
    public sealed record PlanChangedBuild : EngineRequest;

    /// <summary>
    ///     Evaluates candidate patches or worktree diffs in memory (<c>fuse judge</c>), answered with
    ///     <see cref="EngineResponse.JudgeAnswered"/>.
    /// </summary>
    public sealed record Judge(JudgeRequest Spec) : EngineRequest;

    /// <summary>
    ///     Returns the repository's project DAG, coupling clusters, and test ownership (<c>fuse graph</c>), answered with
    ///     <see cref="EngineResponse.GraphAnswered"/>.
    /// </summary>
    public sealed record Graph : EngineRequest;

    /// <summary>
    ///     Returns the projects, candidate files, and test projects affected by modifying <paramref name="Paths"/>
    ///     or <paramref name="Symbol"/> (<c>fuse impact</c>), answered with <see cref="EngineResponse.ImpactAnswered"/>.
    /// </summary>
    public sealed record Impact(string[] Paths, string? Symbol = null) : EngineRequest
    {
        /// <summary>Absolute or repository-relative paths to evaluate.</summary>
        public string[] Paths { get; init; } = Paths ?? [];
    }

    /// <summary>Returns compact C# symbol outlines for the requested paths or project (<c>fuse outline</c>).</summary>
    public sealed record Outline(OutlineRequest Spec) : EngineRequest;

    /// <summary>Returns definitions, implementations, overrides, and semantic references for one symbol (<c>fuse refs</c>).</summary>
    public sealed record SymbolRefs(SymbolRefsRequest Spec) : EngineRequest;

    /// <summary>
    ///     Returns the symbols whose declared name, base-type list, or members match a query, from a syntax-only index
    ///     that never loads a semantic compilation (<c>fuse find</c>), answered with
    ///     <see cref="EngineResponse.FindAnswered"/>.
    /// </summary>
    public sealed record Find(FindRequest Spec) : EngineRequest;

    /// <summary>
    ///     Returns shortest cycle-free call and dependency paths between two symbols (<c>fuse path</c>), answered with
    ///     <see cref="EngineResponse.SymbolPathAnswered"/>.
    /// </summary>
    public sealed record SymbolPath(SymbolPathRequest Spec) : EngineRequest;

    /// <summary>Plans and verifies a semantic C# refactoring in memory without writing disk (<c>fuse refactor</c>).</summary>
    public sealed record PlanRefactor(RefactorPlanRequest Spec) : EngineRequest;

    /// <summary>Credits files applied on disk by the client to <paramref name="Session"/>, answered with <see cref="EngineResponse.Acknowledged"/>.</summary>
    public sealed record RecordSessionEdits(string Session, string[] Paths) : EngineRequest
    {
        /// <summary>Repository-relative or absolute paths written by the session.</summary>
        public string[] Paths { get; init; } = Paths ?? [];
    }

    /// <summary>Verifies target project builds via warm Roslyn emit or a coalesced MSBuild traversal (<c>fuse build</c>).</summary>
    public sealed record VerifyBuild(BuildVerifyRequest Spec) : EngineRequest;

    /// <summary>Plans deterministic compiler-verified auto-fixes in memory (<c>fuse fix</c> and <c>fuse gate --autofix</c>).</summary>
    public sealed record PlanAutoFix(AutoFixRequest Spec) : EngineRequest;

    /// <summary>Builds a compiler-distilled context pack for a worker slice (<c>fuse brief</c>).</summary>
    public sealed record ContextBrief(BriefRequest Spec) : EngineRequest;

    /// <summary>Computes conflict-free worker slices and topological waves (<c>fuse partition</c>).</summary>
    public sealed record Partition(PartitionRequest Spec) : EngineRequest;
}
