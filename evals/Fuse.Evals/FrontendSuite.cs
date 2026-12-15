using System.Text.Json;
using Fuse.Dotnet.Processes;
namespace Fuse.Evals;

/// <summary>
///     TypeScript and Svelte 5 agreement on a generated fixture: a clean tree, a clean body edit, a renamed
///     exported TypeScript function, and a broken Svelte template, each measured by <c>fuse check</c> against its
///     stack-native truth (<c>tsc --noEmit</c> for the TypeScript cases, the installed Svelte compiler for the
///     component case). A case both sides answer alike agrees; a truth error Fuse misses is a false green and
///     fails the gate; a case with no truth side is unmeasured and also fails the gate, so a run without Node or
///     without installed dependencies says so instead of passing silently.
/// </summary>
internal static class FrontendSuite
{
    private const string Lib = "src/lib.ts";
    private const string App = "src/app.ts";
    private const string Component = "src/Greeting.svelte";

    /// <summary>
    ///     The generated frontend fixture under <c>evals/.work/frontend-fixture</c>: an ES module TypeScript project
    ///     in strict mode with a library, its importer and one Svelte 5 component, committed to git. An existing
    ///     fixture with its marker file is left alone.
    /// </summary>
    public static async Task<string> FixtureAsync(string fuseRoot)
    {
        var directory = Path.Combine(fuseRoot, "evals", ".work", "frontend-fixture");
        if (File.Exists(Path.Combine(directory, Lib)) && File.Exists(Path.Combine(directory, ".fuse-frontend-fixture")))
            return directory;
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(Path.Combine(directory, "src"));

        async Task Run(string file, params string[] args)
        {
            var result = await ProcessRunner.RunAsync(file, args, directory, CancellationToken.None);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"{file} {string.Join(' ', args)} failed:\n{result.Output}");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "package.json"), """
            {
              "name": "frontend-fixture",
              "private": true,
              "type": "module",
              "devDependencies": {
                "typescript": "^5.5.0",
                "svelte": "^5.0.0",
                "svelte2tsx": "^0.7.0"
              }
            }

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "tsconfig.json"), """
            {
              "compilerOptions": {
                "target": "ES2022",
                "module": "ESNext",
                "moduleResolution": "bundler",
                "strict": true,
                "skipLibCheck": true,
                "noEmit": true,
                "types": []
              },
              "include": ["src/**/*.ts"]
            }

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, Lib), """
            export function slugify(text: string): string {
                return text.trim().toLowerCase().replace(/\s+/g, "-");
            }

            export const fixtureVersion = 1;

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, App), """
            import { slugify } from "./lib.js";

            export const heading: string = slugify("Hello Fuse");

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, Component), """
            <script lang="ts">
                let { name }: { name: string } = $props();
            </script>

            <h1>Hello {name}</h1>

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, ".gitignore"), "node_modules/\npackage-lock.json\nsvelte-truth.mjs\n");
        await File.WriteAllTextAsync(Path.Combine(directory, ".fuse-frontend-fixture"), "frontend fixture v2\n");
        await Run("git", "init", "-q");
        await Run("git", "add", "-A");
        await Run("git", "-c", "user.email=evals@fuse.local", "-c", "user.name=fuse evals", "commit", "-qm", "frontend fixture");
        return directory;
    }

    /// <summary>Measures the four cases on <paramref name="repo"/> and returns the result file's content.</summary>
    public static async Task<object> RunAsync(EvalRepo repo)
    {
        var nodeVersion = await ToolVersionAsync(repo.Root, "node");
        var depsInstalled = await EnsureDepsAsync(repo.Root, nodeVersion is not null);
        var originals = new[] { Lib, App, Component }.ToDictionary(f => f, f => File.ReadAllBytes(Path.Combine(repo.Root, f)), StringComparer.Ordinal);
        var cases = new List<FrontendCase>();
        try
        {
            cases.Add(await CaseAsync(repo, depsInstalled, "clean", () => { }, [Lib]));
            cases.Add(await CaseAsync(repo, depsInstalled, "body-edit",
                () => Replace(repo, Lib, "text.trim().toLowerCase()", "text.trim().toLowerCase().replace(/_+/g, \"-\")"), [Lib]));
            cases.Add(await CaseAsync(repo, depsInstalled, "signature-break",
                () => Replace(repo, Lib, "slugify(", "slugifyText("), [Lib, App]));
            cases.Add(await CaseAsync(repo, depsInstalled, "svelte-template-break",
                () => Replace(repo, Component, "</h1>", "</h2>"), [Component], useSvelteTruth: true));
        }
        finally
        {
            foreach (var (file, bytes) in originals)
                await File.WriteAllBytesAsync(Path.Combine(repo.Root, file), bytes);
            await repo.FuseAsync("check");
        }

        var treeClean = await repo.IsCleanAsync();
        var failures = new List<string>();
        foreach (var c in cases)
        {
            if (c.Verdict is ("false-green" or "false-red" or "unmeasured"))
                failures.Add($"{c.Name}: {c.Verdict} (truth {c.TruthErrors} error(s), fuse {c.FuseErrors})");
        }

        if (!treeClean)
            failures.Add("the tree is not clean after the suite");
        Console.WriteLine($"[frontend] node {(nodeVersion ?? "unavailable")}, deps installed {depsInstalled}: " +
            string.Join("; ", cases.Select(c => $"{c.Name} {c.Verdict} (fuse {c.FuseMilliseconds:0} ms)")) +
            $"; gate {(failures.Count == 0 ? "passed" : "failed: " + string.Join("; ", failures))}");
        return new FrontendResult(
            "frontend", repo.Name, await repo.HeadAsync(), await repo.VersionAsync(), nodeVersion,
            depsInstalled, cases, treeClean, failures.Count == 0, failures);
    }

    /// <summary>One measured case: what it broke, the truth and fuse error counts, both wall times, and the verdict.</summary>
    internal sealed record FrontendCase(string Name, string Verdict, int TruthErrors, int FuseErrors, double FuseMilliseconds, double TruthMilliseconds);

    /// <summary>The frontend result file's content: the runner's Node facts, every case, and the gate verdict.</summary>
    internal sealed record FrontendResult(
        string Suite, string Repo, string Commit, string FuseBuild, string? NodeVersion, bool DepsInstalled,
        IReadOnlyList<FrontendCase> Cases, bool TreeCleanAfter, bool GatePassed, IReadOnlyList<string> GateFailures);

    /// <summary>
    ///     One case: applies <paramref name="mutate"/>, measures the truth side and <c>fuse check</c> over
    ///     <paramref name="checkFiles"/>, restores the mutated files, and classifies the two answers alike or not.
    /// </summary>
    private static async Task<FrontendCase> CaseAsync(EvalRepo repo, bool depsInstalled, string name, Action mutate, string[] checkFiles, bool useSvelteTruth = false)
    {
        var originals = checkFiles.ToDictionary(f => f, f => File.ReadAllBytes(Path.Combine(repo.Root, f)), StringComparer.Ordinal);
        try
        {
            mutate();
            var (truthErrors, truthMs) = depsInstalled
                ? await TruthAsync(repo, useSvelteTruth ? Component : null)
                : (null, 0.0);
            var run = await repo.FuseTimedAsync(["check", .. checkFiles]);
            var fuseErrors = EvalRepo.ParseFuseErrors(run.Output).Count;
            var verdict = truthErrors is null ? "unmeasured"
                : truthErrors.Value == 0 && fuseErrors == 0 ? "agree-clean"
                : truthErrors.Value > 0 && fuseErrors > 0 ? "agree"
                : truthErrors.Value > 0 ? "false-green" : "false-red";
            return new FrontendCase(name, verdict, truthErrors ?? 0, fuseErrors, run.Milliseconds, truthMs);
        }
        finally
        {
            foreach (var (file, bytes) in originals)
                await File.WriteAllBytesAsync(Path.Combine(repo.Root, file), bytes);
        }
    }

    /// <summary>
    ///     The truth error count for the current tree: <c>tsc --noEmit</c> over the fixture, or the Svelte compiler
    ///     over <paramref name="svelteFile"/> when it is given. Null when the truth tool could not run.
    /// </summary>
    private static async Task<(int? Errors, double Ms)> TruthAsync(EvalRepo repo, string? svelteFile)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (svelteFile is not null)
            {
                var script = Path.Combine(repo.Root, "svelte-truth.mjs");
                await File.WriteAllTextAsync(script, """
                    import { readFileSync } from "node:fs";
                    import { compile } from "svelte/compiler";
                    try {
                        const source = readFileSync(process.argv[2], "utf8");
                        compile(source, { filename: process.argv[2] });
                        console.log(JSON.stringify({ errors: [] }));
                    } catch (error) {
                        console.log(JSON.stringify({ errors: [String(error && error.message ? error.message : error)] }));
                    }

                    """);
                var svelte = await ProcessRunner.RunAsync("node", ["svelte-truth.mjs", svelteFile], repo.Root, CancellationToken.None);
                if (svelte.ExitCode != 0)
                    return (null, watch.Elapsed.TotalMilliseconds);
                using var document = JsonDocument.Parse(svelte.Output.Trim());
                var errors = document.RootElement.TryGetProperty("errors", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.GetArrayLength() : 0;
                return (errors, watch.Elapsed.TotalMilliseconds);
            }

            var tscPath = Path.Combine(repo.Root, "node_modules", "typescript", "bin", "tsc");
            if (!File.Exists(tscPath))
                return (null, watch.Elapsed.TotalMilliseconds);
            var tsc = await ProcessRunner.RunAsync("node", ["node_modules/typescript/bin/tsc", "--noEmit", "-p", "tsconfig.json"], repo.Root, CancellationToken.None);
            var count = tsc.Output.Split('\n').Count(line => line.Contains("error TS", StringComparison.Ordinal));
            return (count, watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (null, watch.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>Installs the fixture's dependencies when they are missing, through the npm CLI beside the Node executable; false when Node or npm is unavailable or the install fails.</summary>
    private static async Task<bool> EnsureDepsAsync(string root, bool nodeAvailable)
    {
        if (File.Exists(Path.Combine(root, "node_modules", "typescript", "bin", "tsc")))
            return true;
        if (!nodeAvailable)
            return false;
        try
        {
            var execPath = (await ProcessRunner.RunAsync("node", ["-e", "process.stdout.write(process.execPath)"], root, CancellationToken.None)).Output.Trim();
            var nodeDir = Path.GetDirectoryName(execPath) ?? "";
            var candidates = new[]
            {
                Path.Combine(nodeDir, "node_modules", "npm", "bin", "npm-cli.js"),
                Path.Combine(nodeDir, "..", "lib", "node_modules", "npm", "bin", "npm-cli.js"),
            };
            var npmCli = candidates.FirstOrDefault(File.Exists);
            var install = npmCli is not null
                ? await ProcessRunner.RunAsync("node", [npmCli, "install", "--no-audit", "--no-fund"], root, CancellationToken.None)
                : await ProcessRunner.RunAsync("npm", ["install", "--no-audit", "--no-fund"], root, CancellationToken.None);
            return install.ExitCode == 0 && File.Exists(Path.Combine(root, "node_modules", "typescript", "bin", "tsc"));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>The version <paramref name="tool"/> prints in <paramref name="root"/>, or null when it cannot run there.</summary>
    private static async Task<string?> ToolVersionAsync(string root, string tool)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(tool, ["--version"], root, CancellationToken.None);
            return result.ExitCode == 0 ? result.Output.Trim() : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Replaces the one occurrence of <paramref name="from"/> in <paramref name="file"/> with <paramref name="to"/>.</summary>
    private static void Replace(EvalRepo repo, string file, string from, string to)
    {
        var path = Path.Combine(repo.Root, file);
        var text = File.ReadAllText(path);
        if (!text.Contains(from, StringComparison.Ordinal))
            throw new InvalidOperationException($"{file} does not contain {from}");
        File.WriteAllText(path, text.Replace(from, to, StringComparison.Ordinal));
    }
}
