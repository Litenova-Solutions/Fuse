namespace Fuse.Languages.Model;

/// <summary>Syntax-level scan of one frontend source file (imports, exports, contract/generated-client markers).</summary>
/// <param name="Path">Repository-relative path with forward slashes.</param>
/// <param name="Imports">Module specifiers imported by this file.</param>
/// <param name="Exports">Top-level exported declaration names.</param>
/// <param name="DeclaresContract">True when the file declares shared API/contract types or barrel exports.</param>
/// <param name="LineCount">Total lines in the file.</param>
/// <param name="IsGeneratedClient">True when header markers or paths identify a generated API client.</param>
/// <param name="ClientGeneratorHint">Optional generator tool name (for example, <c>openapi-typescript</c>, <c>orval</c>, <c>hey-api</c>, <c>nswag</c>).</param>
internal sealed record FrontendFileScan(
    string Path,
    IReadOnlyList<string> Imports,
    IReadOnlyList<string> Exports,
    bool DeclaresContract,
    int LineCount,
    bool IsGeneratedClient = false,
    string? ClientGeneratorHint = null);
