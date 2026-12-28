namespace Fuse.Navigation.Abstractions.Model;

/// <summary>One outlined C# declaration: a type, delegate, or member with its body stripped.</summary>
public sealed class CodeOutlineDeclaration
{
    /// <summary>Declaration kind, such as class, record, interface, enum, method, property, field, or event.</summary>
    public required string Kind { get; init; }

    /// <summary>Header signature with the body stripped.</summary>
    public required string Signature { get; init; }

    /// <summary>1-based line number of the declaration header in its file.</summary>
    public required int Line { get; init; }

    /// <summary>Condensed XML doc summary and specification tags, or null when absent.</summary>
    public string? DocSummary { get; init; }

    /// <summary>Attributes attached to the declaration, one bracketed string per attribute.</summary>
    public required IReadOnlyList<string> Attributes { get; init; }

    /// <summary>Nested types and member declarations in source order.</summary>
    public required IReadOnlyList<CodeOutlineDeclaration> Members { get; init; }
}
