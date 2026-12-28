namespace Fuse.Contracts;

/// <summary>One endpoint found by a solution walk, before it becomes a contract operation.</summary>
/// <param name="Method">Uppercase HTTP method.</param>
/// <param name="Route">Normalized route template.</param>
/// <param name="OperationId">Controller action name, or null for a Minimal API endpoint.</param>
/// <param name="SourcePath">Repository-relative path of the declaring file.</param>
/// <param name="RequestDtoNames">DTO type names the handler accepts.</param>
/// <param name="ResponseDtoNames">DTO type names the handler returns.</param>
/// <param name="Line">1-based line of the action method or mapping invocation.</param>
internal sealed record EndpointInfo(
    string Method,
    string Route,
    string? OperationId,
    string SourcePath,
    string[] RequestDtoNames,
    string[] ResponseDtoNames,
    int Line);
