using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Fuse.Dotnet.Processes;
using Fuse.Telemetry;
namespace Fuse.Tests.Frontend.Spikes;

/// <summary>
///     The six mandatory Wave 3 frontend verification spikes (S14). Each spike runs the Node spike harness
///     against a fixture tree it builds and mutates on disk, so config recycle, warm invalidation, related-test
///     selection, Svelte handling, UTF-16 merge refusal, and sidecar memory behavior are proven against real
///     file changes rather than in-process fakes. The fixtures carry no installed packages, so the harness
///     models the ESLint, Vitest, and Svelte package surfaces with Node builtins while importing the real
///     fixture config files.
/// </summary>
public class FrontendSpikesTests
{
    private const long Mb = 1024L * 1024;
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public async Task Eslint_config_recycle_and_typed_lint_refresh_produce_fresh_errors()
    {
        var root = await RunSpikeAsync("spike1");
        var stages = root.GetProperty("evidence").GetProperty("stages");
        var initial = Stage(stages, "initial");
        var afterDependency = Stage(stages, "dependency-type-mutated");
        var afterConfig = Stage(stages, "config-mutated");
        var afterRule = Stage(stages, "imported-rule-mutated");

        Assert.Contains(Errors(initial), e => e.RuleId == "local/no-legacy-name");
        Assert.DoesNotContain(Errors(initial), e => e.RuleId == "typed/consistent-type");

        Assert.Contains(Errors(afterDependency), e => e.RuleId == "typed/consistent-type");
        Assert.True(
            StageValue(afterDependency, "typedRefreshCount") > StageValue(initial, "typedRefreshCount"),
            "typed-lint refresh count must rise after the dependency exported type changes");
        Assert.Equal(StageValue(initial, "recycleCount"), StageValue(afterDependency, "recycleCount"));

        Assert.Contains(Errors(afterConfig), e => e.RuleId == "no-console");
        Assert.Contains("eslint.config.mjs", Strings(StageProperty(afterConfig, "changedConfigFiles")));
        Assert.True(
            StageValue(afterConfig, "recycleCount") > StageValue(afterDependency, "recycleCount"),
            "mutating eslint.config.mjs must recycle the warm runner");
        Assert.DoesNotContain(Errors(afterConfig), e => e.RuleId == "typed/consistent-type");

        Assert.Contains(Errors(afterRule), e => e.Message == "modern name is not allowed");
        Assert.DoesNotContain(Errors(afterRule), e => e.Message == "legacy name is not allowed");
        Assert.Contains("rules/local-rule.mjs", Strings(StageProperty(afterRule, "changedConfigFiles")));
    }

