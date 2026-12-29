namespace Fuse.Navigation.Abstractions.Model;

/// <summary>The resolved type definition behind a property, field, local, parameter, event, or method return type.</summary>
public sealed class TypeDefinitionResult
{
    /// <summary>Minimally qualified display name of the resolved type.</summary>
    public required string TypeDisplayName { get; init; }

    /// <summary>The definition location of the resolved type.</summary>
    public required NavigationSymbolLocation Location { get; init; }

    /// <summary>True when the location is inside a decompiled cached file for an external assembly symbol.</summary>
    public required bool IsDecompiled { get; init; }
}
