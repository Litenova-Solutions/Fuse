using System.Globalization;
using System.Text.Json;
using Fuse.Dotnet.Processes;
namespace Fuse.Evals;

/// <summary>
///     The eval suites. Every measurement of Fuse goes through the fuse executable; the truth side is a real dotnet build
///     or dotnet test. The chart command renders site/assets/benefits.svg from the recorded results.
/// </summary>
internal static class Program
{
    private const string Usage = """
        usage: Fuse.Evals <suite> <repo> [--mutations N] [--seed S] [--solution path] [--fuse path]
                          [--cache file] [--truth-dir dir] [--cache-out file] [--part all|checks|main|agents]
                          [--failed-rounds] [--projects N --files M --changed K] [--gate]
                          [--callers N,N] [--heavy] [--worktrees N,N]
               Fuse.Evals bisect [repo] [--gate] [--fuse path]
               Fuse.Evals frontend [repo] [--gate] [--fuse path]
               Fuse.Evals cross-stack [repo] [--gate] [--fuse path]
               Fuse.Evals truth <correctness|selection> <repo> --out file [--shard K --shards N] [--cache file]
               Fuse.Evals key <correctness|selection> <repo> [--mutations N] [--seed S]
               Fuse.Evals chart
               Fuse.Evals clone <repo>
               Fuse.Evals clean
          suite: correctness | selection | latency | attribution | analyzers | scale | stale | concurrency | swarm | refactor | ide | bisect | frontend | cross-stack | all
          --gate: exit 1 when the suite's gate failures are not empty, so a job fails on its verdicts and not only on a
                 crash; without it every run that writes its result file exits 0
          repo:  fixture (generated under evals/.work/fixture), analyzer-fixture (generated under evals/.work/analyzer-fixture),
                 scale-fixture (generated under evals/.work/scale-fixture), a pinned repository name, or a path to a git repository
          truth: runs shard K of N of the truth side (the real dotnet build or dotnet test) and writes it to a file; the
                 suite run merges the files in --truth-dir and runs what is still missing. Without them it reads and
                 writes evals/.work/truth/<suite>-<repo>.json, so a second run on the same tree measures only Fuse
          key:   prints the key the truth is cached under: suite, repository tree, seed, count, SDK and eval code
          attribution: two writers whose breaking changes reach each other, checked through the post-edit hook
                 without and with sessions; no truth and no test runs
          analyzers: on analyzer-fixture, an analyzer that reads the whole project: whether it runs compilation-wide,
                 the post-edit hook and check times, the engine's peak and idle memory; no truth and no test runs
          scale: on scale-fixture, one cold check of every change in a large tree: wall time, files checked, the
                 engine's peak and idle memory; no truth and no test runs
          stale: on fixture, an error reported by the post-edit hook and fixed before the stop hook: whether the stop
                 delivers it again; no truth and no test runs
          concurrency: simultaneous callers from distinct sessions (post-edit checks, scoped checks, stops and test plans)
                 with a status probe per caller: queue and engine time, errors, timeouts, Busy answers, calls per
                 second, cold-start time and the engine's idle and peak working set; no truth. Levels are 1, 10,
                 25 and 50 on GitHub Actions and 100 and 200 more locally or with --heavy; --callers names them
          swarm: shared hypervisor RAM across git worktrees, zero-restore worktree checks, fuse slim, fuse check --brief,
                 fuse gate --brief --test, fuse judge (--combine/--race), fuse batch throughput, fuse graph/impact, and shadow tests.
                 Worktree totals are 4 and 16 on GitHub Actions and 64 more locally or with --heavy; --worktrees names them
          bisect: eight judge candidates with one planted bad candidate, judged with --combine --bisect; the report must
                 name exactly the planted candidate failing and every clean candidate green; no truth side
          frontend: TypeScript and Svelte 5 cases on the generated frontend fixture (or the named repository), measured
                 against tsc and the Svelte compiler; the repository argument is optional
          cross-stack: file inventory and graph/impact reach probes on a mixed .NET and TypeScript fixture (or the named
                 repository); the repository argument is optional
          refactor: outline skeleton and types with compression, refs of a cross-project symbol, rename and move
                 preview with apply and build confirmation; no truth and no test runs
          ide: real stdio LSP 3.17 session (cold ready, warm persisted-cache restart, hover, CodeLens, implementation,
                 declaration, definition, workspace/symbol, semanticTokens full/delta, incremental [introduced]
                 diagnostics, shared-engine PID reuse, RSS, and optional --compare-lsp baseline)
          --part: for latency, what to measure: all (the default); checks, the checks alone; main, the checks and
                 the test rounds; agents, the multi-agent scenario after the cold checks and body edits
          --failed-rounds: for selection on fixture, three fix-and-rerun rounds with fuse test --failed afterwards
          --projects, --files, --changed: for scale, the fixture size: projects, files per project, changed files
          clone: FluentValidation | NodaTime | Jellyfin | Polly, checked out at the pinned commit under
                 %LOCALAPPDATA%/fuse/evals/repos (outside this repository, so its build settings do not leak in)
          clean: deletes %LOCALAPPDATA%/fuse/evals, which holds every checkout; the generated fixture in
                 evals/.work/fixture and the result files in evals/results stay
        """;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<int> Main(string[] args)
    {
        if (args is ["chart"])
        {
            var root = FindFuseRoot();
            var target = Path.Combine(root, "site", "public", "assets", "benefits.svg");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, ChartRenderer.Render(root));
            Console.WriteLine($"wrote {Path.GetRelativePath(root, target)}");
            return 0;
        }

