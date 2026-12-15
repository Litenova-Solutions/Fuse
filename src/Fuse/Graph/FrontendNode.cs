using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     One frontend package in the repository: the directory a <c>package.json</c> anchors, the leaf TypeScript
///     configurations its files are checked against, and the tools its manifest names. Discovery reads the manifest
///     and the configurations from disk; it runs no package manager and writes nothing.
/// </summary>
internal sealed class FrontendNode
{
    /// <summary>The directory that holds the <c>package.json</c>.</summary>
    public required RepoPath RootDirectory { get; init; }

    /// <summary>The <c>package.json</c> that anchors this package.</summary>
    public required RepoPath PackageJsonPath { get; init; }

    /// <summary>The <c>name</c> the manifest declares, or the directory name when it declares none.</summary>
    public string Name { get; init; } = "";

    /// <summary>The package manager the package uses: <c>pnpm</c>, <c>npm</c>, <c>yarn</c> or <c>bun</c>, or <c>unknown</c> when neither the manifest nor a lockfile names one.</summary>
    public string PackageManager { get; init; } = "unknown";

    /// <summary>
    ///     The leaf TypeScript and JavaScript configurations that shard this package's checking, expanded through
    ///     project references. An empty solution root (<c>"files": []</c>) is not a shard and never appears here.
    /// </summary>
    public IReadOnlyList<RepoPath> TsConfigPaths { get; init; } = [];

    /// <summary>The workspace globs the package declares, from its <c>workspaces</c> or the workspace file above it, as paths under the package directory.</summary>
    public IReadOnlyList<RepoPath> WorkspaceGlobs { get; init; } = [];

    /// <summary>True when the manifest names TypeScript or the package holds a leaf configuration.</summary>
    public bool HasTypeScript { get; init; }

    /// <summary>True when the manifest names Svelte, a Svelte configuration file sits in the package, or the package holds a Svelte component.</summary>
    public bool HasSvelte { get; init; }

    /// <summary>True when the manifest names SvelteKit or the Svelte configuration uses it.</summary>
    public bool HasSvelteKit { get; init; }

    /// <summary>True when the manifest names ESLint or an ESLint configuration file sits in the package.</summary>
    public bool HasEslint { get; init; }

    /// <summary>The test runner the manifest names: <c>vitest</c>, <c>jest</c> or <c>playwright</c>, or <c>none</c> when it names none.</summary>
    public string TestRunner { get; init; } = "none";

    /// <summary>The name of the manifest script that type-checks the package (<c>typecheck</c>, <c>type-check</c> or <c>check</c>), or null when it declares none.</summary>
    public string? TypeCheckScript { get; init; }

    /// <summary>The name of the manifest <c>test</c> script, or null when the manifest declares none.</summary>
    public string? TestScript { get; init; }

    /// <summary>The name of the manifest <c>lint</c> script, or null when the manifest declares none.</summary>
    public string? LintScript { get; init; }

    /// <summary>
    ///     The OpenAPI documents the package holds: a file whose name says so, or a JSON or YAML document whose text
    ///     declares an <c>openapi</c> or <c>swagger</c> version.
    /// </summary>
    public IReadOnlyList<RepoPath> OpenApiArtifacts { get; init; } = [];

    public override string ToString() => Name;
}
