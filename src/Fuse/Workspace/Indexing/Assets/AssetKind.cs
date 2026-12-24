namespace Fuse.Workspace.Indexing.Assets;

/// <summary>The non-C# repository asset category scanned by <see cref="WorkspaceAssetIndex"/>.</summary>
internal enum AssetKind
{
    /// <summary>TypeScript and JavaScript files (<c>.ts</c>, <c>.tsx</c>, <c>.mts</c>, <c>.js</c>, <c>.jsx</c>, <c>.mjs</c>).</summary>
    TypeScript = 0,

    /// <summary>Svelte component files (<c>.svelte</c>).</summary>
    Svelte = 1,

    /// <summary>YAML specifications and configuration records (<c>.yaml</c>, <c>.yml</c>).</summary>
    YamlSpec = 2,

    /// <summary>Markdown documentation, ADRs, and runbooks (<c>.md</c>, <c>.mdx</c>).</summary>
    Markdown = 3,

    /// <summary>SQL migrations, schema definitions, views, and indexes (<c>.sql</c>).</summary>
    Sql = 4,
}
