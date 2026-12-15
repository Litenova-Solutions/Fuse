using System.Text.Json;
using Fuse.Check.Model;
using Fuse.Graph;
using Fuse.Languages.Model;
using Fuse.Paths;
namespace Fuse.Languages.Frontend;

/// <summary>
///     Default <see cref="IFrontendBackend"/> backed by <see cref="FrontendWorkerPool"/> and Fuse's embedded
///     Node.js workers (<c>frontend-worker.mjs</c>, <c>eslint-runner.mjs</c>, and <c>vitest-runner.mjs</c>).
/// </summary>
internal sealed class FrontendLanguageBackend : IFrontendBackend
{
    private const string FrontendWorkerScript = "frontend-worker.mjs";
    private const string EslintRunnerScript = "eslint-runner.mjs";
    private const string VitestRunnerScript = "vitest-runner.mjs";

    private readonly FrontendWorkerPool _pool;

    public FrontendLanguageBackend(FrontendWorkerPool? pool = null, long engineCeilingBytes = 0, Action<string>? log = null) =>
        _pool = pool ?? new FrontendWorkerPool(engineCeilingBytes, log);

    /// <summary>Underlying worker pool for engine shedding and diagnostics.</summary>
    internal FrontendWorkerPool Pool => _pool;

    /// <inheritdoc/>
    public async Task<FrontendCheckResult> CheckFilesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        IReadOnlyDictionary<RepoPath, string?>? overlays,
        CancellationToken ct)
    {
        if (files.Count == 0 || graph.FrontendRoots.Count == 0)
            return FrontendCheckResult.Empty;

        var node = NodeLocator.Locate();
        if (!node.IsAvailable)
            return new FrontendCheckResult([], 0, node.Advisory, []);

        var errors = new List<CompilerError>();
        var warnings = new List<string>();
        string? advisory = null;
        var checkedCount = 0;

        foreach (var group in GroupByFrontendRoot(graph, files))
        {
            var frontendRoot = group.Key;
            if (!Directory.Exists(Path.Combine(frontendRoot.RootDirectory.Absolute, "node_modules"))
                && !Directory.Exists(Path.Combine(root.Path, "node_modules")))
            {
                advisory ??= $"node_modules not found for '{frontendRoot.RootDirectory.Relative}'; run '{InstallCommandFor(frontendRoot.PackageManager)}' before frontend checks";
                continue;
            }

            var shardTsconfig = frontendRoot.TsConfigPaths.Count > 0
                ? frontendRoot.TsConfigPaths[0].Absolute
                : Path.Combine(frontendRoot.RootDirectory.Absolute, "tsconfig.json");
            var affinity = $"{frontendRoot.RootDirectory.Relative}|{shardTsconfig}";

            using var response = await _pool.CallAsync(
                FrontendWorkerScript,
                affinity,
                frontendRoot.RootDirectory.Absolute,
                "check",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("repoRoot", root.Path);
                    writer.WriteString("projectRoot", frontendRoot.RootDirectory.Absolute);
                    writer.WriteString("tsconfigPath", shardTsconfig);
                    writer.WritePropertyName("tsconfigPaths");
                    writer.WriteStartArray();
                    foreach (var ts in frontendRoot.TsConfigPaths)
                        writer.WriteStringValue(ts.Absolute);
                    writer.WriteEndArray();
                    writer.WriteBoolean("hasSvelte", frontendRoot.HasSvelte);
                    writer.WriteBoolean("hasSvelteKit", frontendRoot.HasSvelteKit);
                    writer.WritePropertyName("files");
                    writer.WriteStartArray();
                    foreach (var file in group.Value)
                        writer.WriteStringValue(file.Absolute);
                    writer.WriteEndArray();
                    if (overlays is { Count: > 0 })
                    {
                        writer.WritePropertyName("overlays");
                        writer.WriteStartObject();
                        foreach (var (path, content) in overlays)
                        {
                            if (content is null)
                                writer.WriteNull(path.Absolute);
                            else
                                writer.WriteString(path.Absolute, content);
                        }

                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                },
                ct).ConfigureAwait(false);

            var parsed = ParseCheckResponse(root, response.RootElement);
            errors.AddRange(parsed.Errors);
            checkedCount += parsed.FilesChecked;
            advisory ??= parsed.PrerequisiteAdvisory;
            warnings.AddRange(parsed.Warnings);
        }

        return new FrontendCheckResult(errors, checkedCount, advisory, warnings);
    }

    /// <inheritdoc/>
    public async Task<FrontendCheckResult> LintFilesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        bool applyFix,
        CancellationToken ct)
    {
        if (files.Count == 0 || graph.FrontendRoots.Count == 0)
            return FrontendCheckResult.Empty;

        var node = NodeLocator.Locate();
        if (!node.IsAvailable)
            return new FrontendCheckResult([], 0, node.Advisory, []);

        var errors = new List<CompilerError>();
        var warnings = new List<string>();
        string? advisory = null;
        var checkedCount = 0;

        foreach (var group in GroupByFrontendRoot(graph, files))
        {
            var frontendRoot = group.Key;
            if (!frontendRoot.HasEslint)
                continue;

            using var response = await _pool.CallAsync(
                EslintRunnerScript,
                frontendRoot.RootDirectory.Relative,
                frontendRoot.RootDirectory.Absolute,
                applyFix ? "fix" : "lint",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("repoRoot", root.Path);
                    writer.WriteString("projectRoot", frontendRoot.RootDirectory.Absolute);
                    writer.WritePropertyName("files");
                    writer.WriteStartArray();
                    foreach (var file in group.Value)
                        writer.WriteStringValue(file.Absolute);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                },
                ct).ConfigureAwait(false);

            var parsed = ParseCheckResponse(root, response.RootElement, fromAnalyzer: true);
            errors.AddRange(parsed.Errors);
            checkedCount += parsed.FilesChecked;
            advisory ??= parsed.PrerequisiteAdvisory;
            warnings.AddRange(parsed.Warnings);
        }

        return new FrontendCheckResult(errors, checkedCount, advisory, warnings);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FrontendAutoFixResult>> PlanAutoFixAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        CancellationToken ct)
    {
        if (files.Count == 0 || graph.FrontendRoots.Count == 0 || !NodeLocator.Locate().IsAvailable)
            return [];

        var results = new List<FrontendAutoFixResult>();
        foreach (var group in GroupByFrontendRoot(graph, files))
        {
            var frontendRoot = group.Key;
            if (!frontendRoot.HasEslint)
                continue;

            using var response = await _pool.CallAsync(
                EslintRunnerScript,
                frontendRoot.RootDirectory.Relative,
                frontendRoot.RootDirectory.Absolute,
                "fix",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("repoRoot", root.Path);
                    writer.WriteString("projectRoot", frontendRoot.RootDirectory.Absolute);
                    writer.WritePropertyName("files");
                    writer.WriteStartArray();
                    foreach (var file in group.Value)
                        writer.WriteStringValue(file.Absolute);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                },
                ct).ConfigureAwait(false);

            if (!TryGetResult(response.RootElement, out var res)
                || !res.TryGetProperty("fixes", out var fixes)
                || fixes.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in fixes.EnumerateArray())
            {
                var path = NormalizeRelPath(root, ReadString(item, "path"));
                var fixedContent = ReadString(item, "fixedContent");
                var before = ReadInt(item, "errorsBefore");
                var after = ReadInt(item, "errorsAfter");
                var verified = item.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrEmpty(path))
                    results.Add(new FrontendAutoFixResult(path, fixedContent, before, after, verified));
            }
        }

        return results;
    }

    /// <inheritdoc/>
    public async Task<FrontendTestResult> RunAffectedTestsAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> changedFiles,
        bool runAll,
        int maxFailures,
        CancellationToken ct)
    {
        var vitestRoots = graph.FrontendRoots.Where(r => string.Equals(r.TestRunner, "vitest", StringComparison.OrdinalIgnoreCase)).ToList();
        if (vitestRoots.Count == 0)
            return new FrontendTestResult(true, 0, 0, 0, 0, [], "", false);

        var node = NodeLocator.Locate();
        if (!node.IsAvailable)
            return new FrontendTestResult(false, 0, 0, 0, 0, [node.Advisory ?? "Node.js 20+ unavailable"], "", false);

        var passed = true;
        var passedCount = 0;
        var failedCount = 0;
        var skippedCount = 0;
        long elapsedMs = 0;
        var failures = new List<string>();
        var outputs = new List<string>();
        var usedFallback = false;

        var targetRoots = runAll || changedFiles.Count == 0
            ? vitestRoots
            : changedFiles.SelectMany(graph.FrontendOwnersOf)
                .DistinctBy(r => r.RootDirectory)
                .Where(r => string.Equals(r.TestRunner, "vitest", StringComparison.OrdinalIgnoreCase))
                .ToList();

        foreach (var frontendRoot in targetRoots)
        {
            var rootFiles = changedFiles.Where(f => f.IsUnder(frontendRoot.RootDirectory)).ToList();
            using var response = await _pool.CallAsync(
                VitestRunnerScript,
                frontendRoot.RootDirectory.Relative,
                frontendRoot.RootDirectory.Absolute,
                runAll ? "runAll" : "runAffected",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("repoRoot", root.Path);
                    writer.WriteString("projectRoot", frontendRoot.RootDirectory.Absolute);
                    writer.WriteNumber("maxFailures", maxFailures);
                    writer.WritePropertyName("changedFiles");
                    writer.WriteStartArray();
                    foreach (var file in rootFiles)
                        writer.WriteStringValue(file.Absolute);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                },
                ct).ConfigureAwait(false);

            if (!TryGetResult(response.RootElement, out var res))
            {
                passed = false;
                failures.Add(ReadErrorMessage(response.RootElement));
                continue;
            }

            passed &= res.TryGetProperty("passed", out var p) && p.ValueKind == JsonValueKind.True;
            passedCount += ReadInt(res, "passedCount");
            failedCount += ReadInt(res, "failedCount");
            skippedCount += ReadInt(res, "skippedCount");
            elapsedMs += ReadLong(res, "elapsedMs");
            usedFallback |= res.TryGetProperty("usedFallbackCli", out var fb) && fb.ValueKind == JsonValueKind.True;
            if (res.TryGetProperty("failures", out var fArr) && fArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in fArr.EnumerateArray())
                {
                    if (f.ValueKind == JsonValueKind.String && f.GetString() is { } line)
                        failures.Add(line);
                }
            }

            var outText = ReadString(res, "output");
            if (!string.IsNullOrEmpty(outText))
                outputs.Add(outText);
        }

        return new FrontendTestResult(passed, passedCount, failedCount, skippedCount, elapsedMs, failures, string.Join('\n', outputs), usedFallback);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FrontendFileScan>> ScanFilesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        CancellationToken ct)
    {
        if (files.Count == 0 || graph.FrontendRoots.Count == 0 || !NodeLocator.Locate().IsAvailable)
            return [];

        var scans = new List<FrontendFileScan>();
        foreach (var group in GroupByFrontendRoot(graph, files))
        {
            var frontendRoot = group.Key;
            using var response = await _pool.CallAsync(
                FrontendWorkerScript,
                frontendRoot.RootDirectory.Relative,
                frontendRoot.RootDirectory.Absolute,
                "scan",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("repoRoot", root.Path);
                    writer.WriteString("projectRoot", frontendRoot.RootDirectory.Absolute);
                    writer.WritePropertyName("files");
                    writer.WriteStartArray();
                    foreach (var file in group.Value)
                        writer.WriteStringValue(file.Absolute);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                },
                ct).ConfigureAwait(false);

            if (!TryGetResult(response.RootElement, out var res)
                || !res.TryGetProperty("scans", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in arr.EnumerateArray())
            {
                scans.Add(new FrontendFileScan(
                    NormalizeRelPath(root, ReadString(item, "path")),
                    ReadStringArray(item, "imports"),
                    ReadStringArray(item, "exports"),
                    item.TryGetProperty("declaresContract", out var dc) && dc.ValueKind == JsonValueKind.True,
                    ReadInt(item, "lineCount"),
                    item.TryGetProperty("isGeneratedClient", out var igc) && igc.ValueKind == JsonValueKind.True,
                    ReadNullableString(item, "clientGeneratorHint")));
            }
        }

        return scans;
    }

    /// <inheritdoc/>
    public async Task<FrontendMergeResult> MergeThreeWayAsync(
        RepoRoot root,
        RepoPath path,
        string baseText,
        string leftText,
        string rightText,
        CancellationToken ct)
    {
        var node = NodeLocator.Locate();
        if (!node.IsAvailable)
            return new FrontendMergeResult(false, null, node.Advisory ?? "Node.js 20+ unavailable");

        using var response = await _pool.CallAsync(
            FrontendWorkerScript,
            "merge",
            root.Path,
            "mergeThreeWay",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("repoRoot", root.Path);
                writer.WriteString("filePath", path.Absolute);
                writer.WriteString("baseText", baseText);
                writer.WriteString("leftText", leftText);
                writer.WriteString("rightText", rightText);
                writer.WriteEndObject();
            },
            ct).ConfigureAwait(false);

        if (!TryGetResult(response.RootElement, out var res))
            return new FrontendMergeResult(false, null, ReadErrorMessage(response.RootElement));

        var merged = res.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True;
        return new FrontendMergeResult(
            merged,
            ReadNullableString(res, "mergedContent"),
            ReadNullableString(res, "conflictReason"));
    }

    /// <inheritdoc/>
    public async Task<string?> OutlineAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        bool typesOnly,
        CancellationToken ct)
    {
        if (files.Count == 0 || graph.FrontendRoots.Count == 0 || !NodeLocator.Locate().IsAvailable)
            return null;

        var parts = new List<string>();
        foreach (var group in GroupByFrontendRoot(graph, files))
        {
            var frontendRoot = group.Key;
            using var response = await _pool.CallAsync(
                FrontendWorkerScript,
                frontendRoot.RootDirectory.Relative,
                frontendRoot.RootDirectory.Absolute,
                "outline",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("repoRoot", root.Path);
                    writer.WriteString("projectRoot", frontendRoot.RootDirectory.Absolute);
                    writer.WriteBoolean("typesOnly", typesOnly);
                    writer.WritePropertyName("files");
                    writer.WriteStartArray();
                    foreach (var file in group.Value)
                        writer.WriteStringValue(file.Absolute);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                },
                ct).ConfigureAwait(false);

            if (TryGetResult(response.RootElement, out var res) && ReadNullableString(res, "outline") is { Length: > 0 } text)
                parts.Add(text);
        }

        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<(string Path, int Line, int Column, string LineText, string Kind)>> FindRefsAsync(
        RepoRoot root,
        RepoGraph graph,
        RepoPath file,
        int line,
        int column,
        int maxRefs,
        CancellationToken ct)
    {
        var owners = graph.FrontendOwnersOf(file);
        if (owners.Count == 0 || !NodeLocator.Locate().IsAvailable)
            return [];

        var frontendRoot = owners[0];
        var shardTsconfig = frontendRoot.TsConfigPaths.Count > 0
            ? frontendRoot.TsConfigPaths[0].Absolute
            : Path.Combine(frontendRoot.RootDirectory.Absolute, "tsconfig.json");

        using var response = await _pool.CallAsync(
            FrontendWorkerScript,
            $"{frontendRoot.RootDirectory.Relative}|{shardTsconfig}",
            frontendRoot.RootDirectory.Absolute,
            "refs",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("repoRoot", root.Path);
                writer.WriteString("projectRoot", frontendRoot.RootDirectory.Absolute);
                writer.WriteString("tsconfigPath", shardTsconfig);
                writer.WriteString("filePath", file.Absolute);
                writer.WriteNumber("line", line);
                writer.WriteNumber("column", column);
                writer.WriteNumber("maxRefs", maxRefs);
                writer.WriteEndObject();
            },
            ct).ConfigureAwait(false);

        if (!TryGetResult(response.RootElement, out var res)
            || !res.TryGetProperty("refs", out var refs)
            || refs.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<(string Path, int Line, int Column, string LineText, string Kind)>();
        foreach (var item in refs.EnumerateArray())
        {
            list.Add((
                NormalizeRelPath(root, ReadString(item, "path")),
                ReadInt(item, "line"),
                ReadInt(item, "column"),
                ReadString(item, "lineText"),
                ReadString(item, "kind")));
        }

        return list;
    }

    /// <inheritdoc/>
    public long GetMemoryUsageBytes() => _pool.TotalMemoryUsageBytes();

    /// <inheritdoc/>
    public Task ShedAsync(CancellationToken ct) => _pool.ShedAsync(ct);

    /// <inheritdoc/>
    public void Dispose() => _pool.Dispose();

    private static Dictionary<FrontendNode, List<RepoPath>> GroupByFrontendRoot(RepoGraph graph, IReadOnlyList<RepoPath> files)
    {
        var grouped = new Dictionary<FrontendNode, List<RepoPath>>();
        foreach (var file in files)
        {
            var owners = graph.FrontendOwnersOf(file);
            if (owners.Count == 0)
                continue;
            var owner = owners[0];
            if (!grouped.TryGetValue(owner, out var bucket))
            {
                bucket = [];
                grouped[owner] = bucket;
            }

            bucket.Add(file);
        }

        return grouped;
    }

    private static FrontendCheckResult ParseCheckResponse(RepoRoot root, JsonElement envelope, bool fromAnalyzer = false)
    {
        if (!TryGetResult(envelope, out var res))
            return new FrontendCheckResult([], 0, ReadErrorMessage(envelope), []);

        var errors = new List<CompilerError>();
        if (res.TryGetProperty("errors", out var errArr) && errArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errArr.EnumerateArray())
            {
                var rel = NormalizeRelPath(root, ReadString(item, "path"));
                var line = Math.Max(1, ReadInt(item, "line"));
                var col = Math.Max(1, ReadInt(item, "column"));
                var id = ReadString(item, "id");
                var message = ReadString(item, "message");
                var analyzer = fromAnalyzer || (item.TryGetProperty("fromAnalyzer", out var fa) && fa.ValueKind == JsonValueKind.True);
                List<DiagnosticRelatedLocation>? related = null;
                if (item.TryGetProperty("relatedLocations", out var relArr) && relArr.ValueKind == JsonValueKind.Array)
                {
                    related = [];
                    foreach (var r in relArr.EnumerateArray())
                    {
                        related.Add(new DiagnosticRelatedLocation(
                            NormalizeRelPath(root, ReadString(r, "path")),
                            Math.Max(1, ReadInt(r, "line")),
                            Math.Max(1, ReadInt(r, "column")),
                            ReadString(r, "message")));
                    }
                }

                errors.Add(new CompilerError(rel, line, col, id, message, analyzer) { RelatedLocations = related });
            }
        }

        return new FrontendCheckResult(
            errors,
            ReadInt(res, "filesChecked"),
            ReadNullableString(res, "prerequisiteAdvisory"),
            ReadStringArray(res, "warnings"));
    }

    private static bool TryGetResult(JsonElement envelope, out JsonElement result)
    {
        result = default;
        return envelope.ValueKind == JsonValueKind.Object
            && envelope.TryGetProperty("ok", out var ok)
            && ok.ValueKind == JsonValueKind.True
            && envelope.TryGetProperty("result", out result);
    }

    private static string ReadErrorMessage(JsonElement envelope)
    {
        if (envelope.ValueKind == JsonValueKind.Object
            && envelope.TryGetProperty("error", out var err)
            && err.ValueKind == JsonValueKind.Object
            && err.TryGetProperty("message", out var msg)
            && msg.ValueKind == JsonValueKind.String)
        {
            return msg.GetString() ?? "frontend worker failed";
        }

        return "frontend worker failed";
    }

    private static string NormalizeRelPath(RepoRoot root, string path)
    {
        if (string.IsNullOrEmpty(path))
            return "";
        if (Path.IsPathRooted(path) && root.Contains(path))
            return root.PathOf(path).Relative;
        return path.Replace('\\', '/');
    }

    private static string ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? "" : "";

    private static string? ReadNullableString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val) ? val : 0;

    private static long ReadLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val) ? val : 0;

    private static string[] ReadStringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                list.Add(s);
        }

        return [.. list];
    }

    private static string InstallCommandFor(string packageManager) => packageManager switch
    {
        "pnpm" => "pnpm install",
        "yarn" => "yarn install",
        "bun" => "bun install",
        _ => "npm install",
    };
}
