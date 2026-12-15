namespace Fuse.Contracts.Model;

/// <summary>One detected change to an HTTP operation, parameter, or DTO/OpenAPI schema.</summary>
/// <param name="Kind">Change category (for example, <c>operation_removed</c>, <c>property_renamed</c>, <c>required_added</c>, <c>schema_changed</c>).</param>
/// <param name="Key">Stable identifier of the operation or schema that changed.</param>
/// <param name="Summary">Plain single-line summary of the contract change.</param>
/// <param name="Provenance">How the change was established.</param>
/// <param name="IsBreaking">True when the change can break existing clients.</param>
internal sealed record ContractChange(
    string Kind,
    string Key,
    string Summary,
    ContractProvenance Provenance,
    bool IsBreaking);
