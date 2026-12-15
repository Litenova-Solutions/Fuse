namespace Fuse.Contracts.Model;

/// <summary>Document-scoped identity of one named contract DTO or OpenAPI component schema.</summary>
/// <param name="DocumentPath">Repository-relative OpenAPI document path or defining C# source path.</param>
/// <param name="Name">Schema or type name.</param>
internal sealed record SchemaKey(string DocumentPath, string Name);