        if (args is ["clone", var wanted])
            return await CloneAsync(wanted);

        if (args is ["clean"])
            return CleanAsync();

        // The frontend and cross-stack suites measure a generated fixture, so their repository argument is
        // optional and they never take the .NET solution and restore path below.
        if (args.Length > 0 && args[0] is "frontend" or "cross-stack")
            return await RepoLessSuiteAsync(args[0], args.Skip(1).ToArray(), FindFuseRoot());

        // "truth <suite> <repo>" and "key <suite> <repo>" name the suite after the command.
        var command = args.Length > 0 && args[0] is "truth" or "key" ? args[0] : null;
        var rest = command is null ? args : args.Skip(1).ToArray();
        if (rest.Length == 0 || (command is not null && rest[0] is not ("correctness" or "selection")))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var suite = rest[0];
        // Bisect measures the generated fixture when no repository is named, so its options may start at once.
        var repoNamed = rest.Length >= 2 && !rest[1].StartsWith('-');
        if ((command is not null || suite != "bisect") && rest.Length < 2)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var options = Options((repoNamed ? rest.Skip(2) : rest.Skip(1)).ToArray());
        var fuseRoot = FindFuseRoot();
        var fuse = options.GetValueOrDefault("fuse") ?? DefaultFuse(fuseRoot);
        if (command is null && !File.Exists(fuse))
        {
            Console.Error.WriteLine($"fuse executable not found at {fuse}; build Fuse.slnx -c Release first or pass --fuse");
            return 2;
        }

        var repoPath = await ResolveAsync(repoNamed ? rest[1] : "fixture", fuseRoot, options);
        var solutionPath = options.GetValueOrDefault("solution") ?? DefaultSolution(repoPath);
        var repo = new EvalRepo(repoPath, fuse, solutionPath);
        var seed = int.Parse(options.GetValueOrDefault("seed") ?? "1", CultureInfo.InvariantCulture);
        int Mutations(string name) => int.Parse(options.GetValueOrDefault("mutations") ?? (name == "selection" ? "10" : "30"), CultureInfo.InvariantCulture);
        async Task<string> KeyAsync(string name) => TruthFile.KeyOf(fuseRoot, name, repo.Name, await TreeAsync(repoPath), seed, Mutations(name), await SdkAsync(repoPath));

        if (command == "key")
        {
            Console.WriteLine(await KeyAsync(suite));
            return 0;
        }

        var solution = SolutionInfo.Load(repoPath, solutionPath);
        Console.WriteLine($"repo {repoPath}, solution {solutionPath}: {solution.CodeProjects.Count} code project(s), {solution.TestProjects.Count} test project(s); fuse {fuse}");
        if (!await RestoreAsync(repoPath, solutionPath, solution))
        {
            Console.Error.WriteLine("restore failed");
            return 1;
        }

        if (command == "truth")
            return await TruthAsync(suite, repo, solution, await KeyAsync(suite), seed, Mutations(suite), options);

