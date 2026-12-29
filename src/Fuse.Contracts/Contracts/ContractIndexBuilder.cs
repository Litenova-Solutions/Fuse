using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Fuse.Contracts.Model;
using Fuse.Failures;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Contracts.Abstractions;
using Fuse.Repo.Git;
using Fuse.Workspace.Generations;
namespace Fuse.Contracts;

/// <summary>
///     Builds the per-generation <see cref="ContractIndex"/> from its three sources: the semantic ASP.NET Core
///     extraction, the committed OpenAPI artifact diff, and the generated TypeScript client index. The result is
///     cached per <c>(generation number, HEAD, artifact hashes)</c>, so a repeated ask for the same generation and
///     the same artifact bytes answers from the cache instead of walking the solution again. A repository with no
///     committed artifact is reported explicitly and stays in semantic-only mode; a contract-first repository (an
///     artifact and a generated client with no endpoints) still yields its artifact operations and client edges.
/// </summary>
internal sealed class ContractIndexBuilder
{
    private readonly ConcurrentDictionary<string, ContractIndex> _cache = new(StringComparer.Ordinal);

    /// <summary>Builds (or returns the cached) contract index for <paramref name="generation"/>.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="generation">The generation to index: current and baseline solutions, graph, and HEAD.</param>
    /// <param name="frontend">Optional frontend backend for generated-client scan facts.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The contract index for this generation.</returns>
    public async Task<ContractIndex> BuildAsync(RepoRoot root, Generation generation, IFrontendBackend? frontend, CancellationToken cancellationToken)
    {
        var artifactPaths = OpenApiArtifactDiff.Discover(root, generation);
        var currentTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var complete = true;
        foreach (var path in artifactPaths)
        {
            var text = ReadArtifact(root, path, ref complete);
            if (text != null)
                currentTexts[path] = text;
        }

        var cacheKey = CacheKey(generation, currentTexts);
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var baselineTexts = ReadBaselineTexts(root, generation, currentTexts.Keys, ref complete);
        var extraction = await AspNetEndpointExtractor.ExtractAsync(generation.Current, generation.Baseline, root, cancellationToken).ConfigureAwait(false);
        var artifactDiff = OpenApiArtifactDiff.DiffDocuments(baselineTexts, currentTexts);
        var clients = await GeneratedClientIndexer.IndexAsync(root, generation, frontend, cancellationToken).ConfigureAwait(false);

        var edges = new List<CrossStackEdge>(extraction.Edges);
        foreach (var document in artifactDiff.Documents)
        {
            foreach (var operation in document.Operations)
            {
                foreach (var schemaName in operation.ResponseSchemaNames.Concat(operation.RequestSchemaNames))
                {
                    var schema = extraction.Schemas.FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.Ordinal));
                    if (schema != null)
                        edges.Add(new CrossStackEdge("openapi", document.DocumentPath, "dto", schema.DocumentPath, "emits_schema", ContractProvenance.SchemaArtifact, 0.9));
                }
            }

