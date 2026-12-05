namespace Fuse.Protocol.Navigation;

/// <summary>One outlined C# type or member declaration with its 1-based line number.</summary>
/// <param name="Kind">Declaration kind such as class, record, interface, enum, method, property, or field.</param>
/// <param name="Signature">Compact declaration header with bodies stripped.</param>
/// <param name="Line">1-based line number in the declaring file.</param>
/// <param name="DocSummary">Condensed XML doc summary and specification tags, or null when absent.</param>
/// <param name="Attributes">Attributes attached to the declaration, or null when none.</param>
/// <param name="Members">Nested types or members declared inside this type, or null when none.</param>
internal sealed record OutlinedDeclaration(
    string Kind,
    string Signature,
    int Line,
    string? DocSummary = null,
    string[]? Attributes = null,
    OutlinedDeclaration[]? Members = null);
