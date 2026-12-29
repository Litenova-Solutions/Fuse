using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fuse.Contracts.Model;
using Fuse.Graph;
using Fuse.Languages;
using Fuse.Languages.Model;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Contracts;

/// <summary>
///     Indexes generated TypeScript clients (path-keyed <c>openapi-typescript</c> types, function clients from
///     <c>orval</c>/<c>@hey-api</c>, and class clients from <c>nswag</c>/<c>kiota</c>) and traces reverse imports,
///     including one-hop wrapper modules, to their frontend callers and tests. Detection combines the frontend
///     scanner's verdict with on-disk evidence (header banners, manifest dependencies and scripts, output paths,
///     export shapes); every edge carries the provenance and confidence that evidence earns.
/// </summary>
internal sealed class GeneratedClientIndexer
{
    /// <summary>The result of indexing generated clients in one generation.</summary>
    /// <param name="GeneratedClientPaths">Repository-relative paths of detected generated client files.</param>
    /// <param name="Edges">Importer to generated-client edges, direct and through one wrapper hop.</param>
    /// <param name="GeneratorHints">Detected generator name by generated client path.</param>
    /// <param name="IsComplete">True when scanning finished without a failed backend scan or a truncated file enumeration.</param>
    internal sealed record ClientIndex(
        IReadOnlyList<string> GeneratedClientPaths,
        IReadOnlyList<CrossStackEdge> Edges,
        IReadOnlyDictionary<string, string> GeneratorHints,
        bool IsComplete);

    private sealed record FileFacts(
        string Relative,
        string? GeneratorHint,
        bool IsGenerated,
        double Confidence,
        IReadOnlyList<string> Imports);

    private static readonly string[] ToolNames = ["openapi-typescript", "@hey-api/openapi-ts", "hey-api", "orval", "nswag", "kiota", "openapi-generator", "swagger-codegen"];

    private static readonly string[] SourceExtensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte"];

    private static readonly string[] SkippedDirectoryNames = ["node_modules", "dist", ".svelte-kit", ".next", "build", "coverage", "out", ".git"];

    private static readonly Regex ImportSpecifiers = new(
        "(?:import|export)\\s+(?:[^'\";\\n]*?\\s+from\\s*)?['\"]([^'\"]+)['\"]|import\\(\\s*['\"]([^'\"]+)['\"]\\s*\\)",
        RegexOptions.Compiled | RegexOptions.Multiline,
        TimeSpan.FromSeconds(2));

    private static readonly Regex ExportNames = new(
        "export\\s+(?:declare\\s+)?(?:const|function|class|interface|type|enum)\\s+([A-Za-z_$][\\w$]*)",
        RegexOptions.Compiled | RegexOptions.Multiline,
        TimeSpan.FromSeconds(2));

    /// <summary>Indexes generated clients under the generation's frontend roots (or the repository root when there are none).</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="generation">The generation whose graph names the frontend roots.</param>
    /// <param name="frontend">Optional frontend backend for scan facts; disk evidence is used when it is null.</param>
    /// <param name="cancellationToken">Cancels the indexing.</param>
    /// <returns>The generated client index for this generation.</returns>
    public static async Task<ClientIndex> IndexAsync(RepoRoot root, Generation generation, IFrontendBackend? frontend, CancellationToken cancellationToken)
    {
        var complete = true;
        var files = EnumerateCandidates(root, generation.Graph, ref complete);
        var scans = new Dictionary<string, FrontendFileScan>(StringComparer.OrdinalIgnoreCase);
        if (frontend != null && files.Count > 0)
        {
            try
            {
                var results = await frontend.ScanFilesAsync(root, generation.Graph, files, cancellationToken).ConfigureAwait(false);
                foreach (var scan in results)
                    scans[scan.Path.Replace('\\', '/')] = scan;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                complete = false;
            }
        }

        var dependencyHints = DependencyHintsOf(generation.Graph);
        var facts = new Dictionary<string, FileFacts>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var relative = file.Relative.Replace('\\', '/');
            scans.TryGetValue(relative, out var scanOrNull);
            FrontendFileScan? scan = scanOrNull;
            facts[relative] = ReadFacts(file, relative, scan, dependencyHints.GetValueOrDefault(relative) ?? DependencyHintFor(relative, generation.Graph, dependencyHints));
        }

        var generated = facts.Values.Where(f => f.IsGenerated).Select(f => f.Relative).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        var generatedSet = generated.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownPaths = new Dictionary<string, string>(facts.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var key in facts.Keys)
            knownPaths[key] = key;

