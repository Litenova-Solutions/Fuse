namespace Fuse.Contracts.Model;

/// <summary>One directed dependency edge connecting backend endpoints/DTOs, OpenAPI artifacts, generated clients, and frontend callers.</summary>
/// <param name="SourceKind">Source node category (<c>endpoint</c>, <c>dto</c>, <c>openapi</c>, <c>generated_client</c>, <c>frontend_caller</c>).</param>
/// <param name="SourcePath">Repository-relative path of the source file.</param>
/// <param name="TargetKind">Target node category (<c>dto</c>, <c>openapi</c>, <c>generated_client</c>, <c>frontend_caller</c>, <c>frontend_test</c>).</param>
/// <param name="TargetPath">Repository-relative path of the target file.</param>
/// <param name="Relation">Edge relation label (for example, <c>returns_dto</c>, <c>emits_schema</c>, <c>generates_client</c>, <c>imports_client</c>).</param>
/// <param name="Provenance">How the edge was established.</param>
/// <param name="Confidence">Confidence score in <c>[0.0, 1.0]</c>.</param>
internal sealed record CrossStackEdge(
    string SourceKind,
    string SourcePath,
    string TargetKind,
    string TargetPath,
    string Relation,
    ContractProvenance Provenance,
    double Confidence);
