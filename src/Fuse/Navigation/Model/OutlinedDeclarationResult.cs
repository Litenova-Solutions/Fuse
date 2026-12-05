namespace Fuse.Navigation.Model;

/// <summary>One outlined C# declaration node in domain form.</summary>
/// <param name="Kind">Declaration kind such as class, record, interface, enum, method, property, or field.</param>
/// <param name="Signature">Header signature with bodies stripped.</param>
/// <param name="Line">1-based line number in the declaring file.</param>
/// <param name="DocSummary">Condensed XML doc summary and specification tags, or null.</param>
/// <param name="Attributes">Attributes attached to the declaration.</param>
/// <param name="Members">Nested types and member declarations.</param>
internal sealed record OutlinedDeclarationResult(
    string Kind,
    string Signature,
    int Line,
    string? DocSummary,
    IReadOnlyList<string> Attributes,
    IReadOnlyList<OutlinedDeclarationResult> Members);
