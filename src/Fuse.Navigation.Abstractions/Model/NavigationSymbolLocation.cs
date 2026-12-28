namespace Fuse.Navigation.Abstractions.Model;

/// <summary>One located C# symbol declaration or reference, in source or in a decompiled cached file.</summary>
public sealed class NavigationSymbolLocation
{
    /// <summary>Absolute path of the file holding the location, inside the repository or the decompiled cache.</summary>
    public required string FilePath { get; init; }

    /// <summary>1-based line number of the location in its file.</summary>
    public required int Line { get; init; }

    /// <summary>1-based column number of the location in its file.</summary>
    public required int Column { get; init; }

    /// <summary>Location kind, such as definition, typeDefinition, implementation, override, derived, call, or read.</summary>
    public required string Kind { get; init; }

    /// <summary>Minimally qualified display name of the located symbol.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Name of the project declaring the symbol, or null for a decompiled external symbol.</summary>
    public string? Project { get; init; }
}