        var gateFailed = false;
        var suites = suite == "all" ? new[] { "correctness", "selection", "latency", "swarm" } : [suite];
        foreach (var name in suites)
        {
            object result;
            if (name == "latency")
            {
                result = await LatencySuite.RunAsync(repo, solution, options.GetValueOrDefault("part") ?? "all");
            }
            else if (name == "attribution")
            {
                result = await AttributionSuite.RunAsync(repo, solution);
            }
            else if (name == "analyzers")
            {
                result = await AnalyzerSuite.RunAsync(repo);
            }
            else if (name == "scale")
            {
                var (projects, files, changed) = ScaleFixture.Args(options);
                result = await ScaleSuite.RunAsync(repo, solution, projects, files, changed);
            }
            else if (name == "stale")
            {
                result = await HookStaleness.RunAsync(repo, solution);
            }
            else if (name == "concurrency")
            {
                var counts = ConcurrencySuite.CallerCountsFor(options.GetValueOrDefault("callers"), options.ContainsKey("heavy"));
                result = await ConcurrencySuite.RunAsync(repo, solution, counts);
            }
            else if (name == "swarm")
            {
                var totals = SwarmSuite.WorktreeTotalsFor(options.GetValueOrDefault("worktrees"), options.ContainsKey("heavy"));
                result = await SwarmSuite.RunAsync(repo, solution, totals);
            }
            else if (name == "bisect")
            {
                result = await BisectSuite.RunAsync(repo, solution);
            }
            else if (name == "refactor")
            {
                result = await NavigationRefactorSuite.RunAsync(repo, solution);
            }
            else if (name == "ide")
            {
                result = await IdeSuite.RunAsync(repo, solution, options.GetValueOrDefault("compare-lsp"), options.GetValueOrDefault("compare-lsp-args"));
            }
            else
            {
                var truth = await TruthForAsync(name, repo, solution, await KeyAsync(name), seed, Mutations(name), options, fuseRoot);
                result = name switch
                {
                    "correctness" => await CorrectnessSuite.RunAsync(repo, solution, truth),
                    "selection" => await SelectionSuite.RunAsync(repo, solution, truth, options.ContainsKey("failed-rounds")),
                    _ => throw new ArgumentException($"unknown suite {name}"),
                };
            }

            var file = Path.Combine(fuseRoot, "evals", "results", $"{name}-{repo.Name}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(result, Json));
            Console.WriteLine($"wrote {Path.GetRelativePath(fuseRoot, file)}");
            if (options.ContainsKey("gate"))
            {
                var failures = GateFailuresFor(name, result);
                if (failures.Count > 0)
                {
                    gateFailed = true;
                    Console.Error.WriteLine($"gate failed for {name}: {string.Join("; ", failures)}");
                }
            }
        }

        return gateFailed ? 1 : 0;
    }

