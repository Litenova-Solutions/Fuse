namespace Fuse.Navigation.Abstractions.Model;

/// <summary>One caller or callee in a call hierarchy answer.</summary>
public sealed class CallHierarchyEntry
{
    /// <summary>Minimally qualified display name of the caller or callee.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Entry kind: caller for incoming calls, call for outgoing calls.</summary>
    public required string Kind { get; init; }

    /// <summary>Absolute path of the file holding the call or declaration site.</summary>
    public required string FilePath { get; init; }

    /// <summary>1-based line number of the site.</summary>
    public required int Line { get; init; }

    /// <summary>1-based column number of the site.</summary>
    public required int Column { get; init; }
}
