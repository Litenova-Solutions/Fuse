using Fuse.Contracts.Model;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Contracts;

/// <summary>
///     Discovers committed OpenAPI and Swagger JSON/YAML artifacts, parses each document into operations and
///     component schemas, and diffs the working-tree documents against their HEAD contents. A repository with no
///     committed artifact is reported explicitly (<see cref="ContractProvenance.Absent"/>) so callers run in
///     semantic-only mode instead of mistaking a missing document for an empty contract. Discovery, parsing, YAML
///     conversion, and diffing live in <see cref="OpenApiArtifactDiscovery"/>, <see cref="OpenApiDocumentParser"/>,
///     <see cref="YamlBlockParser"/>, and <see cref="OpenApiArtifactDiffer"/>; this type keeps the entry points
///     callers already use and the artifact size limits they read.
/// </summary>
internal sealed class OpenApiArtifactDiff
{
    private static readonly OpenApiArtifactDiscovery Discovery = new();

    private static readonly OpenApiRefResolver Refs = new();

    private static readonly YamlBlockParser Yaml = new(new YamlScalarReader(), new YamlJsonWriter());

    private static readonly OpenApiDocumentParser Parser = new(
        new OpenApiSchemaParser(Refs), new OpenApiParameterReader(Refs), new RouteNormalizer(), Yaml);

    private static readonly OpenApiArtifactDiffer Differ = new(Parser);

    /// <summary>Maximum bytes read from one artifact: larger documents are skipped and mark the diff incomplete.</summary>
    internal const int MaxArtifactBytes = 4 * 1024 * 1024;

    /// <summary>Maximum artifacts discovered in one generation.</summary>
    internal const int MaxArtifacts = 64;

    /// <summary>One operation parameter as a diff compares it.</summary>
    /// <param name="Name">Parameter name.</param>
    /// <param name="Location">Parameter location (<c>path</c>, <c>query</c>, <c>header</c>, or <c>cookie</c>).</param>
    /// <param name="Required">True when the parameter is required.</param>
    internal sealed record ParamInfo(string Name, string Location, bool Required);

    /// <summary>One parsed OpenAPI operation.</summary>
    /// <param name="Method">Uppercase HTTP method.</param>
    /// <param name="Route">Normalized route template.</param>
    /// <param name="OperationId">Declared <c>operationId</c>, or null.</param>
    /// <param name="Parameters">Declared parameters.</param>
    /// <param name="RequestSchemaNames">Component schema names referenced by the request body.</param>
    /// <param name="ResponseSchemaNames">Component schema names referenced by the responses.</param>
    internal sealed record ArtifactOperation(
        string Method,
        string Route,
        string? OperationId,
        IReadOnlyList<ParamInfo> Parameters,
        IReadOnlyList<string> RequestSchemaNames,
        IReadOnlyList<string> ResponseSchemaNames);

    /// <summary>One parsed OpenAPI component schema.</summary>
    /// <param name="Name">Schema name.</param>
    /// <param name="PropertyNames">Declared property names.</param>
    /// <param name="RequiredNames">Required property names.</param>
    /// <param name="EnumValues">Declared enum values.</param>
    /// <param name="DiscriminatorProperty">Discriminator property name, or null.</param>
    /// <param name="DiscriminatorValues">Discriminator mapping values.</param>
    /// <param name="TypeName">Declared schema type, or null.</param>
    internal sealed record ArtifactSchema(
        string Name,
        IReadOnlyList<string> PropertyNames,
        IReadOnlyList<string> RequiredNames,
        IReadOnlyList<string> EnumValues,
        string? DiscriminatorProperty,
        IReadOnlyList<string> DiscriminatorValues,
        string? TypeName);

    /// <summary>One parsed OpenAPI document.</summary>
    /// <param name="DocumentPath">Repository-relative document path.</param>
    /// <param name="Operations">Parsed operations.</param>
    /// <param name="Schemas">Parsed component schemas.</param>
    /// <param name="IsComplete">True when the document parsed without error.</param>
    internal sealed record ArtifactDocument(
        string DocumentPath,
        IReadOnlyList<ArtifactOperation> Operations,
        IReadOnlyList<ArtifactSchema> Schemas,
        bool IsComplete);

    /// <summary>The result of diffing one or more artifact documents.</summary>
    /// <param name="Operations">Document-scoped operations of the current documents.</param>
    /// <param name="Changes">Changes against HEAD.</param>
    /// <param name="Documents">Parsed current documents.</param>
    /// <param name="HasArtifact">True when at least one current artifact document exists.</param>
    /// <param name="IsComplete">True when every document parsed and no document was skipped for size.</param>
    internal sealed record DiffResult(
        IReadOnlyList<ContractOperationKey> Operations,
        IReadOnlyList<ContractChange> Changes,
        IReadOnlyList<ArtifactDocument> Documents,
        bool HasArtifact,
        bool IsComplete);

    /// <summary>
    ///     Discovers OpenAPI artifacts for one generation: the graph's frontend-root artifacts plus a bounded disk
    ///     scan for JSON/YAML files whose name or leading text declares an OpenAPI/Swagger document.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <param name="generation">The generation whose graph names frontend artifacts.</param>
    /// <returns>Distinct repository-relative artifact paths in sorted order.</returns>
    public static IReadOnlyList<string> Discover(RepoRoot root, Generation generation) => Discovery.Discover(root, generation);

    /// <summary>Diffs one document's HEAD text (null when the document is new) against its working-tree text.</summary>
    /// <param name="documentPath">Repository-relative document path.</param>
    /// <param name="baselineText">The document at HEAD, or null when it did not exist.</param>
    /// <param name="currentText">The document on disk, or null when it was deleted.</param>
    /// <returns>The diff for this document.</returns>
    public static DiffResult Diff(string documentPath, string? baselineText, string? currentText) =>
        Differ.Diff(documentPath, baselineText, currentText);

    /// <summary>Diffs every current document against its HEAD text (a missing HEAD entry means a new document).</summary>
    /// <param name="baselineByPath">HEAD texts by repository-relative path.</param>
    /// <param name="currentByPath">Working-tree texts by repository-relative path.</param>
    /// <returns>The combined diff.</returns>
    public static DiffResult DiffDocuments(
        IReadOnlyDictionary<string, string?> baselineByPath,
        IReadOnlyDictionary<string, string> currentByPath) =>
        Differ.DiffDocuments(baselineByPath, currentByPath);

    /// <summary>Parses one OpenAPI/Swagger JSON or YAML document.</summary>
    /// <param name="documentPath">Repository-relative document path.</param>
    /// <param name="text">The document text.</param>
    /// <returns>The parsed document; on a parse error it is empty and incomplete.</returns>
    public static ArtifactDocument Parse(string documentPath, string text) =>
        Parser.Parse(documentPath, text);
}
