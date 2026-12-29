using Fuse.Contracts.Abstractions;
using Fuse.Contracts.Model;
using Fuse.Paths;
namespace Fuse.Contracts;

/// <summary>
///     Answers cross-stack lookups over one built <see cref="ContractIndex"/>: which frontend files consume a
///     backend endpoint or DTO, and which backend endpoints or OpenAPI operations a frontend file (or a generated
///     client operation) resolves to. Traversal follows the index edges in both directions (endpoint to DTO,
///     OpenAPI artifact to DTO and generated client, frontend caller to generated client and wrapper), so a
///     contract-first repository with no endpoints still answers through its artifacts and clients.
/// </summary>
internal sealed class ContractGraph : IContractGraph
{
    private readonly RepoRoot _root;
    private readonly ContractIndex _index;
    private readonly RouteNormalizer _routes = new();
    private readonly Dictionary<string, List<CrossStackEdge>> _bySource = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CrossStackEdge>> _byTarget = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a contract graph over <paramref name="index"/>.</summary>
    /// <param name="root">The repository root, for the paths navigation links return.</param>
    /// <param name="index">The contract index to query.</param>
    public ContractGraph(RepoRoot root, ContractIndex index)
    {
        _root = root;
        _index = index;
        foreach (var edge in index.Edges)
        {
            AddTo(_bySource, Normalize(edge.SourcePath), edge);
            AddTo(_byTarget, Normalize(edge.TargetPath), edge);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<CrossStackNavigationLink> FindFrontendConsumersForBackendFile(RepoPath backendPath, int line)
    {
        var relative = Normalize(backendPath.Relative);
        IReadOnlyList<string>? dtoOverride = null;
        var label = FileLabel(relative);
        if (line > 0)
        {
            var matching = _index.EndpointLocations
                .Where(location => Same(location.Path, relative) && location.Line == line)
                .ToList();
            if (matching.Count > 0)
            {
                dtoOverride = matching.SelectMany(location => location.DtoPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                label = OperationLabel(matching[0].Method, matching[0].NormalizedRoute);
            }
        }

        return ConsumersForBackend(relative, dtoOverride, label);
    }

    /// <inheritdoc/>
    public IReadOnlyList<CrossStackNavigationLink> FindBackendEndpointsForFrontendFile(RepoPath frontendPath, int line)
    {
        var relative = Normalize(frontendPath.Relative);
        var generated = GeneratedClientsForFrontend(relative);
        var artifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in generated)
        {
            foreach (var edge in EdgesTo(client))
            {
                if (edge.Relation == "generates_client")
                    artifacts.Add(Normalize(edge.SourcePath));
            }
        }

        var dtoPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in artifacts)
        {
            foreach (var edge in EdgesFrom(artifact))
            {
                if (edge.Relation == "emits_schema")
                    dtoPaths.Add(Normalize(edge.TargetPath));
            }
        }

        var links = new List<CrossStackNavigationLink>();
        var endpointSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dtoPath in dtoPaths)
        {
            foreach (var edge in EdgesTo(dtoPath))
            {
                if (edge.Relation is "returns_dto" or "accepts_dto")
                    endpointSources.Add(Normalize(edge.SourcePath));
            }
        }

        foreach (var location in _index.EndpointLocations)
        {
            var sharesDto = location.DtoPaths.Any(dtoPaths.Contains);
            if (sharesDto || endpointSources.Contains(Normalize(location.Path)))
                links.Add(Link(location.Path, location.Line, OperationLabel(location.Method, location.NormalizedRoute)));
        }

        foreach (var operation in _index.Operations)
        {
            if (artifacts.Contains(Normalize(operation.DocumentPath)))
                links.Add(Link(operation.DocumentPath, 1, OperationLabel(operation.Method, operation.NormalizedRoute)));
        }

        return OrderLinks(links);
    }