    [Fact]
    public async Task Vitest_warm_invalidation_executes_new_code_on_linux_and_forward_slash_windows_paths()
    {
        var root = await RunSpikeAsync("spike2");
        var evidence = root.GetProperty("evidence");

        Assert.All(evidence.GetProperty("initial").EnumerateArray(), r => Assert.True(r.GetProperty("passed").GetBoolean()));
        Assert.Equal("v1", evidence.GetProperty("cachedValueBeforeInvalidate").GetString());
        Assert.True(evidence.GetProperty("windowsStyleInvalidated").GetBoolean());
        Assert.True(evidence.GetProperty("secondInvalidateRemovesNothing").GetBoolean());
        Assert.Equal("C:/repo/src/value.js", evidence.GetProperty("windowsIdNormalized").GetString());

        var staleRun = evidence.GetProperty("afterInvalidateStaleExpectation")[0];
        Assert.False(staleRun.GetProperty("passed").GetBoolean());
        Assert.Equal("v2", staleRun.GetProperty("actual").GetString());

        Assert.Contains("tests/b.test.mjs", Strings(evidence.GetProperty("specsAfterNewFile")));
        Assert.True(evidence.GetProperty("newFileRun")[0].GetProperty("passed").GetBoolean());

        var affected = Strings(evidence.GetProperty("affectedByMockedAfterMutation"));
        Assert.Contains("tests/d.test.mjs", affected);
        Assert.DoesNotContain("tests/c.test.mjs", affected);
        Assert.Equal("mock-v1", evidence.GetProperty("shieldedRun")[0].GetProperty("actual").GetString());
        Assert.Equal("mock-v2", evidence.GetProperty("mockMutationRun")[0].GetProperty("actual").GetString());
        Assert.False(evidence.GetProperty("mockMutationRun")[0].GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task Vitest_related_selection_misses_no_tests_across_alias_workspace_lib_and_svelte_imports()
    {
        var root = await RunSpikeAsync("spike3");
        var evidence = root.GetProperty("evidence");

        Assert.Contains("@", Strings(evidence.GetProperty("aliasKeys")));
        Assert.Contains("$lib", Strings(evidence.GetProperty("aliasKeys")));
        Assert.Contains("@app/*", Strings(evidence.GetProperty("tsPathPatterns")));
        Assert.Contains("shared-lib", Strings(evidence.GetProperty("workspaceDependencies")));

        var mutations = evidence.GetProperty("mutations").EnumerateArray().ToArray();
        Assert.Equal(5, mutations.Length);
        foreach (var mutation in mutations)
        {
            Assert.Empty(Strings(mutation.GetProperty("missed")));
            var oracle = Strings(mutation.GetProperty("oracle"));
            Assert.NotEmpty(oracle);
            Assert.Equal(oracle, Strings(mutation.GetProperty("selected")));
        }
    }

    [Fact]
    public async Task Svelte5_runes_svelte_ts_sveltekit_types_and_solution_tsconfig_leaf_sharding()
    {
        var root = await RunSpikeAsync("spike4");
        var evidence = root.GetProperty("evidence");

        Assert.Empty(evidence.GetProperty("validComponentDiagnostics").EnumerateArray());
        Assert.Contains("derived-reassigned", DiagnosticIds(evidence.GetProperty("derivedReassignmentDiagnostics")));
        Assert.Contains("unclosed-tag", DiagnosticIds(evidence.GetProperty("unclosedTagDiagnostics")));
        Assert.Empty(evidence.GetProperty("runeModuleDiagnostics").EnumerateArray());
        var transformed = evidence.GetProperty("runeModuleTransformed").GetString()!;
        Assert.Contains("__state(", transformed, StringComparison.Ordinal);
        Assert.DoesNotContain("$state(", transformed, StringComparison.Ordinal);
        Assert.Contains("rune-outside-svelte-module", DiagnosticIds(evidence.GetProperty("plainTsRuneDiagnostics")));

        Assert.Equal(".svelte-kit/types/src/routes/$types.d.ts", evidence.GetProperty("resolvedDollarTypes").GetString());
        Assert.Equal(JsonValueKind.Null, evidence.GetProperty("advisoryWhenFresh").ValueKind);
        Assert.Contains("svelte-kit sync", evidence.GetProperty("advisoryWhenStale").GetString()!, StringComparison.Ordinal);

        var leaves = Strings(evidence.GetProperty("leafShards"));
        Assert.Contains("apps/web/tsconfig.json", leaves);
        Assert.Contains(".svelte-kit/tsconfig.json", leaves);
        Assert.DoesNotContain("tsconfig.json", leaves);
        Assert.Contains("missing-reference", DiagnosticIds(evidence.GetProperty("missingReferenceErrors")));
        Assert.Contains("reference-cycle", DiagnosticIds(evidence.GetProperty("cycleErrors")));
    }

    [Fact]
    public async Task Ts_ast_utf16_range_splice_merge_preserves_text_and_refuses_conflicts()
    {
        var root = await RunSpikeAsync("spike5");
        var cases = root.GetProperty("evidence").GetProperty("cases");

        var crlf = cases.GetProperty("crlfEmojiComments");
        Assert.True(crlf.GetProperty("merged").GetBoolean());
        Assert.True(crlf.GetProperty("containsEmoji").GetBoolean());
        Assert.True(crlf.GetProperty("containsCjk").GetBoolean());
        Assert.Equal(5, crlf.GetProperty("crlfCount").GetInt32());
        Assert.True(crlf.GetProperty("commentsPreserved").GetBoolean());
        Assert.True(crlf.GetProperty("bothEditsApplied").GetBoolean());
        Assert.Equal(2, crlf.GetProperty("emojiUtf16Units").GetInt32());
        Assert.True(crlf.GetProperty("verification").GetProperty("ok").GetBoolean());
        var merged = crlf.GetProperty("mergedContent").GetString()!;
        Assert.Contains("\U0001F600", merged, StringComparison.Ordinal);
        Assert.Contains("// header comment", merged, StringComparison.Ordinal);
        Assert.Contains("first = 10", merged, StringComparison.Ordinal);
        Assert.Contains("second = 20", merged, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", merged.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        Assert.False(cases.GetProperty("sameAnchorObjectAddition").GetProperty("merged").GetBoolean());
        Assert.Equal("same-anchor-object-addition", cases.GetProperty("sameAnchorObjectAddition").GetProperty("conflictReason").GetString());
        Assert.Equal("duplicate-binding: helper", cases.GetProperty("duplicateBinding").GetProperty("conflictReason").GetString());
        Assert.Equal("rename-use-conflict: greet", cases.GetProperty("renameUseConflict").GetProperty("conflictReason").GetString());
        Assert.True(cases.GetProperty("cleanInsertions").GetProperty("merged").GetBoolean());
        Assert.Equal("overlapping-edit", cases.GetProperty("overlappingEdit").GetProperty("conflictReason").GetString());
    }

    [Fact]
    public async Task Sidecar_500_request_soak_keeps_rss_flat_under_the_heap_cap()
    {
        AssertNodeOnPath();
        var harness = LocateHarness();
        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--max-old-space-size=64");
        psi.ArgumentList.Add("--expose-gc");
        psi.ArgumentList.Add(harness);
        psi.ArgumentList.Add("serve");
        psi.Environment.Remove("NODE_OPTIONS");
        psi.Environment.Remove("NODE_PATH");
        using var process = Process.Start(psi)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            var rssSeries = new List<long>();
            var initial = await RequestAsync(process, 0, "stats", string.Empty, cts.Token);
            rssSeries.Add(initial.GetProperty("result").GetProperty("rssBytes").GetInt64());
            var padding = new string('a', 256);
            for (var i = 1; i <= 500; i++)
            {
                var text = "export const v" + i.ToString(CultureInfo.InvariantCulture) + " = 1; // " + padding;
                var reply = await RequestAsync(process, i, "check", text, cts.Token);
                Assert.Equal(1, reply.GetProperty("result").GetProperty("lines").GetInt32());
                if (i % 100 == 0)
                {
                    var stats = await RequestAsync(process, 10000 + i, "stats", string.Empty, cts.Token);
                    var result = stats.GetProperty("result");
                    Assert.Equal(i, result.GetProperty("requests").GetInt32());
                    Assert.Equal(i / 100, result.GetProperty("recycles").GetInt32());
                    rssSeries.Add(result.GetProperty("rssBytes").GetInt64());
                }
            }

            var ping = await RequestAsync(process, 99999, "ping", string.Empty, cts.Token);
            Assert.True(ping.GetProperty("result").GetProperty("pong").GetBoolean());
            process.StandardInput.Close();
            await process.WaitForExitAsync(cts.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(6, rssSeries.Count);
            var first = rssSeries[0];
            var last = rssSeries[^1];
            Assert.True(last - first <= 128 * Mb, FormattableString.Invariant($"RSS grew from {first} to {last} bytes across 500 recycled requests"));
            Assert.True(last <= (first * 2) + (64 * Mb), FormattableString.Invariant($"final RSS {last} exceeds twice the initial {first} plus 64 MB"));
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    [Fact]
    public void Sidecar_budget_for_a_16gb_runner_fits_engine_sidecar_and_reserve()
    {
        var total = 16 * Gb;
        var engineCeiling = MachineMemoryBudget.ResolveEngineCeilingBytes(total);
        Assert.Equal(4 * Gb, engineCeiling);
        var sidecar = MachineMemoryBudget.CombinedSidecarBudgetBytes(engineCeiling, 10 * Gb);
        Assert.Equal(2 * Gb, sidecar);
        var reserve = MachineMemoryBudget.ComputeReserveBytes(total);
        Assert.Equal(2 * Gb, reserve);
        Assert.True(engineCeiling + sidecar + reserve <= total);

        var workstation = 125 * Gb;
        var largeCeiling = MachineMemoryBudget.ResolveEngineCeilingBytes(workstation);
        Assert.Equal(workstation / 4, largeCeiling);
        var largeSidecar = MachineMemoryBudget.CombinedSidecarBudgetBytes(largeCeiling, 100 * Gb);
        Assert.Equal(6 * Gb, largeSidecar);
        Assert.True(largeCeiling + largeSidecar <= workstation);
    }

    private sealed record LintError(string RuleId, string Message);

    private static void AssertNodeOnPath()
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var found = pathVariable
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "node.exe" : "node")));
        Assert.SkipUnless(found, "node is not on PATH; the frontend spikes need node 20 or newer");
    }

    private static string LocateHarness()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (string? dir = Path.GetFullPath(start); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                var candidate = Path.Combine(dir, "tests", "Fuse.Tests", "Frontend", "Spikes", "spike-harness.mjs");
                if (File.Exists(candidate))
                    return candidate;
                var direct = Path.Combine(dir, "spike-harness.mjs");
                if (File.Exists(direct))
                    return direct;
            }
        }