            foreach (var clientPath in clients.GeneratedClientPaths)
                edges.Add(new CrossStackEdge("openapi", document.DocumentPath, "generated_client", clientPath, "generates_client", ContractProvenance.Inferred, 0.7));
        }

        var index = new ContractIndex(
            MergeOperations(extraction.Operations, artifactDiff.Operations),
            DedupeChanges(extraction.Changes.Concat(artifactDiff.Changes)),
            edges.Distinct().OrderBy(e => e.SourcePath, StringComparer.Ordinal).ThenBy(e => e.TargetPath, StringComparer.Ordinal).ThenBy(e => e.Relation, StringComparer.Ordinal).ToArray(),
            artifactDiff.HasArtifact,
            extraction.IsComplete && artifactDiff.IsComplete && clients.IsComplete && complete,
            extraction.DtoPaths,
            artifactPaths,
            clients.GeneratedClientPaths,
            extraction.EndpointLocations);
        _cache[cacheKey] = index;
        return index;
    }

    /// <summary>Builds the contract index for <paramref name="generation"/> with a fresh builder (no instance cache).</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="generation">The generation to index.</param>
    /// <param name="frontend">Optional frontend backend for generated-client scan facts.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The contract index for this generation.</returns>
    public static Task<ContractIndex> BuildOnceAsync(RepoRoot root, Generation generation, IFrontendBackend? frontend, CancellationToken cancellationToken) =>
        new ContractIndexBuilder().BuildAsync(root, generation, frontend, cancellationToken);

    /// <summary>Creates the cross-stack lookup graph over one built <paramref name="index"/>.</summary>
    /// <param name="root">The repository root, for the paths navigation links return.</param>
    /// <param name="index">The contract index to query.</param>
    /// <returns>The contract graph for cross-stack IDE navigation and Code Lens counts.</returns>
    public IContractGraph CreateGraph(RepoRoot root, ContractIndex index) => new ContractGraph(root, index);

    private static string CacheKey(Generation generation, IReadOnlyDictionary<string, string> currentTexts)
    {
        var builder = new StringBuilder();
        builder.Append(generation.Number).Append('|')
            .Append(generation.Head ?? "").Append('|')
            .Append(generation.Current.ProjectIds.Count).Append(':')
            .Append(generation.Baseline.ProjectIds.Count).Append('|');
        foreach (var (path, text) in currentTexts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            builder.Append(path).Append(':').Append(Convert.ToHexString(hash)[..16]).Append(';');
        }

        return builder.ToString();
    }

    private static ContractOperationKey[] MergeOperations(
        IReadOnlyList<ContractOperationKey> semantic,
        IReadOnlyList<ContractOperationKey> artifact)
    {
        var byKey = new Dictionary<string, ContractOperationKey>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in semantic)
            byKey[operation.Method + " " + operation.NormalizedRoute] = operation;
        foreach (var operation in artifact)
        {
            var key = operation.Method + " " + operation.NormalizedRoute;
            if (!byKey.TryGetValue(key, out var existing) || operation.OperationId is not null || existing.OperationId is null)
                byKey[key] = operation;
        }

        return [.. byKey.Values.OrderBy(o => o.Method, StringComparer.Ordinal).ThenBy(o => o.NormalizedRoute, StringComparer.Ordinal)];
    }

    private static ContractChange[] DedupeChanges(IEnumerable<ContractChange> changes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ContractChange>();
        foreach (var change in changes.OrderBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.Key, StringComparer.Ordinal).ThenBy(c => c.Summary, StringComparer.Ordinal))
        {
            if (seen.Add(change.Kind + "|" + change.Key + "|" + change.Summary))
                result.Add(change);
        }

        return [.. result];
    }

    private static string? ReadArtifact(RepoRoot root, string relative, ref bool complete)
    {
        try
        {
            var absolute = root.PathOf(relative).Absolute;
            var info = new FileInfo(absolute);
            if (!info.Exists)
                return null;
            if (info.Length > OpenApiArtifactDiff.MaxArtifactBytes)
            {
                complete = false;
                return null;
            }

            return Encoding.UTF8.GetString(SharedRead.AllBytes(absolute));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            complete = false;
            return null;
        }
    }

    private static Dictionary<string, string?> ReadBaselineTexts(
        RepoRoot root,
        Generation generation,
        IEnumerable<string> artifactPaths,
        ref bool complete)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (generation.Head is null)
            return result;
        try
        {
            using var reader = new GitBlobReader(root.Path);
            foreach (var relative in artifactPaths)
            {
                var bytes = reader.Read(generation.Head, relative);
                if (bytes is null)
                {
                    result[relative] = null;
                    continue;
                }

                if (bytes.Length > OpenApiArtifactDiff.MaxArtifactBytes)
                {
                    complete = false;
                    result[relative] = null;
                    continue;
                }

                result[relative] = Encoding.UTF8.GetString(bytes);
            }
        }
        catch (FuseException)
        {
            complete = false;
        }

        return result;
    }
}
