namespace Fuse.Planning.Model;

/// <summary>One plan with its ledger replayed, as the public ledger surface returns it.</summary>
public sealed class PlanReplayView
{
    /// <summary>The compiled plan.</summary>
    public required CompiledPlan Plan { get; init; }

    /// <summary>Every slice's materialized state by slice id.</summary>
    public required IReadOnlyDictionary<string, PlanSliceState> States { get; init; }

    /// <summary>The current integration commit.</summary>
    public required string IntegrationOid { get; init; }

    /// <summary>True when a teardown event landed.</summary>
    public required bool TornDown { get; init; }

    /// <summary>The last event sequence number, or 0.</summary>
    public required long LastSeq { get; init; }

    /// <summary>Bytes of a torn final ledger line.</summary>
    public required long TornTailBytes { get; init; }

    /// <summary>The replayed events in order.</summary>
    public required IReadOnlyList<PlanLedgerEvent> Events { get; init; }
}
