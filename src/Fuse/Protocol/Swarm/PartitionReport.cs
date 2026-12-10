namespace Fuse.Protocol.Swarm;

/// <summary>Semantic wave partition plan returned by <c>fuse partition</c>.</summary>
/// <param name="Summary">One-line summary naming total files, waves, worker slices, and shared contracts.</param>
/// <param name="TotalFiles">Total C# files partitioned.</param>
/// <param name="SharedContracts">Repository-relative paths of shared contract files placed in Wave 0 or recommended to freeze.</param>
/// <param name="Waves">Topological waves in execution order (Wave 0 contracts first, then parallel implementation waves).</param>
/// <param name="SessionsTsv">Ready-to-use <c>name&lt;TAB&gt;pattern</c> lines for <c>fuse session begin --from</c>.</param>
/// <param name="GuardsTsv">Ready-to-use <c>guard&lt;TAB&gt;pattern</c> lines for freezing shared contracts.</param>
internal sealed record PartitionReport(
    string Summary,
    int TotalFiles,
    string[]? SharedContracts = null,
    PartitionReport.WaveEntry[]? Waves = null,
    string[]? SessionsTsv = null,
    string[]? GuardsTsv = null)
{
    /// <summary>One-line summary.</summary>
    public string Summary { get; init; } = Summary ?? "";

    /// <summary>Shared contract file paths.</summary>
    public string[] SharedContracts { get; init; } = SharedContracts ?? [];

    /// <summary>Ordered waves.</summary>
    public WaveEntry[] Waves { get; init; } = Waves ?? [];

    /// <summary>Ready-to-use session registration lines.</summary>
    public string[] SessionsTsv { get; init; } = SessionsTsv ?? [];

    /// <summary>Ready-to-use guard freeze lines.</summary>
    public string[] GuardsTsv { get; init; } = GuardsTsv ?? [];

    /// <summary>One execution wave of disjoint parallel slices.</summary>
    /// <param name="Wave">Zero-based wave number (0 holds shared contracts/foundations).</param>
    /// <param name="Role">Wave role: <c>contracts</c> or <c>parallel</c>.</param>
    /// <param name="Slices">Disjoint worker slices inside this wave.</param>
    public sealed record WaveEntry(int Wave, string Role, SliceEntry[]? Slices = null)
    {
        /// <summary>Wave role label.</summary>
        public string Role { get; init; } = Role ?? "";

        /// <summary>Worker slices in this wave.</summary>
        public SliceEntry[] Slices { get; init; } = Slices ?? [];
    }

    /// <summary>One disjoint worker slice inside a wave.</summary>
    /// <param name="Name">Deterministic session name such as <c>w1-slice-1</c>.</param>
    /// <param name="Projects">Projects represented in this slice.</param>
    /// <param name="Files">Repository-relative file paths owned exclusively by this slice.</param>
    /// <param name="Patterns">Path patterns suitable for <c>fuse session begin</c>.</param>
    public sealed record SliceEntry(
        string Name,
        string[]? Projects = null,
        string[]? Files = null,
        string[]? Patterns = null)
    {
        /// <summary>Worker slice session name.</summary>
        public string Name { get; init; } = Name ?? "";

        /// <summary>Projects represented in this slice.</summary>
        public string[] Projects { get; init; } = Projects ?? [];

        /// <summary>Files owned by this slice.</summary>
        public string[] Files { get; init; } = Files ?? [];

        /// <summary>Session ownership patterns.</summary>
        public string[] Patterns { get; init; } = Patterns ?? [];
    }
}