    /// <inheritdoc/>
    public IReadOnlyList<CrossStackNavigationLink> FindFrontendConsumersForEndpoint(string method, string normalizedRoute)
    {
        var verb = method.ToUpperInvariant();
        var route = _routes.Normalize(normalizedRoute);
        var label = OperationLabel(verb, route);
        var locations = _index.EndpointLocations
            .Where(location => string.Equals(location.Method, verb, StringComparison.OrdinalIgnoreCase)
                && string.Equals(location.NormalizedRoute, route, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (locations.Count > 0)
        {
            var dtoPaths = locations.SelectMany(location => location.DtoPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var links = new List<CrossStackNavigationLink>();
            foreach (var path in locations.Select(location => Normalize(location.Path)).Distinct(StringComparer.OrdinalIgnoreCase))
                links.AddRange(ConsumersForBackend(path, dtoPaths, label));
            return OrderLinks(links);
        }

        var documents = _index.Operations
            .Where(operation => string.Equals(operation.Method, verb, StringComparison.OrdinalIgnoreCase)
                && string.Equals(operation.NormalizedRoute, route, StringComparison.OrdinalIgnoreCase))
            .Select(operation => Normalize(operation.DocumentPath))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var artifactLinks = new List<CrossStackNavigationLink>();
        foreach (var document in documents)
            artifactLinks.AddRange(ConsumersForBackend(document, null, label));
        return OrderLinks(artifactLinks);
    }

    /// <inheritdoc/>
    public IReadOnlyList<CrossStackNavigationLink> FindBackendEndpointsForOperation(string method, string normalizedRoute)
    {
        var verb = method.ToUpperInvariant();
        var route = _routes.Normalize(normalizedRoute);
        var links = _index.EndpointLocations
            .Where(location => string.Equals(location.Method, verb, StringComparison.OrdinalIgnoreCase)
                && string.Equals(location.NormalizedRoute, route, StringComparison.OrdinalIgnoreCase))
            .Select(location => Link(location.Path, location.Line, OperationLabel(location.Method, location.NormalizedRoute)))
            .ToList();
        if (links.Count > 0)
            return OrderLinks(links);
        foreach (var operation in _index.Operations)
        {
            if (string.Equals(operation.Method, verb, StringComparison.OrdinalIgnoreCase)
                && string.Equals(operation.NormalizedRoute, route, StringComparison.OrdinalIgnoreCase))
                links.Add(Link(operation.DocumentPath, 1, OperationLabel(operation.Method, operation.NormalizedRoute)));
        }

        return OrderLinks(links);
    }

    private CrossStackNavigationLink[] ConsumersForBackend(string start, IReadOnlyList<string>? dtoOverride, string label)
    {
        var dtoPaths = dtoOverride is null
            ? DtoPathsForBackendFile(start)
            : new HashSet<string>(dtoOverride.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var artifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dtoPath in dtoPaths)
        {
            foreach (var edge in EdgesTo(dtoPath))
            {
                if (edge.Relation == "emits_schema")
                    artifacts.Add(Normalize(edge.SourcePath));
            }
        }

        if (IsArtifact(start))
            artifacts.Add(Normalize(start));
        var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in artifacts)
        {
            foreach (var edge in EdgesFrom(artifact))
            {
                if (edge.Relation == "generates_client")
                    clients.Add(Normalize(edge.TargetPath));
            }
        }

        if (_index.GeneratedClientPaths.Any(path => Same(path, start)))
            clients.Add(Normalize(start));
        var links = new List<CrossStackNavigationLink>();
        foreach (var client in clients)
            links.Add(Link(client, 1, label));
        var wrappers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in clients)
        {
            foreach (var edge in EdgesTo(client))
            {
                if (edge.Relation is "imports_client" or "via_wrapper")
                {
                    links.Add(Link(edge.SourcePath, 1, label));
                    wrappers.Add(Normalize(edge.SourcePath));
                }
            }
        }

        foreach (var edge in _index.Edges)
        {
            if (edge.Relation == "imports_wrapper" && wrappers.Contains(Normalize(edge.TargetPath)))
                links.Add(Link(edge.SourcePath, 1, label));
        }

        return OrderLinks(links);
    }

    private HashSet<string> DtoPathsForBackendFile(string relative)
    {
        var dtoPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in EdgesFrom(relative))
        {
            if (edge.Relation is "returns_dto" or "accepts_dto")
                dtoPaths.Add(Normalize(edge.TargetPath));
        }

        foreach (var edge in EdgesTo(relative))
        {
            if (edge.TargetKind == "dto")
                dtoPaths.Add(Normalize(relative));
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var edge in _index.Edges)
            {
                if (edge.Relation != "polymorphic_derived")
                    continue;
                var source = Normalize(edge.SourcePath);
                var target = Normalize(edge.TargetPath);
                if (dtoPaths.Contains(source) && dtoPaths.Add(target))
                    changed = true;
                else if (dtoPaths.Contains(target) && dtoPaths.Add(source))
                    changed = true;
            }
        }

        return dtoPaths;
    }

    private HashSet<string> GeneratedClientsForFrontend(string relative)
    {
        var generated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_index.GeneratedClientPaths.Any(path => Same(path, relative)))
            generated.Add(Normalize(relative));
        foreach (var edge in EdgesFrom(relative))
        {
            if (edge.Relation is "imports_client" or "via_wrapper")
                generated.Add(Normalize(edge.TargetPath));
            else if (edge.Relation == "imports_wrapper")
            {
                var wrapper = Normalize(edge.TargetPath);
                foreach (var hop in EdgesFrom(wrapper))
                {
                    if (hop.Relation is "imports_client" or "via_wrapper")
                        generated.Add(Normalize(hop.TargetPath));
                }
            }
        }

        return generated;
    }

    private bool IsArtifact(string relative) =>
        _index.ArtifactPaths.Any(path => Same(path, relative))
        || EdgesFrom(relative).Any(edge => edge.Relation is "emits_schema" or "generates_client");

    private List<CrossStackEdge> EdgesFrom(string relative) =>
        _bySource.TryGetValue(relative, out var edges) ? edges : [];

    private List<CrossStackEdge> EdgesTo(string relative) =>
        _byTarget.TryGetValue(relative, out var edges) ? edges : [];

    private CrossStackNavigationLink Link(string relative, int line, string label) => new()
    {
        Path = _root.PathOf(Normalize(relative)),
        Line = line,
        Label = label,
    };

    private static void AddTo(Dictionary<string, List<CrossStackEdge>> map, string key, CrossStackEdge edge)
    {
        if (!map.TryGetValue(key, out var edges))
            map[key] = edges = [];
        edges.Add(edge);
    }

    private static CrossStackNavigationLink[] OrderLinks(IEnumerable<CrossStackNavigationLink> links) =>
        links.DistinctBy(link => link.Path.Relative + "|" + link.Line + "|" + link.Label)
            .OrderBy(link => link.Path.Relative, StringComparer.OrdinalIgnoreCase)
            .ThenBy(link => link.Line)
            .ThenBy(link => link.Label, StringComparer.Ordinal)
            .ToArray();

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static bool Same(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string OperationLabel(string method, string route) => method.ToUpperInvariant() + " " + route;

    private static string FileLabel(string relative)
    {
        var slash = relative.LastIndexOf('/');
        return slash >= 0 ? relative[(slash + 1)..] : relative;
    }
}
