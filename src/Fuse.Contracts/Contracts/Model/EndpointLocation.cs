namespace Fuse.Contracts.Model;

/// <summary>The declaring location of one semantic endpoint, for cross-stack navigation from a client file or a Code Lens.</summary>
internal sealed class EndpointLocation
{
    /// <summary>Repository-relative path of the declaring file.</summary>
    public required string Path { get; init; }

    /// <summary>1-based line of the action method or mapping invocation.</summary>
    public required int Line { get; init; }

    /// <summary>Uppercase HTTP method.</summary>
    public required string Method { get; init; }

    /// <summary>Normalized route template.</summary>
    public required string NormalizedRoute { get; init; }

    /// <summary>Controller action name, or null for a Minimal API endpoint.</summary>
    public string? OperationId { get; init; }

    /// <summary>Repository-relative paths of the DTO files this endpoint accepts or returns.</summary>
    public IReadOnlyList<string> DtoPaths { get; init; } = [];
}