        throw new InvalidOperationException("spike-harness.mjs not found above the test output directory");
    }

    private static async Task<JsonElement> RunSpikeAsync(string spike)
    {
        AssertNodeOnPath();
        var harness = LocateHarness();
        var workdir = Path.Combine(Path.GetTempPath(), "fuse-spike-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(workdir);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var options = new ProcessLaunchOptions(ScrubNodeVariables: true);
            var result = await ProcessRunner.RunAsync(
                "node",
                [harness, spike, workdir],
                workdir,
                TimeSpan.FromSeconds(90),
                options,
                cts.Token);
            var root = ParseSpikeJson(result.Output);
            Assert.True(
                result.ExitCode == 0 && root.GetProperty("passed").GetBoolean(),
                FormattableString.Invariant($"{spike} failed with exit {result.ExitCode}: {string.Join("; ", Strings(root.GetProperty("failures")))}"));
            return root;
        }
        finally
        {
            try
            {
                Directory.Delete(workdir, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static JsonElement ParseSpikeJson(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{'))
                continue;
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (document.RootElement.TryGetProperty("passed", out _))
                    return document.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }

        throw new InvalidOperationException($"spike harness produced no JSON result: {output}");
    }

    private static async Task<JsonElement> RequestAsync(Process process, int id, string method, string text, CancellationToken ct)
    {
        var line = "{\"id\":" + id.ToString(CultureInfo.InvariantCulture)
            + ",\"method\":\"" + method + "\",\"params\":{\"text\":\"" + text + "\"}}";
        await process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
        var reply = await process.StandardOutput.ReadLineAsync(ct);
        Assert.False(string.IsNullOrEmpty(reply), $"sidecar closed stdout before answering {method} {id}");
        using var document = JsonDocument.Parse(reply);
        var root = document.RootElement.Clone();
        Assert.Equal(id, root.GetProperty("id").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean(), $"sidecar refused {method}: {reply}");
        return root;
    }

    private static JsonElement Stage(JsonElement stages, string name)
    {
        foreach (var stage in stages.EnumerateArray())
        {
            if (stage.GetProperty("name").GetString() == name)
                return stage;
        }

        throw new InvalidOperationException($"spike stage '{name}' not found");
    }

    private static LintError[] Errors(JsonElement stage) =>
        stage.GetProperty("errors").EnumerateArray()
            .Select(e => new LintError(e.GetProperty("ruleId").GetString()!, e.GetProperty("message").GetString()!))
            .ToArray();

    private static int StageValue(JsonElement stage, string property) => stage.GetProperty(property).GetInt32();

    private static JsonElement StageProperty(JsonElement stage, string property) => stage.GetProperty(property);

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static string[] DiagnosticIds(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
}