        var resolved = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var fact in facts.Values)
        {
            var targets = new List<string>();
            foreach (var specifier in fact.Imports)
            {
                if (ResolveImport(specifier, fact.Relative, generation.Graph, knownPaths) is { } target && !targets.Contains(target, StringComparer.OrdinalIgnoreCase))
                    targets.Add(target);
            }

            resolved[fact.Relative] = targets;
        }

        var edges = new List<CrossStackEdge>();
        var directImporters = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (importer, targets) in resolved)
        {
            foreach (var target in targets)
            {
                if (!generatedSet.Contains(target) || generatedSet.Contains(importer))
                    continue;
                if (!directImporters.TryGetValue(target, out var list))
                    directImporters[target] = list = [];
                list.Add(importer);
                edges.Add(new CrossStackEdge(
                    "frontend_caller",
                    importer,
                    IsTestFile(importer) ? "frontend_test" : "generated_client",
                    target,
                    "imports_client",
                    ContractProvenance.Inferred,
                    0.9));
            }
        }

        // One wrapper hop: a caller that imports a wrapper which imports the generated client reaches the client
        // through that wrapper, at lower confidence, and never through a longer chain.
        foreach (var (importer, targets) in resolved)
        {
            if (generatedSet.Contains(importer))
                continue;
            foreach (var target in targets)
            {
                if (generatedSet.Contains(target))
                    continue;
                foreach (var generatedTarget in resolved.GetValueOrDefault(target) ?? [])
                {
                    if (!generatedSet.Contains(generatedTarget))
                        continue;
                    var direct = resolved[importer].Contains(generatedTarget, StringComparer.OrdinalIgnoreCase);
                    edges.Add(new CrossStackEdge(
                        "frontend_caller",
                        importer,
                        IsTestFile(importer) ? "frontend_test" : "frontend_caller",
                        target,
                        "imports_wrapper",
                        ContractProvenance.Inferred,
                        0.7));
                    if (!direct)
                    {
                        edges.Add(new CrossStackEdge(
                            "frontend_caller",
                            importer,
                            IsTestFile(importer) ? "frontend_test" : "generated_client",
                            generatedTarget,
                            "via_wrapper",
                            ContractProvenance.Inferred,
                            0.55));
                    }
                }
            }
        }

        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in generated)
        {
            if (facts[path].GeneratorHint is { Length: > 0 } hint)
                hints[path] = hint;
        }

        return new ClientIndex(
            generated,
            edges.Distinct().OrderBy(e => e.SourcePath, StringComparer.Ordinal).ThenBy(e => e.TargetPath, StringComparer.Ordinal).ThenBy(e => e.Relation, StringComparer.Ordinal).ToArray(),
            hints,
            complete);
    }

    private static List<RepoPath> EnumerateCandidates(RepoRoot root, RepoGraph graph, ref bool complete)
    {
        var directories = graph.FrontendRoots.Count > 0
            ? graph.FrontendRoots.Select(f => f.RootDirectory.Absolute).Distinct(StringComparer.Ordinal).ToList()
            : [root.Path];
        var result = new List<RepoPath>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in directories)
        {
            var pending = new Stack<string>();
            pending.Push(start);
            while (pending.Count > 0)
            {
                if (result.Count >= 5000)
                {
                    complete = false;
                    return result;
                }

                var directory = pending.Pop();
                string[] entries;
                try
                {
                    entries = Directory.GetFileSystemEntries(directory);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    if (Directory.Exists(entry))
                    {
                        if (!SkippedDirectoryNames.Contains(Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase))
                            pending.Push(entry);
                        continue;
                    }

                    if (!SourceExtensions.Contains(Path.GetExtension(entry), StringComparer.OrdinalIgnoreCase))
                        continue;
                    var path = root.PathOf(entry);
                    if (seen.Add(path.Relative))
                        result.Add(path);
                }
            }
        }

        result.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return result;
    }

    private static FileFacts ReadFacts(
        RepoPath file,
        string relative,
        FrontendFileScan? scan,
        string? dependencyHint)
    {
        var header = ReadPrefix(file.Absolute, 32 * 1024);
        var fullText = scan is null ? ReadTextBounded(file.Absolute, 1024 * 1024) : null;
        var toolMention = ToolNames.FirstOrDefault(tool => header.Contains(tool, StringComparison.OrdinalIgnoreCase));
        var banner = header.Contains("@generated", StringComparison.OrdinalIgnoreCase)
            || header.Contains("auto-generated", StringComparison.OrdinalIgnoreCase)
            || header.Contains("autogenerated", StringComparison.OrdinalIgnoreCase)
            || header.Contains("generated by", StringComparison.OrdinalIgnoreCase)
            || header.Contains("do not edit", StringComparison.OrdinalIgnoreCase);
        var exports = scan?.Exports ?? (fullText is null ? [] : ExportNames.Matches(fullText).Select(m => m.Groups[1].Value).ToArray());
        var pathShaped = relative.Contains("/generated/", StringComparison.OrdinalIgnoreCase)
            || file.FileName.Contains("generated", StringComparison.OrdinalIgnoreCase)
            || exports.Contains("paths", StringComparer.Ordinal)
            || exports.Contains("components", StringComparer.Ordinal);
        var scanGenerated = scan?.IsGeneratedClient == true;
        var isGenerated = scanGenerated
            || toolMention != null
            || (banner && pathShaped)
            || (banner && dependencyHint != null)
            || (dependencyHint != null && pathShaped && exports.Count > 0);
        var confidence = scanGenerated && toolMention != null ? 0.95
            : toolMention != null ? 0.9
            : scanGenerated ? 0.85
            : banner && dependencyHint != null ? 0.75
            : banner && pathShaped ? 0.7
            : 0.6;
        var imports = scan?.Imports ?? (fullText is null ? [] : ImportSpecifiers.Matches(fullText).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToArray());
        return new FileFacts(relative, scan?.ClientGeneratorHint ?? toolMention ?? dependencyHint, isGenerated, confidence, imports);
    }

    private static Dictionary<string, string> DependencyHintsOf(RepoGraph graph)
    {
        var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var frontendRoot in graph.FrontendRoots)
        {
            var hint = ManifestHint(frontendRoot.PackageJsonPath.Absolute);
            if (hint != null)
                hints[frontendRoot.RootDirectory.Relative] = hint;
        }

        return hints;
    }

    private static string? DependencyHintFor(string relative, RepoGraph graph, IReadOnlyDictionary<string, string> hintsByDirectory)
    {
        string? best = null;
        var bestLength = -1;
        foreach (var frontendRoot in graph.FrontendRoots)
        {
            var directory = frontendRoot.RootDirectory.Relative.Replace('\\', '/');
            var matches = directory == "." || relative == directory || relative.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);
            if (matches && directory.Length > bestLength)
            {
                bestLength = directory.Length;
                best = hintsByDirectory.GetValueOrDefault(directory);
            }
        }

        return best;
    }

    private static string? ManifestHint(string packageJsonAbsolute)
    {
        try
        {
            if (!File.Exists(packageJsonAbsolute))
                return null;
            using var document = JsonDocument.Parse(ReadTextBounded(packageJsonAbsolute, 1024 * 1024) ?? "");
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var names = new List<string>();
            foreach (var section in new[] { "dependencies", "devDependencies", "scripts" })
            {
                if (document.RootElement.TryGetProperty(section, out var element) && element.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        names.Add(property.Name);
                        if (property.Value.ValueKind == JsonValueKind.String)
                            names.Add(property.Value.GetString() ?? "");
                    }
                }
            }

            var joined = string.Join("\n", names);
            return ToolNames.FirstOrDefault(tool => joined.Contains(tool, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ResolveImport(string specifier, string importerRelative, RepoGraph graph, Dictionary<string, string> knownPaths)
    {
        string? baseRelative;
        if (specifier.StartsWith('.'))
        {
            var directory = importerRelative.Contains('/', StringComparison.Ordinal)
                ? importerRelative[..importerRelative.LastIndexOf('/')]
                : "";
            baseRelative = NormalizeRelative(directory.Length == 0 ? specifier : directory + "/" + specifier);
        }
        else if (specifier.StartsWith("@/", StringComparison.Ordinal) || specifier.StartsWith("~/", StringComparison.Ordinal))
        {
            var rootDirectory = graph.FrontendRoots
                .Where(r => importerRelative.StartsWith(r.RootDirectory.Relative.Replace('\\', '/') + "/", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.RootDirectory.Relative.Length)
                .Select(r => r.RootDirectory.Relative.Replace('\\', '/'))
                .FirstOrDefault() ?? "";
            baseRelative = NormalizeRelative(rootDirectory.Length == 0 ? specifier[2..] : rootDirectory + "/" + specifier[2..]);
        }
        else
        {
            return null;
        }

        if (baseRelative is null)
            return null;
        if (knownPaths.TryGetValue(baseRelative, out var exact))
            return exact;
        foreach (var extension in SourceExtensions)
        {
            if (knownPaths.TryGetValue(baseRelative + extension, out var withExt))
                return withExt;
        }

        foreach (var extension in SourceExtensions)
        {
            if (knownPaths.TryGetValue(baseRelative + "/index" + extension, out var withIndex))
                return withIndex;
        }

        return null;
    }

    private static string? NormalizeRelative(string path)
    {
        var parts = new List<string>();
        foreach (var segment in path.Replace('\\', '/').Split('/'))
        {
            if (segment is "" or ".")
                continue;
            if (segment == "..")
            {
                if (parts.Count == 0)
                    return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(segment);
        }

        return string.Join("/", parts);
    }

    private static bool IsTestFile(string relative)
    {
        var fileName = relative[(relative.LastIndexOf('/') + 1)..];
        return fileName.Contains(".test.", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains(".spec.", StringComparison.OrdinalIgnoreCase)
            || relative.Contains("/__tests__/", StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
            || relative.Contains("/tests/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadPrefix(string absolute, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[maxBytes];
            var read = stream.Read(buffer, 0, buffer.Length);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "";
        }
    }

    private static string? ReadTextBounded(string absolute, int maxBytes)
    {
        try
        {
            var bytes = SharedRead.AllBytes(absolute);
            if (bytes.Length > maxBytes)
                bytes = bytes.AsSpan(0, maxBytes).ToArray();
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
