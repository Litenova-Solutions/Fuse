namespace Fuse.Contracts.Model;

/// <summary>How a cross-stack contract edge or change was established.</summary>
internal enum ContractProvenance
{
    /// <summary>Derived directly from Roslyn semantic analysis of ASP.NET Core endpoints and DTOs.</summary>
    Semantic,

    /// <summary>Derived from a committed OpenAPI or Swagger JSON/YAML artifact.</summary>
    SchemaArtifact,

    /// <summary>Inferred from generated TypeScript client bindings and import tracing.</summary>
    Inferred,

    /// <summary>No committed schema artifact exists; analysis runs in semantic-only mode.</summary>
    Absent,
}