    /// <summary>
    ///     Runs a frontend or cross-stack suite, which measures a generated fixture unless an existing directory
    ///     is named: <paramref name="suite"/> is <c>frontend</c> or <c>cross-stack</c>, <paramref name="rest"/> is
    ///     everything after it (an optional repository and the options), and the result file and gate exit code
    ///     follow the same rules as every other suite.
    /// </summary>
    private static async Task<int> RepoLessSuiteAsync(string suite, string[] rest, string fuseRoot)
    {
        var repoNamed = rest.Length >= 1 && !rest[0].StartsWith('-');
        var named = repoNamed ? rest[0] : null;
        var options = Options((repoNamed ? rest.Skip(1) : rest).ToArray());
        var fuse = options.GetValueOrDefault("fuse") ?? DefaultFuse(fuseRoot);
        if (!File.Exists(fuse))
        {
            Console.Error.WriteLine($"fuse executable not found at {fuse}; build Fuse.slnx -c Release first or pass --fuse");
            return 2;
        }

        var namedDirectory = named is not null && Directory.Exists(Path.GetFullPath(named)) ? Path.GetFullPath(named) : null;
        var directory = namedDirectory ?? await (suite == "frontend" ? FrontendSuite.FixtureAsync(fuseRoot) : CrossStackSuite.FixtureAsync(fuseRoot));
        var repo = new EvalRepo(directory, fuse, directory);
        var result = suite == "frontend" ? await FrontendSuite.RunAsync(repo) : await CrossStackSuite.RunAsync(repo);
        var file = Path.Combine(fuseRoot, "evals", "results", $"{suite}-{repo.Name}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(result, Json));
        Console.WriteLine($"wrote {Path.GetRelativePath(fuseRoot, file)}");
        if (!options.ContainsKey("gate"))
            return 0;
        var failures = GateFailuresFor(suite, result);
        if (failures.Count > 0)
        {
            Console.Error.WriteLine($"gate failed for {suite}: {string.Join("; ", failures)}");
            return 1;
        }

        return 0;
    }

    /// <summary>
    ///     The gate failures of one suite's <paramref name="result"/>: the failures the suite recorded itself when
    ///     it carries them, else the verdict counts its result summary names (false-green and false-red cases for
    ///     correctness, missed cases for selection), and a tree that is not clean after the suite. A result with
    ///     none of those shapes has no failures to report here.
    /// </summary>
    private static List<string> GateFailuresFor(string name, object result)
    {
        var failures = new List<string>();
        if (Property(result, "gateFailures") is System.Collections.IEnumerable recorded && recorded is not string)
            failures.AddRange(recorded.Cast<object>().Select(f => f.ToString() ?? ""));
        else if (Property(result, "GateFailures") is System.Collections.IEnumerable recordedPascal && recordedPascal is not string)
            failures.AddRange(recordedPascal.Cast<object>().Select(f => f.ToString() ?? ""));
        if (name == "correctness")
        {
            if (IntProperty(result, "falseGreen") > 0)
                failures.Add($"{IntProperty(result, "falseGreen")} false-green case(s)");
            if (IntProperty(result, "falseRedCases") > 0)
                failures.Add($"{IntProperty(result, "falseRedCases")} false-red case(s)");
        }

        if (name == "selection" && IntProperty(result, "missedCases") > 0)
            failures.Add($"{IntProperty(result, "missedCases")} missed case(s)");
        if (Property(result, "treeCleanAfter") is false || Property(result, "TreeCleanAfter") is false)
            failures.Add("the tree is not clean after the suite");
        return failures;
    }

    /// <summary>One property of <paramref name="result"/> by exact name, or null when it carries none.</summary>
    private static object? Property(object result, string name) => result.GetType().GetProperty(name)?.GetValue(result);

    /// <summary>One integer property of <paramref name="result"/> by exact name, or 0 when it carries none.</summary>
    private static int IntProperty(object result, string name) => Property(result, name) is int value ? value : 0;

    /// <summary>
    ///     The complete truth for a suite: the cached file (<c>--cache</c>, or the one under <c>evals/.work/truth</c>), then
    ///     the shard files in <c>--truth-dir</c>, then whatever is still missing, run here. The result is saved to
    ///     <c>--cache-out</c> (or back to the cache), so the next run reads it.
    /// </summary>
    private static async Task<TruthFile> TruthForAsync(string suite, EvalRepo repo, SolutionInfo solution, string key, int seed, int count, Dictionary<string, string> options, string fuseRoot)
    {
        var cache = options.GetValueOrDefault("cache") ?? Path.Combine(fuseRoot, "evals", ".work", "truth", $"{suite}-{repo.Name}.json");
        var truth = TruthFile.Load(cache, key) ?? new TruthFile { Key = key, Suite = suite, Repo = repo.Name, Seed = seed, Count = count };
        if (options.GetValueOrDefault("truth-dir") is { } directory && Directory.Exists(directory))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                if (TruthFile.Load(path, key) is { } shard)
                    truth.Merge(shard);
                else
                    Console.WriteLine($"[truth] {path} is not the truth for {key}; left out");
            }
        }

        if (!truth.IsComplete)
            await TruthRunner.FillAsync(truth, repo, solution, head: true, cases: null, Origin(options));
        truth.Save(options.GetValueOrDefault("cache-out") ?? cache);
        Console.WriteLine($"[truth] {key}: from {string.Join("; ", truth.Origins())}");
        return truth;
    }

    /// <summary>
    ///     Runs one shard of the truth side: shard <c>--shard</c> of <c>--shards</c>, numbered from 0. For the selection suite
    ///     with more than one shard, shard 0 runs HEAD's full test run alone, which takes as long as several cases, and the
    ///     cases go round the other shards; otherwise shard 0 also runs HEAD and the cases go round every shard.
    /// </summary>
    private static async Task<int> TruthAsync(string suite, EvalRepo repo, SolutionInfo solution, string key, int seed, int count, Dictionary<string, string> options)
    {
        var shard = int.Parse(options.GetValueOrDefault("shard") ?? "0", CultureInfo.InvariantCulture);
        var shards = int.Parse(options.GetValueOrDefault("shards") ?? "1", CultureInfo.InvariantCulture);
        var output = options.GetValueOrDefault("out") ?? throw new ArgumentException("truth needs --out <file>");
        var truth = (options.GetValueOrDefault("cache") is { } cache ? TruthFile.Load(cache, key) : null)
            ?? new TruthFile { Key = key, Suite = suite, Repo = repo.Name, Seed = seed, Count = count };
        var headAlone = suite == "selection" && shards > 1;
        Func<int, bool> mine = headAlone
            ? index => shard > 0 && index % (shards - 1) == shard - 1
            : index => index % shards == shard;
        await TruthRunner.FillAsync(truth, repo, solution, head: shard == 0, mine, Origin(options));
        truth.Save(output);
        Console.WriteLine($"[truth] shard {shard} of {shards} for {key} written to {output}");
        return 0;
    }

    /// <summary>Where the truth is measured, as each answer records it: the GitHub Actions run and job, or this machine.</summary>
    private static string Origin(Dictionary<string, string> options)
    {
        var run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        var shard = options.GetValueOrDefault("shard") is { } s ? $", shard {s}" : "";
        return run is null ? "local" : $"GitHub Actions run {run}, job {Environment.GetEnvironmentVariable("GITHUB_JOB")}{shard}";
    }

    /// <summary>The git tree of HEAD, which names the repository's content whatever commit it is on.</summary>
    private static async Task<string> TreeAsync(string repoPath)
    {
        var result = await GitAsync(repoPath, "rev-parse", "HEAD^{tree}");
        return result.ExitCode == 0 ? result.Output.Trim() : throw new InvalidOperationException($"no HEAD tree in {repoPath}: {result.Output}");
    }

    /// <summary>The SDK version <c>dotnet</c> picks in the repository, which is the one the truth side builds with.</summary>
    private static async Task<string> SdkAsync(string repoPath)
    {
        var result = await ProcessRunner.RunAsync("dotnet", ["--version"], repoPath, CancellationToken.None);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"dotnet --version failed in {repoPath}: {result.Output}");
        var version = result.Output.Trim();
        return Environment.GetEnvironmentVariable("FUSE_EVAL_MSBUILD_MT") == "1" ? $"{version}-mt" : version;
    }

    /// <summary>
    ///     Restores the solution, then every project on disk that the solution leaves out. Fuse reads every project it
    ///     finds in the working tree, not only the solution's, and refuses to answer while one of them is unrestored, so a
    ///     restore that stops at the solution leaves the repository in a state no user would be in.
    /// </summary>
    private static async Task<bool> RestoreAsync(string repoPath, string solutionPath, SolutionInfo solution)
    {
        var restore = await ProcessRunner.RunAsync("dotnet", ["restore", solutionPath, "-nologo", "-v:q"], repoPath, CancellationToken.None);
        if (restore.ExitCode != 0)
        {
            Console.Error.WriteLine(restore.Output);
            return false;
        }

        var outside = ProjectsOutside(repoPath, solution);
        var restored = new List<string>();
        var skipped = new List<string>();
        foreach (var project in outside)
        {
            var result = await ProcessRunner.RunAsync("dotnet", ["restore", project, "-nologo", "-v:q"], repoPath, CancellationToken.None);
            if (result.ExitCode != 0)
            {
                skipped.Add(Path.GetRelativePath(repoPath, project));
                continue;
            }

            restored.Add(Path.GetFileName(project));
        }

        if (restored.Count > 0)
            Console.WriteLine($"restored {restored.Count} project(s) outside {solutionPath}: {string.Join(", ", restored)}");
        if (skipped.Count > 0)
            Console.WriteLine($"skipped {skipped.Count} non-solution project(s) that could not restore: {string.Join(", ", skipped)}");
        return true;
    }

    /// <summary>
    ///     Deletes the evals' state directory, which holds the cloned checkouts. The generated fixture lives in the Fuse
    ///     checkout and stays, and so do the result files, since they are what the documentation quotes.
    /// </summary>
    private static int CleanAsync()
    {
        if (!Directory.Exists(PinnedRepo.StateDirectory))
        {
            Console.WriteLine($"nothing to clean at {PinnedRepo.StateDirectory}");
            return 0;
        }

        PinnedRepo.Clean();
        Console.WriteLine($"removed {PinnedRepo.StateDirectory}");
        return 0;
    }

    /// <summary>Project files under the repository that the solution does not list, in a stable order.</summary>
    private static List<string> ProjectsOutside(string repoPath, SolutionInfo solution)
    {
        var listed = solution.Projects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(repoPath, "*.csproj", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(repoPath, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment is "bin" or "obj" or "node_modules" || segment.StartsWith('.')))
            .Where(f => !IsUnderTemplateConfig(repoPath, f))
            .Where(f => !listed.Contains(Path.GetFullPath(f)))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsUnderTemplateConfig(string repoPath, string projectPath)
    {
        var root = Path.GetFullPath(repoPath);
        var current = Path.GetDirectoryName(Path.GetFullPath(projectPath));
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current, ".template.config")))
                return true;
            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
                break;
            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    /// <summary>The repository to measure: a generated fixture, a pinned repository already cloned, or any path.</summary>
    private static async Task<string> ResolveAsync(string nameOrPath, string fuseRoot, Dictionary<string, string> options)
    {
        if (nameOrPath == "fixture")
            return await FixtureGenerator.CreateAsync(Path.Combine(fuseRoot, "evals", ".work", "fixture"));
        if (nameOrPath == "analyzer-fixture")
            return await AnalyzerFixture.CreateAsync(Path.Combine(fuseRoot, "evals", ".work", "analyzer-fixture"));
        if (nameOrPath == "scale-fixture")
        {
            var (projects, files, changed) = ScaleFixture.Args(options);
            return await ScaleFixture.CreateAsync(Path.Combine(fuseRoot, "evals", ".work", "scale-fixture"), projects, files, changed);
        }

        if (PinnedRepo.Find(nameOrPath) is { } pinned && Directory.Exists(pinned.WorkPath()))
            return pinned.WorkPath();
        return Path.GetFullPath(nameOrPath);
    }

    /// <summary>
    ///     Checks a pinned repository out under the evals' own state directory at its commit, from its remote or from a
    ///     local clone it cannot be cloned from, and copies the files the build needs that git does not carry. A checkout
    ///     already at that commit is left alone, so re-running this costs nothing.
    /// </summary>
    private static async Task<int> CloneAsync(string name)
    {
        if (PinnedRepo.Find(name) is not { Commit: { Length: > 0 } commit } pinned)
        {
            Console.Error.WriteLine($"no pinned repository called {name}; clone one of {string.Join(", ", PinnedRepo.All.Select(r => r.Name))}");
            return 2;
        }

        var path = pinned.WorkPath();
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        var head = Directory.Exists(Path.Combine(path, ".git")) ? await GitAsync(path, "rev-parse", "HEAD") : null;
        if (head is not { ExitCode: 0 } || head.Output.Trim() != commit)
        {
            if (head is null)
                await GitOrFail(parent, "clone", "--quiet", pinned.Url ?? throw new ArgumentException($"{pinned.Name} has no source"), path);
            else
                await GitOrFail(path, "fetch", "--quiet", "origin");
            await GitOrFail(path, "checkout", "--quiet", "--detach", commit);
        }

        // The pinned repositories name their own SDK in global.json, which wins over any SDK the runner installs. To
        // measure another SDK, the checkout gets one local commit on top of the pinned one that names it, so the tree
        // stays clean and Fuse sees the setting as part of HEAD rather than as a change.
        var evalSdk = Environment.GetEnvironmentVariable("FUSE_EVAL_SDK");
        if (evalSdk is { Length: > 0 } && !evalSdk.StartsWith("10.", StringComparison.Ordinal))
        {
            await GitOrFail(path, "checkout", "--quiet", "--force", "--detach", commit);
            await PinSdkAsync(path, evalSdk);
            var pinnedNow = await GitAsync(path, "rev-parse", "HEAD~1");
            Console.WriteLine($"{pinned.Name} at {commit} with SDK {evalSdk} pinned in {path}");
            return pinnedNow.Output.Trim() == commit ? 0 : 1;
        }

        var now = await GitAsync(path, "rev-parse", "HEAD");
        Console.WriteLine($"{pinned.Name} at {now.Output.Trim()} in {path}");
        return now.Output.Trim() == commit ? 0 : 1;
    }

    /// <summary>
    ///     Commits a global.json that names the major version of <paramref name="evalSdk"/> (like <c>11.0.x</c>), keeping
    ///     every other setting the repository's global.json holds.
    /// </summary>
    private static async Task PinSdkAsync(string path, string evalSdk)
    {
        var major = evalSdk.Split('.')[0];
        var file = Path.Combine(path, "global.json");
        var json = File.Exists(file)
            ? System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
            : new System.Text.Json.Nodes.JsonObject();
        json["sdk"] = new System.Text.Json.Nodes.JsonObject
        {
            ["version"] = $"{major}.0.100",
            ["rollForward"] = "latestFeature",
        };
        await File.WriteAllTextAsync(file, json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
        await GitOrFail(path, "add", "global.json");
        // A fixed date makes the commit the same in every job, so results from separate jobs name one commit.
        Environment.SetEnvironmentVariable("GIT_AUTHOR_DATE", "2000-01-01T00:00:00Z");
        Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", "2000-01-01T00:00:00Z");
        await GitOrFail(path, "-c", "user.name=Fuse evals", "-c", "user.email=evals@fuse.invalid", "commit", "--quiet", "--no-verify", "-m", $"Pin SDK {major} for the evals");
    }

    private static async Task<ProcessResult> GitAsync(string workingDirectory, params string[] args) =>
        await ProcessRunner.RunAsync("git", args, workingDirectory, CancellationToken.None);

    private static async Task GitOrFail(string workingDirectory, params string[] args)
    {
        var result = await GitAsync(workingDirectory, args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed:\n{result.Output}");
    }

    /// <summary>
    ///     The <c>--name value</c> pairs after the suite and repository, by name without the dashes. A flag with no value,
    ///     last or before another flag, reads as <c>true</c>, so <c>--failed-rounds</c> needs no argument.
    /// </summary>
    private static Dictionary<string, string> Options(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i].TrimStart('-');
            if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
            {
                result[key] = args[i + 1];
                i++;
            }
            else
            {
                result[key] = "true";
            }
        }

        return result;
    }

    private static string FindFuseRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Fuse.slnx")))
                return dir.FullName;
        }

        return Environment.CurrentDirectory;
    }

    private static string DefaultFuse(string fuseRoot)
    {
        var exe = OperatingSystem.IsWindows() ? "fuse.exe" : "fuse";
        var release = Path.Combine(fuseRoot, "src", "Fuse", "bin", "Release", "net11.0", "publish", exe);
        if (File.Exists(release))
            return release;
        var releaseBin = Path.Combine(fuseRoot, "src", "Fuse", "bin", "Release", "net11.0", exe);
        if (File.Exists(releaseBin))
            return releaseBin;
        var debug = Path.Combine(fuseRoot, "src", "Fuse", "bin", "Debug", "net11.0", exe);
        if (File.Exists(debug))
            return debug;
        // A managed build downloaded on another operating system ships no runnable apphost for this one, only
        // fuse.dll: run that through dotnet behind a small shim, so the default needs no --fuse argument.
        var dll = Path.Combine(fuseRoot, "src", "Fuse", "bin", "Release", "net11.0", "publish", "fuse.dll");
        if (!File.Exists(dll))
            dll = Path.Combine(fuseRoot, "src", "Fuse", "bin", "Release", "net11.0", "fuse.dll");
        return !OperatingSystem.IsWindows() && File.Exists(dll) ? ManagedShim(dll) : debug;
    }

    /// <summary>A shim script in a temporary directory that runs <paramref name="dll"/> through <c>dotnet</c>, executable, for callers that launch the fuse path directly.</summary>
    private static string ManagedShim(string dll)
    {
        var tag = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dll)))[..8];
        var directory = Path.Combine(Path.GetTempPath(), $"fuse-evals-shim-{tag}");
        Directory.CreateDirectory(directory);
        var shim = Path.Combine(directory, "fuse");
        File.WriteAllText(shim, $"#!/bin/sh\nexec dotnet \"{dll}\" \"$@\"\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return shim;
    }

    /// <summary>The solution to build: the pinned one for a known repository, else the only solution at the root.</summary>
    private static string DefaultSolution(string repo)
    {
        if (PinnedRepo.Find(Path.GetFileName(repo)) is { } pinned && File.Exists(Path.Combine(repo, pinned.Solution)))
            return pinned.Solution;

        var candidates = Directory.GetFiles(repo, "*.sln*").Select(Path.GetFileName).OfType<string>().ToList();
        return candidates.Count == 1 ? candidates[0] : throw new ArgumentException($"pass --solution; found {string.Join(", ", candidates)}");
    }
}
