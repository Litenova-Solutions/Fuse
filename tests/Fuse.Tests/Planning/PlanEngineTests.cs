using Fuse.Engine.Routing;
using Fuse.Graph;
using Fuse.Identity;
using Fuse.Paths;
using Fuse.Planning;
using Fuse.Planning.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Tests.Planning;

/// <summary>
///     The wave partitioner upgraded with line costs, critical-path scheduling, oversized-component cuts, and
///     parallel Wave 0 contract slices; the glob overlap prover and pattern compressor; the plan compiler; the
///     fsynced plan ledger store with torn-line recovery and claim reconciliation; and the engine plan route
///     over a seeded store. Expected wave numbers assume Wave 0 holds shared contracts when the plan has any,
///     and parallel waves count upward from there, or from 0 when it has none.
/// </summary>
public class PlanEngineTests
{
    private static WavePartitioner.FileNode Node(
        string path,
        bool contract = false,
        string? project = null,
        int lines = 0,
        string[]? references = null,
        string[]? syntaxOnly = null) =>
        new(path, project, contract, references ?? [], lines, syntaxOnly ?? []);

    private static string[] AllFiles(PartitionPlan plan) =>
        [.. plan.Waves.SelectMany(wave => wave.Partitions).SelectMany(slice => slice.Files).OrderBy(path => path, StringComparer.Ordinal)];

    private static WorkerPartition SliceOf(PartitionPlan plan, string file) =>
        plan.Waves.SelectMany(wave => wave.Partitions).Single(slice => slice.Files.Contains(file));

    private static string Describe(PartitionPlan plan) => string.Join("\n", plan.Waves.Select(wave =>
        $"{wave.Wave}:{wave.Role}:" + string.Join(";", wave.Partitions.Select(slice =>
            $"{slice.Name}=[{string.Join(",", slice.Files)}]cost={slice.Cost}deps={string.Join(",", slice.Dependencies)}key={slice.StableKey}"))));

    [Fact]
    public void Empty_input_partitions_to_no_waves()
    {
        var plan = WavePartitioner.Build([], 8);

        Assert.Equal(0, plan.TotalFiles);
        Assert.Empty(plan.SharedContracts);
        Assert.Empty(plan.Waves);
        Assert.Empty(plan.SessionsTsv);
        Assert.Empty(plan.GuardsTsv);
        Assert.Empty(plan.CutEdges);
        Assert.Equal(64, plan.TreeHash.Length);
        Assert.Equal("0 file(s) partitioned into 0 wave(s), 0 worker slice(s), 0 shared contract(s)", plan.Summary);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65)]
    public void Workers_outside_1_to_64_are_refused_by_the_partition_bound(int workers) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => { WavePartitioner.Build([], workers); });

    [Fact]
    public void Null_files_are_refused() =>
        Assert.Throws<ArgumentNullException>(() => { WavePartitioner.Build(null!, 8); });

    [Fact]
    public void Shared_contract_referenced_from_two_clusters_lands_in_wave_zero_with_dependencies()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Contracts/IOrder.cs", contract: true, project: "Lib"),
            Node("Lib/A.cs", project: "Lib", references: ["Contracts/IOrder.cs"]),
            Node("Lib/B.cs", project: "Lib", references: ["Contracts/IOrder.cs"]),
        ],
        8);

        Assert.Equal(3, plan.TotalFiles);
        Assert.Equal(["Contracts/IOrder.cs"], plan.SharedContracts);
        Assert.Equal("3 file(s) partitioned into 2 wave(s), 3 worker slice(s), 1 shared contract(s)", plan.Summary);
        var contracts = Assert.Single(plan.Waves[0].Partitions);
        Assert.Equal("w0-contracts", contracts.Name);
        Assert.Equal(["Contracts/IOrder.cs"], contracts.Files);
        Assert.Equal(["Lib"], contracts.Projects);
        Assert.Equal(["w0-contracts"], SliceOf(plan, "Lib/A.cs").Dependencies);
        Assert.Equal(["w0-contracts"], SliceOf(plan, "Lib/B.cs").Dependencies);
        Assert.Empty(contracts.Dependencies);
        Assert.Equal(
            ["w0-contracts\tContracts/IOrder.cs", "w1-slice-1\tLib/A.cs", "w1-slice-2\tLib/B.cs"],
            plan.SessionsTsv);
        Assert.Equal(["contracts\tContracts/IOrder.cs"], plan.GuardsTsv);
        Assert.Equal(["Contracts/IOrder.cs", "Lib/A.cs", "Lib/B.cs"], AllFiles(plan));
    }

    [Fact]
    public void Contract_referenced_by_one_file_is_not_shared()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Contracts/IOrder.cs", contract: true),
            Node("Lib/A.cs", references: ["Contracts/IOrder.cs"]),
        ],
        8);

        Assert.Empty(plan.SharedContracts);
        Assert.Equal("parallel", plan.Waves[0].Role);
        Assert.Equal(["Contracts/IOrder.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["w0-slice-1"], SliceOf(plan, "Lib/A.cs").Dependencies);
    }

    [Fact]
    public void Multiple_shared_contracts_run_as_parallel_wave_zero_slices()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Contracts/IOne.cs", contract: true),
            Node("Contracts/ITwo.cs", contract: true),
            Node("Lib/A.cs", references: ["Contracts/IOne.cs", "Contracts/ITwo.cs"]),
            Node("Lib/B.cs", references: ["Contracts/IOne.cs", "Contracts/ITwo.cs"]),
        ],
        8);

        var waveZero = plan.Waves[0];
        Assert.Equal("contracts", waveZero.Role);
        Assert.Equal(["w0-contracts-1", "w0-contracts-2"], waveZero.Partitions.Select(slice => slice.Name).ToArray());
        Assert.Equal(["w0-contracts-1", "w0-contracts-2"], SliceOf(plan, "Lib/A.cs").Dependencies);
        Assert.Empty(SliceOf(plan, "Contracts/IOne.cs").Dependencies);
        Assert.Equal(["Contracts/IOne.cs", "Contracts/ITwo.cs"], plan.SharedContracts);
    }

    [Fact]
    public void Dependency_chain_layers_dependencies_into_earlier_waves()
    {
        var plan = WavePartitioner.Build(
        [
            Node("A.cs", references: ["B.cs"]),
            Node("B.cs", references: ["C.cs"]),
            Node("C.cs"),
        ],
        8);

        Assert.Equal([0, 1, 2], plan.Waves.Select(wave => wave.Wave).ToArray());
        Assert.Equal(["C.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["B.cs"], Assert.Single(plan.Waves[1].Partitions).Files);
        Assert.Equal(["A.cs"], Assert.Single(plan.Waves[2].Partitions).Files);
        Assert.Equal(["w0-slice-1"], SliceOf(plan, "B.cs").Dependencies);
        Assert.Equal(["w1-slice-1"], SliceOf(plan, "A.cs").Dependencies);
    }

    [Fact]
    public void Small_cycle_stays_in_one_slice_without_a_cut()
    {
        var plan = WavePartitioner.Build(
        [
            Node("A.cs", references: ["B.cs"]),
            Node("B.cs", references: ["A.cs"]),
            Node("C.cs", references: ["A.cs"]),
        ],
        8);

        Assert.Empty(plan.CutEdges);
        Assert.Equal(["A.cs", "B.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["C.cs"], Assert.Single(plan.Waves[1].Partitions).Files);
    }

    [Fact]
    public void Line_costs_balance_slices_by_work_not_file_count()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Big.cs", lines: 100),
            Node("S1.cs", lines: 1),
            Node("S2.cs", lines: 1),
        ],
        2);

        var slices = Assert.Single(plan.Waves).Partitions;
        Assert.Equal(2, slices.Length);
        Assert.Equal(["Big.cs"], slices[0].Files);
        Assert.Equal(100, slices[0].Cost);
        Assert.Equal(["S1.cs", "S2.cs"], slices[1].Files);
        Assert.Equal(2, slices[1].Cost);
    }

    [Fact]
    public void Critical_path_schedules_the_head_of_the_longest_chain_first()
    {
        var plan = WavePartitioner.Build(
        [
            Node("W.cs", lines: 10),
            Node("X1.cs", lines: 10),
            Node("X2.cs", lines: 10),
            Node("Y.cs", lines: 10, references: ["X1.cs"]),
            Node("Z.cs", lines: 10, references: ["Y.cs"]),
        ],
        2);

        var firstWave = plan.Waves[0].Partitions;
        Assert.Equal(["X1.cs", "X2.cs"], firstWave[0].Files);
        Assert.Equal(["W.cs"], firstWave[1].Files);
    }

    [Fact]
    public void Oversized_cycle_ring_splits_with_one_weakest_cut()
    {
        var files = Enumerable.Range(0, 20)
            .Select(i => Node($"F{i:D2}.cs", references: [$"F{(i + 1) % 20:D2}.cs"]))
            .ToArray();

        var plan = WavePartitioner.Build(files, 2);

        var cut = Assert.Single(plan.CutEdges);
        Assert.Equal("F00.cs", cut.FromPath);
        Assert.Equal("F01.cs", cut.ToPath);
        Assert.Equal("weakest_weight", cut.Reason);
        Assert.Equal(20, plan.TotalFiles);
        Assert.Equal(20, AllFiles(plan).Length);
        Assert.Equal(AllFiles(plan).Distinct(StringComparer.Ordinal).Count(), AllFiles(plan).Length);
    }

    [Fact]
    public void Syntax_only_edge_is_cut_before_a_semantic_edge_in_an_oversized_cycle()
    {
        var files = Enumerable.Range(0, 20)
            .Select(i => Node($"F{i:D2}.cs", references: [$"F{(i + 1) % 20:D2}.cs"]))
            .ToArray();
        files[5] = Node("F05.cs", references: ["F06.cs"], syntaxOnly: ["F06.cs"]);

        var plan = WavePartitioner.Build(files, 2);

        var cut = Assert.Single(plan.CutEdges);
        Assert.Equal("F05.cs", cut.FromPath);
        Assert.Equal("F06.cs", cut.ToPath);
        Assert.Equal("syntax_only", cut.Reason);
    }

    [Fact]
    public void Workers_cap_slices_per_wave()
    {
        var files = Enumerable.Range(1, 10).Select(n => Node($"F{n}.cs")).ToArray();

        var slices = Assert.Single(WavePartitioner.Build(files, 2).Waves).Partitions;

        Assert.Equal(2, slices.Length);
        Assert.Equal([5, 5], slices.Select(slice => slice.Files.Length).ToArray());
    }

    [Fact]
    public void Unknown_self_and_duplicate_references_do_not_change_the_partition()
    {
        var plan = WavePartitioner.Build(
        [
            Node("A.cs", references: ["A.cs", "Missing.cs", "B.cs", "B.cs"]),
            Node("A.cs"),
            Node("B.cs"),
        ],
        8);

        Assert.Equal(2, plan.TotalFiles);
        Assert.Equal(["B.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["A.cs"], Assert.Single(plan.Waves[1].Partitions).Files);
    }

    [Fact]
    public void Input_order_does_not_change_the_plan()
    {
        WavePartitioner.FileNode[] files =
        [
            Node("Contracts/IOrder.cs", contract: true, project: "Lib", lines: 4),
            Node("Lib/A.cs", project: "Lib", lines: 9, references: ["Contracts/IOrder.cs"]),
            Node("Lib/B.cs", project: "App", lines: 7, references: ["Contracts/IOrder.cs", "Lib/A.cs"]),
            Node("App/C.cs", project: "App", lines: 3),
        ];

        var forward = WavePartitioner.Build(files, 2);
        var reversed = WavePartitioner.Build([.. files.Reverse()], 2);

        Assert.Equal(Describe(forward), Describe(reversed));
        Assert.Equal(forward.TreeHash, reversed.TreeHash);
        Assert.Equal(forward.SessionsTsv, reversed.SessionsTsv);
    }

    [Fact]
    public void Slice_projects_are_the_sorted_distinct_owners_of_their_files()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Lib/A.cs", project: "Lib"),
            Node("App/C.cs", project: "App"),
        ],
        1);

        var slice = Assert.Single(Assert.Single(plan.Waves).Partitions);
        Assert.Equal(["App", "Lib"], slice.Projects);
    }

    [Fact]
    public void Every_file_is_owned_exactly_once_and_patterns_match_files()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Contracts/IOrder.cs", contract: true),
            Node("Lib/A.cs", references: ["Contracts/IOrder.cs"]),
            Node("Lib/B.cs", references: ["Contracts/IOrder.cs", "Lib/A.cs"]),
            Node("Lib/C.cs", references: ["Lib/B.cs"]),
        ],
        2);

        var owned = plan.Waves.SelectMany(wave => wave.Partitions).SelectMany(slice => slice.Files).ToArray();
        Assert.Equal(4, owned.Length);
        Assert.Equal(owned.Distinct(StringComparer.Ordinal).Count(), owned.Length);
        Assert.All(
            plan.Waves.SelectMany(wave => wave.Partitions),
            slice => Assert.Equal(slice.Files, slice.Patterns));
        Assert.All(
            plan.Waves.SelectMany(wave => wave.Partitions),
            slice => Assert.False(slice.Files.Length == 0));
    }

    [Fact]
    public void Stable_key_is_order_and_case_independent_but_file_set_sensitive()
    {
        var first = WavePartitioner.ComputeStableKey(["Lib/B.cs", "Lib/A.cs"]);
        var second = WavePartitioner.ComputeStableKey(["lib/a.cs", "LIB/B.CS"]);
        var other = WavePartitioner.ComputeStableKey(["Lib/A.cs"]);

        Assert.Equal(16, first.Length);
        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
    }

    [Fact]
    public void Tree_hash_folds_path_case_but_not_line_counts()
    {
        var upper = WavePartitioner.ComputeTreeHash(
        [
            Node("Lib/A.cs", project: "Lib", lines: 10, references: ["Lib/B.cs"]),
            Node("Lib/B.cs", project: "Lib", lines: 3),
        ]);
        var lower = WavePartitioner.ComputeTreeHash(
        [
            Node("lib/b.cs", project: "lib", lines: 3),
            Node("LIB/A.CS", project: "LIB", lines: 10, references: ["lib/b.cs"]),
        ]);
        var differentLines = WavePartitioner.ComputeTreeHash(
        [
            Node("Lib/A.cs", project: "Lib", lines: 11, references: ["Lib/B.cs"]),
            Node("Lib/B.cs", project: "Lib", lines: 3),
        ]);

        Assert.Equal(upper, lower);
        Assert.NotEqual(upper, differentLines);
    }

    [Theory]
    [InlineData("src/**", "src/App.cs", true)]
    [InlineData("src", "src/**", true)]
    [InlineData("src/**", "src", true)]
    [InlineData("src/*.cs", "src/App.cs", true)]
    [InlineData("a/**/b", "a/x/b", true)]
    [InlineData("a/**/b", "a/b", true)]
    [InlineData("**", "Lib/A.cs", true)]
    [InlineData("src/**", "src/*.cs", true)]
    [InlineData("src/**", "other/**", false)]
    [InlineData("src/*.cs", "src/*.md", false)]
    [InlineData("a/b", "a/c", false)]
    [InlineData("src/*.cs", "lib/*.cs", false)]
    [InlineData("Lib/**", "lib/a.cs", false)]
    public void Glob_overlap_prover_decides_common_paths(string first, string second, bool expected) =>
        Assert.Equal(expected, GlobOverlapProver.Overlaps(first, second, caseSensitive: true));

    [Fact]
    public void Glob_overlap_prover_respects_the_filesystem_case_rule()
    {
        Assert.False(GlobOverlapProver.Overlaps("Lib/**", "lib/a.cs", caseSensitive: true));
        Assert.True(GlobOverlapProver.Overlaps("Lib/**", "lib/a.cs", caseSensitive: false));
        Assert.True(GlobOverlapProver.Overlaps("LIB/A.CS", "lib/a.cs", caseSensitive: false));
        Assert.False(GlobOverlapProver.Overlaps("LIB/A.CS", "lib/a.cs", caseSensitive: true));
    }

    [Fact]
    public void Glob_overlap_prover_refuses_negation_and_traversal_explicitly()
    {
        Assert.False(GlobOverlapProver.Validate("!src/**", out var negationError));
        Assert.Contains("negation", negationError, StringComparison.Ordinal);
        Assert.False(GlobOverlapProver.Validate("src/../etc", out var traversalError));
        Assert.Contains("'..'", traversalError, StringComparison.Ordinal);
        Assert.False(GlobOverlapProver.Validate("", out _));
        Assert.False(GlobOverlapProver.Validate("a/**b", out _));
        Assert.True(GlobOverlapProver.Validate("src/**", out var okError));
        Assert.Null(okError);
        Assert.Throws<ArgumentException>(() => GlobOverlapProver.Overlaps("!src", "src", true));
        Assert.Throws<ArgumentException>(() => GlobOverlapProver.Overlaps("src", "../etc", true));
    }

    [Fact]
    public void Find_overlap_returns_the_first_pair_in_given_order()
    {
        var pair = GlobOverlapProver.FindOverlap(
            ["src/**", "lib/**"], ["app/**", "src/*.cs"], caseSensitive: true);

        Assert.Equal(("src/**", "src/*.cs"), pair);

        var none = GlobOverlapProver.FindOverlap(
            ["src/**"], ["app/**", "lib/**"], caseSensitive: true);
        Assert.Null(none);
        Assert.False(GlobOverlapProver.AnyOverlap(["src/**"], ["app/**"], caseSensitive: true));
    }

    private static void AssertPatternsClaimOnlyOwned(string[] patterns, string[] owned, string[] scoped)
    {
        var ownedSet = owned.ToHashSet(StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            foreach (var file in scoped)
            {
                if (!ownedSet.Contains(file))
                    Assert.False(PathPattern.Matches(pattern, file), $"pattern {pattern} claims unowned {file}");
            }
        }
    }

    [Fact]
    public void Pattern_compressor_collapses_only_fully_owned_directories()
    {
        string[] owned = ["Lib/A.cs", "Lib/B.cs"];
        string[] scoped = ["Lib/A.cs", "Lib/B.cs", "App/C.cs"];
        var patterns = PatternCompressor.Compress(owned, scoped);
        Assert.Equal(["Lib/**"], patterns);
        AssertPatternsClaimOnlyOwned(patterns, owned, scoped);

        string[] partialScoped = ["Lib/A.cs", "Lib/B.cs", "Lib/Notes.md"];
        var partial = PatternCompressor.Compress(owned, partialScoped);
        Assert.Equal(["Lib/A.cs", "Lib/B.cs"], partial);
        AssertPatternsClaimOnlyOwned(partial, owned, partialScoped);
    }

    [Fact]
    public void Pattern_compressor_collapses_nested_owned_subtrees_and_root_files()
    {
        string[] owned = ["Lib/Sub/A.cs", "Lib/Sub/B.cs", "Lib/Top.cs"];
        string[] scoped = [.. owned, "Lib/Other.md"];
        var patterns = PatternCompressor.Compress(owned, scoped);
        Assert.Equal(["Lib/Sub/**", "Lib/Top.cs"], patterns);
        AssertPatternsClaimOnlyOwned(patterns, owned, scoped);

        Assert.Equal(["**"], PatternCompressor.Compress(["A.cs", "B.cs"], ["A.cs", "B.cs"]));
        Assert.Empty(PatternCompressor.Compress([], ["A.cs"]));
    }

    [Fact]
    public void Pattern_compressor_refuses_more_than_256_patterns_without_claiming_siblings()
    {
        var owned = Enumerable.Range(0, 300).Select(i => $"F{i:D3}.cs").ToArray();
        var scoped = owned.Concat(Enumerable.Range(0, 300).Select(i => $"U{i:D3}.md")).ToArray();

        var error = Assert.Throws<InvalidOperationException>(() => PatternCompressor.Compress(owned, scoped));
        Assert.Contains("256", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Plan_compiler_assigns_ids_dependencies_costs_and_roles()
    {
        var plan = PlanCompiler.Compile(
        [
            Node("Contracts/IOrder.cs", contract: true, project: "Lib", lines: 5),
            Node("Lib/A.cs", project: "Lib", lines: 10, references: ["Contracts/IOrder.cs"]),
            Node("Lib/B.cs", project: "Lib", lines: 10, references: ["Contracts/IOrder.cs"]),
        ],
        null,
        "base-oid",
        workers: 8);

        Assert.Equal(1, plan.FormatVersion);
        Assert.Equal("base-oid", plan.BaseHeadOid);
        Assert.Equal(8, plan.Workers);
        Assert.StartsWith("plan-", plan.PlanId, StringComparison.Ordinal);
        Assert.Equal(64, plan.TreeHash.Length);
        Assert.Empty(plan.UnownedFiles);
        Assert.Equal(3, plan.Slices.Count);

        var contract = plan.Slices.Single(slice => slice.SliceId == "w0-s1");
        Assert.Equal("contracts", contract.Role);
        Assert.Equal(5, contract.Cost);
        Assert.Equal(["Contracts/IOrder.cs"], contract.OwnedFiles);
        Assert.Equal(16, contract.StableKey.Length);
        Assert.All(
            plan.Slices.Where(slice => slice.Wave == 1),
            slice => Assert.Equal(["w0-s1"], slice.Dependencies));
        Assert.All(
            plan.Slices.Where(slice => slice.Wave == 1),
            slice => Assert.Equal("backend", slice.Role));
    }

    [Fact]
    public void Plan_compiler_puts_manifests_in_wave_zero_and_lists_unowned_files()
    {
        var plan = PlanCompiler.Compile(
        [Node("Lib/A.cs", project: "Lib", lines: 4)],
        ["Lib/A.cs", "Lib/Lib.csproj", "Lib/notes.txt", "README.md"],
        "base-oid",
        workers: 4,
        planId: "manifest-plan");

        var manifest = plan.Slices.Single(slice => slice.SliceId == "w0-m1");
        Assert.Equal(0, manifest.Wave);
        Assert.Equal("contracts", manifest.Role);
        Assert.Equal(["Lib/Lib.csproj"], manifest.OwnedFiles);
        Assert.Equal(["Lib"], manifest.Projects);
        var code = plan.Slices.Single(slice => slice.OwnedFiles.Contains("Lib/A.cs"));
        Assert.Contains("w0-m1", code.Dependencies);
        Assert.Equal(["Lib/notes.txt", "README.md"], plan.UnownedFiles);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    public void Plan_compiler_refuses_workers_outside_the_decided_bound(int workers) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlanCompiler.Compile([Node("A.cs")], null, "base", workers));

    [Fact]
    public void Plan_compiler_roles_test_frontend_and_mixed_slices()
    {
        var tests = PlanCompiler.Compile(
            [Node("FooTests.cs"), Node("BarTests.cs")], null, "base", workers: 1, planId: "roles-tests");
        Assert.Equal("tests", Assert.Single(tests.Slices).Role);

        var frontend = PlanCompiler.Compile(
            [Node("web/a.ts"), Node("web/b.ts")], null, "base", workers: 1, planId: "roles-frontend");
        Assert.Equal("frontend", Assert.Single(frontend.Slices).Role);

        var mixed = PlanCompiler.Compile(
            [Node("web/a.ts"), Node("Lib/A.cs")], null, "base", workers: 1, planId: "roles-mixed");
        Assert.Equal("mixed", Assert.Single(mixed.Slices).Role);
    }

    [Fact]
    public void Authored_plan_compiles_with_costs_and_unowned_files()
    {
        var plan = PlanCompiler.CompileAuthored(
            [Node("Lib/A.cs", project: "Lib", lines: 12), Node("Lib/B.cs", project: "Lib", lines: 3)],
            ["Lib/A.cs", "Lib/B.cs", "Lib/Notes.md"],
            [
                new PlanCompiler.AuthoredSlice("first", 0, "backend", ["Lib/A.cs"]),
                new PlanCompiler.AuthoredSlice("second", 1, "backend", ["Lib/B.cs"], ["first"]),
            ],
            "base-oid",
            workers: 2,
            planId: "authored-plan");

        Assert.Equal("authored-plan", plan.PlanId);
        Assert.Equal(12, plan.Slices.Single(slice => slice.SliceId == "first").Cost);
        Assert.Equal(["first"], plan.Slices.Single(slice => slice.SliceId == "second").Dependencies);
        Assert.Equal(["Lib/Notes.md"], plan.UnownedFiles);
        Assert.Equal(["Lib"], plan.Slices.Single(slice => slice.SliceId == "first").Projects);
    }

    [Fact]
    public void Authored_plan_refuses_duplicate_ownership_unknown_and_same_wave_dependencies()
    {
        PlanCompiler.AuthoredSlice[] duplicate =
        [
            new("a", 0, "backend", ["Lib/A.cs"]),
            new("b", 1, "backend", ["Lib/A.cs"]),
        ];
        var duplicateError = Assert.Throws<ArgumentException>(() =>
            PlanCompiler.CompileAuthored([], null, duplicate, "base", 2));
        Assert.Contains("owned by both", duplicateError.Message, StringComparison.Ordinal);

        PlanCompiler.AuthoredSlice[] unknownDep =
        [
            new("a", 0, "backend", ["Lib/A.cs"], ["ghost"]),
        ];
        Assert.Contains("not an authored slice", Assert.Throws<ArgumentException>(() =>
            PlanCompiler.CompileAuthored([], null, unknownDep, "base", 2)).Message, StringComparison.Ordinal);

        PlanCompiler.AuthoredSlice[] sameWave =
        [
            new("a", 1, "backend", ["Lib/A.cs"]),
            new("b", 1, "backend", ["Lib/B.cs"], ["a"]),
        ];
        Assert.Contains("earlier wave", Assert.Throws<ArgumentException>(() =>
            PlanCompiler.CompileAuthored([], null, sameWave, "base", 2)).Message, StringComparison.Ordinal);

        PlanCompiler.AuthoredSlice[] badRole =
        [
            new("a", 0, "wizard", ["Lib/A.cs"]),
        ];
        Assert.Contains("wizard", Assert.Throws<ArgumentException>(() =>
            PlanCompiler.CompileAuthored([], null, badRole, "base", 2)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Authored_plan_refuses_case_insensitive_pattern_overlap()
    {
        PlanCompiler.AuthoredSlice[] slices =
        [
            new("a", 0, "backend", ["Lib/A.cs"]),
            new("b", 1, "backend", ["lib/B.cs"], ["a"]),
        ];

        var error = Assert.Throws<ArgumentException>(() =>
            PlanCompiler.CompileAuthored([], ["Lib/A.cs", "lib/B.cs"], slices, "base", 2, caseSensitive: false));
        Assert.Contains("overlap", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Authored_plan_refuses_more_than_the_decided_slice_maximum()
    {
        var slices = Enumerable.Range(0, PlanCompiler.MaxSlicesPerPlan + 1)
            .Select(i => new PlanCompiler.AuthoredSlice($"s{i}", 0, "backend", [$"F{i}.cs"]))
            .ToArray();

        Assert.Throws<InvalidOperationException>(() =>
            PlanCompiler.CompileAuthored([], null, slices, "base", 2));
    }

    [Fact]
    public void Manifest_detection_names_project_and_package_files()
    {
        Assert.True(PlanCompiler.IsManifestFile("Lib/Lib.csproj"));
        Assert.True(PlanCompiler.IsManifestFile("App.slnx"));
        Assert.True(PlanCompiler.IsManifestFile("web/package.json"));
        Assert.True(PlanCompiler.IsManifestFile("web/tsconfig.app.json"));
        Assert.True(PlanCompiler.IsManifestFile("Directory.Build.props"));
        Assert.False(PlanCompiler.IsManifestFile("Lib/A.cs"));
        Assert.False(PlanCompiler.IsManifestFile("README.md"));
    }

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static string TempDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static CompiledPlan SamplePlan(string planId = "test-plan") => new(
        planId,
        "base-oid",
        "tree-hash",
        null,
        2,
        [
            new PlannedSlice("s1", "key1", 0, "backend", 10, [], ["Lib/A.cs"], ["Lib/A.cs"], ["Lib"]),
            new PlannedSlice("s3", "key3", 0, "backend", 5, [], ["Lib/C.cs"], ["Lib/C.cs"], ["Lib"]),
            new PlannedSlice("s2", "key2", 1, "backend", 7, ["s1"], ["Lib/B.cs"], ["Lib/B.cs"], ["Lib"]),
        ],
        [],
        []);

    [Fact]
    public async Task Plan_store_writes_an_immutable_plan_and_replays_it()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        var plan = SamplePlan();

        var stored = await store.WriteNewPlanAsync(plan, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("test-plan", stored.PlanId);
        Assert.True(File.Exists(Path.Combine(directory, "test-plan", "plan.json")));
        Assert.True(File.Exists(Path.Combine(directory, "test-plan", "ledger.jsonl")));

        var again = await store.WriteNewPlanAsync(plan, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("test-plan", again.PlanId);
        var snapshot = await store.ReadLedgerAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(snapshot.Events);
        Assert.Equal("Compiled", snapshot.Events[0].Kind);
        Assert.Equal(1, snapshot.Events[0].Seq);

        var different = SamplePlan() with { TreeHash = "other-tree" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteNewPlanAsync(different, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("already compiled with a different tree hash", error.Message, StringComparison.Ordinal);

        var read = await store.ReadPlanAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("tree-hash", read!.TreeHash);
        Assert.Equal(3, read.Slices.Count);
        Assert.Equal("s1", read.Slices[0].SliceId);
        Assert.Equal(plan.Slices[2].Dependencies, read.Slices[2].Dependencies);
        Assert.Null(await store.ReadPlanAsync("never-compiled", cancellationToken: TestContext.Current.CancellationToken));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_refuses_an_invalid_plan_id()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);

        Assert.False(PlanLedgerStore.IsValidPlanId("Bad_Id"));
        Assert.False(PlanLedgerStore.IsValidPlanId("-leading"));
        Assert.False(PlanLedgerStore.IsValidPlanId(""));
        Assert.True(PlanLedgerStore.IsValidPlanId("good-plan-1"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.WriteNewPlanAsync(SamplePlan("Bad_Id"), cancellationToken: TestContext.Current.CancellationToken));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_claims_in_readiness_order_and_replays_the_same_key()
    {
        var directory = TempDir();
        var now = T0;
        using var store = new PlanLedgerStore(directory, () => now);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);
        var identity = ProcessIdentity.Current();

        var first = await store.ClaimNextAsync("test-plan", "claim-1", "slot-1", "/tmp/slot-1", identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(first.Claimed);
        Assert.Equal("s1", first.Slice!.SliceId);
        Assert.Equal("claimed", first.State!.Status);
        Assert.Equal("slot-1", first.State.SlotName);
        Assert.Equal("test-plan-s1", first.State.SessionName);
        Assert.Equal("base-oid", first.State.ClaimBaseOid);
        Assert.Equal(T0.Add(SessionId.RegistrationLifetime), first.State.ExpiresUtc);

        var replayed = await store.ClaimNextAsync("test-plan", "claim-1", "slot-9", "/tmp/other", identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(replayed.IdempotentReplay);
        Assert.Equal("s1", replayed.Slice!.SliceId);
        Assert.Equal("slot-1", replayed.State!.SlotName);
        var snapshot = await store.ReadLedgerAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, snapshot.Events.Count(e => e.Kind == "Claimed"));

        var second = await store.ClaimNextAsync("test-plan", "claim-2", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s3", second.Slice!.SliceId);
        Assert.Equal("slot-2", second.State!.SlotName);

        var none = await store.ClaimNextAsync("test-plan", "claim-3", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(none.Claimed);
        Assert.Contains("no ready slice", none.RefusalReason, StringComparison.Ordinal);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_release_verify_and_land_unlock_downstream_slices()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);
        var identity = ProcessIdentity.Current();

        var claim = await store.ClaimNextAsync("test-plan", "k1", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s1", claim.Slice!.SliceId);
        var released = await store.ReleaseAsync("test-plan", "s1", "worker stopped", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("pending", released.States["s1"].Status);

        var verifyPending = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.RecordVerifyAsync("test-plan", "s1", passed: true, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("not claimed", verifyPending.Message, StringComparison.Ordinal);

        await store.ClaimNextAsync("test-plan", "k2", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.LandAsync("test-plan", ["s1"], "oid-2", cancellationToken: TestContext.Current.CancellationToken));
        var verified = await store.RecordVerifyAsync("test-plan", "s1", passed: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("verified", verified.States["s1"].Status);
        var landed = await store.LandAsync("test-plan", ["s1"], "oid-2", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("landed", landed.States["s1"].Status);
        Assert.Equal("oid-2", landed.IntegrationOid);
        Assert.Equal("greedy-green", landed.Events[^1].SubsetLabel);

        var remainingWaveZero = await store.ClaimNextAsync("test-plan", "k3", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s3", remainingWaveZero.Slice!.SliceId);
        var downstream = await store.ClaimNextAsync("test-plan", "k4", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s2", downstream.Slice!.SliceId);
        Assert.Equal("oid-2", downstream.State!.ClaimBaseOid);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_records_rework_and_claims_it_before_fresh_slices()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);
        var identity = ProcessIdentity.Current();

        await store.ClaimNextAsync("test-plan", "k1", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        await store.ClaimNextAsync("test-plan", "k2", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        var rework = await store.RecordVerifyAsync(
            "test-plan", "s1", passed: false,
            errors: ["Lib/A.cs(3,5): error CS1001"], conflictPartners: ["s3"], landedDeps: [], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("rework", rework.States["s1"].Status);
        Assert.Equal(["Lib/A.cs(3,5): error CS1001"], rework.States["s1"].ReworkErrors);
        Assert.Equal(["s3"], rework.States["s1"].ConflictPartners);

        var next = await store.ClaimNextAsync("test-plan", "k3", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s1", next.Slice!.SliceId);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_refuses_invalid_transitions_and_unknown_slices()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReleaseAsync("test-plan", "s1", cancellationToken: TestContext.Current.CancellationToken));
        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReleaseAsync("test-plan", "ghost", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("has no slice 'ghost'", unknown.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.LandAsync("test-plan", [], "oid", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ClaimNextAsync("test-plan", "", null, null, null, null, cancellationToken: TestContext.Current.CancellationToken));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_teardown_blocks_claims_and_is_idempotent()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);

        var tornDown = await store.TeardownAsync("test-plan", "done", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(tornDown.TornDown);
        var again = await store.TeardownAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(again.TornDown);
        var snapshot = await store.ReadLedgerAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, snapshot.Events.Count(e => e.Kind == "TornDown"));

        var claim = await store.ClaimNextAsync("test-plan", "k1", null, null, null, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(claim.Claimed);
        Assert.Contains("torn down", claim.RefusalReason, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReleaseAsync("test-plan", "s1", cancellationToken: TestContext.Current.CancellationToken));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_reclaims_an_expired_claim()
    {
        var directory = TempDir();
        var now = T0;
        using var store = new PlanLedgerStore(directory, () => now);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);
        var identity = ProcessIdentity.Current();
        var first = await store.ClaimNextAsync("test-plan", "k1", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s1", first.Slice!.SliceId);

        now = T0.AddHours(5);
        var second = await store.ClaimNextAsync("test-plan", "k2", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s1", second.Slice!.SliceId);
        Assert.False(second.IdempotentReplay);
        Assert.Equal(now.Add(SessionId.RegistrationLifetime), second.State!.ExpiresUtc);
        var snapshot = await store.ReadLedgerAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(snapshot.Events, e => e.Kind == "Released" && e.Reason == "claim expired");
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_reconciles_a_dead_claimant_and_a_missing_worktree()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);

        var dead = await store.ClaimNextAsync("test-plan", "dead-1", null, null, 999999999, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("s1", dead.Slice!.SliceId);
        var reconciled = await store.ReconcileAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("pending", reconciled.States["s1"].Status);
        Assert.Contains(reconciled.Events, e => e.Kind == "Released" && e.Reason == "claimant process exited");

        // A claim recorded with no claimant pid reconciles when its worktree is gone from the live list.
        await store.AppendAsync("test-plan", new PlanLedgerEvent(
            PlanLedgerEvent.CurrentFormatVersion, 0, "Claimed", T0,
            SliceId: "s1", SlotName: "slot-7", WorktreePath: "/definitely/missing/slot-7",
            ExpiresUtc: T0.AddHours(1)), cancellationToken: TestContext.Current.CancellationToken);
        var afterWorktreeCheck = await store.ReconcileAsync("test-plan", ["/somewhere/else"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("pending", afterWorktreeCheck.States["s1"].Status);
        Assert.Contains(afterWorktreeCheck.Events, e => e.Reason == "claimed worktree no longer exists");
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_serializes_concurrent_claims_to_distinct_slices()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        var slices = Enumerable.Range(1, 6)
            .Select(i => new PlannedSlice($"s{i}", $"key{i}", 0, "backend", 10 - i, [], [$"F{i}.cs"], [$"F{i}.cs"], []))
            .ToArray();
        await store.WriteNewPlanAsync(new CompiledPlan("wide-plan", "base", "tree", null, 6, slices, [], []), cancellationToken: TestContext.Current.CancellationToken);

        var claims = await Task.WhenAll(Enumerable.Range(1, 6).Select(i =>
            store.ClaimNextAsync("wide-plan", $"claim-{i}", null, null, null, null, cancellationToken: TestContext.Current.CancellationToken)));

        Assert.All(claims, claim => Assert.True(claim.Claimed));
        Assert.Equal(6, claims.Select(claim => claim.Slice!.SliceId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(6, claims.Select(claim => claim.State!.SlotName).Distinct(StringComparer.Ordinal).Count());
        var snapshot = await store.ReadLedgerAsync("wide-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L, 7L], snapshot.Events.Select(e => e.Seq).OrderBy(seq => seq).ToArray());
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_recovers_a_torn_final_ledger_line_and_truncates_it_on_append()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);
        var identity = ProcessIdentity.Current();
        await store.ClaimNextAsync("test-plan", "k1", null, null, identity.Pid, identity.StartTimeTicks, cancellationToken: TestContext.Current.CancellationToken);
        var ledger = Path.Combine(directory, "test-plan", "ledger.jsonl");
        await File.AppendAllTextAsync(ledger, "{\"kind\":\"Verified\",\"sliceId\":\"s1\"", TestContext.Current.CancellationToken);

        var torn = await store.ReadLedgerAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, torn.Events.Count);
        Assert.True(torn.TornTailBytes > 0);
        var replay = await store.ReplayAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("claimed", replay.States["s1"].Status);

        var released = await store.ReleaseAsync("test-plan", "s1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("pending", released.States["s1"].Status);
        var healed = await store.ReadLedgerAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, healed.TornTailBytes);
        Assert.Equal(3, healed.Events.Count);
        Assert.Equal("Released", healed.Events[^1].Kind);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_refuses_a_corrupt_middle_ledger_line()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);
        var ledger = Path.Combine(directory, "test-plan", "ledger.jsonl");
        await File.AppendAllTextAsync(ledger, "not json\nstill not json\n", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadLedgerAsync("test-plan", cancellationToken: TestContext.Current.CancellationToken));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_store_appends_monotonic_sequences()
    {
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        await store.WriteNewPlanAsync(SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);

        var first = await store.AppendAsync("test-plan",
            new PlanLedgerEvent(PlanLedgerEvent.CurrentFormatVersion, 0, "Invalidated", T0, Reason: "test"), cancellationToken: TestContext.Current.CancellationToken);
        var second = await store.AppendAsync("test-plan",
            new PlanLedgerEvent(PlanLedgerEvent.CurrentFormatVersion, 0, "Compiled", T0), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, first.Seq);
        Assert.Equal(3, second.Seq);
        Directory.Delete(directory, recursive: true);
    }

    private static async Task<PlanRoute> SeededRouteAsync(FixtureRepo repo, PlanLedgerStore store, CompiledPlan? plan = null)
    {
        await store.WriteNewPlanAsync(plan ?? SamplePlan(), cancellationToken: TestContext.Current.CancellationToken);
        return new PlanRoute(repo.Root, null, null, null, store);
    }

    private static PlanReport Answered(EngineResponse response) =>
        Assert.IsType<EngineResponse.PlanReportAnswered>(response).Report;

    [Fact]
    public async Task Plan_route_answers_status_claim_verify_land_and_teardown_over_the_ledger()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        using var route = await SeededRouteAsync(repo, store);
        var identity = ProcessIdentity.Current();

        var status = Answered(await route.StatusAsync(new EngineRequest.PlanStatus("test-plan"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("status", status.Kind);
        Assert.Equal("test-plan", status.PlanId);
        Assert.Equal("base-oid", status.IntegrationOid);
        Assert.Equal("ready", status.Slices.Single(s => s.SliceId == "s1").Status);
        Assert.Equal("pending", status.Slices.Single(s => s.SliceId == "s2").Status);

        var missing = Assert.IsType<EngineResponse.Unanswered>(
            await route.StatusAsync(new EngineRequest.PlanStatus("never-compiled"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("has not been compiled", missing.Message, StringComparison.Ordinal);

        var unkeyed = Assert.IsType<EngineResponse.Unanswered>(
            await route.ClaimAsync(new EngineRequest.PlanClaim("test-plan", ""), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("idempotency key", unkeyed.Message, StringComparison.Ordinal);

        var claimed = Answered(await route.ClaimAsync(
            new EngineRequest.PlanClaim("test-plan", "claim-1", "slot-1", "/tmp/slot-1", identity.Pid, identity.StartTimeTicks), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("claimed", claimed.Kind);
        Assert.Equal("s1", claimed.Claim!.SliceId);
        Assert.Equal("slot-1", claimed.Claim.SlotName);
        Assert.Equal("/tmp/slot-1", claimed.Claim.WorktreePath);
        Assert.Equal("test-plan-s1", claimed.Claim.SessionName);
        Assert.Equal("base-oid", claimed.Claim.ClaimBaseOid);
        Assert.Equal(["Lib/A.cs"], claimed.Claim.OwnedFiles);
        Assert.Null(claimed.Claim.Brief);

        var replayed = Answered(await route.ClaimAsync(
            new EngineRequest.PlanClaim("test-plan", "claim-1", "slot-2", "/tmp/slot-2", identity.Pid, identity.StartTimeTicks), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("s1", replayed.Claim!.SliceId);
        Assert.Contains("already claimed", replayed.Message, StringComparison.Ordinal);

        var landEarly = Assert.IsType<EngineResponse.Unanswered>(await route.RecordLandAsync(
            new EngineRequest.PlanRecordLand("test-plan", ["s1"], "oid-2"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("not verified", landEarly.Message, StringComparison.Ordinal);

        var verified = Answered(await route.RecordVerifyAsync(
            new EngineRequest.PlanRecordVerify("test-plan", "s1", Passed: true), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("verified", verified.Kind);

        var landed = Answered(await route.RecordLandAsync(
            new EngineRequest.PlanRecordLand("test-plan", ["s1"], "oid-2"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("landed", landed.Kind);
        Assert.Equal("oid-2", landed.IntegrationOid);
        Assert.Equal("landed", landed.Slices.Single(s => s.SliceId == "s1").Status);
        Assert.Equal("ready", landed.Slices.Single(s => s.SliceId == "s2").Status);

        var tornDown = Answered(await route.TeardownAsync(new EngineRequest.PlanTeardown("test-plan"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("torn_down", tornDown.Kind);
        var claimAfter = Assert.IsType<EngineResponse.Unanswered>(await route.ClaimAsync(
            new EngineRequest.PlanClaim("test-plan", "claim-2", null, null, identity.Pid, identity.StartTimeTicks), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("torn down", claimAfter.Message, StringComparison.Ordinal);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_route_records_rework_with_its_errors()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        using var route = await SeededRouteAsync(repo, store);
        var identity = ProcessIdentity.Current();
        await route.ClaimAsync(new EngineRequest.PlanClaim(
            "test-plan", "claim-1", null, null, identity.Pid, identity.StartTimeTicks), cancellationToken: TestContext.Current.CancellationToken);

        var report = Answered(await route.RecordVerifyAsync(new EngineRequest.PlanRecordVerify(
            "test-plan", "s1", Passed: false,
            Errors: ["Lib/A.cs(1,1): error CS0001"], ConflictPartners: ["s3"], LandedDeps: []), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("rework_queued", report.Kind);
        Assert.False(report.Valid);
        var slice = report.Slices.Single(s => s.SliceId == "s1");
        Assert.Equal("rework", slice.Status);
        Assert.Equal(["Lib/A.cs(1,1): error CS0001"], slice.ReworkErrors);
        Assert.Equal(["s3"], slice.ConflictPartners);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_route_validate_accepts_a_sound_plan_and_names_defects()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        using var route = await SeededRouteAsync(repo, store);

        var good = Answered(await route.ValidateAsync(new EngineRequest.PlanValidate("test-plan"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("validated", good.Kind);
        Assert.True(good.Valid);
        Assert.Empty(good.ValidationErrors);

        var badPlan = new CompiledPlan(
            "bad-plan", "base", "tree", null, 2,
            [
                new PlannedSlice("a", "ka", 1, "backend", 1, ["b"], ["Lib/A.cs"], ["Lib/**"], []),
                new PlannedSlice("b", "kb", 1, "backend", 1, [], ["Lib/B.cs"], ["Lib/**"], []),
            ],
            [], []);
        var badRoute = new PlanRoute(repo.Root, null, null, null, store);
        await store.WriteNewPlanAsync(badPlan, cancellationToken: TestContext.Current.CancellationToken);
        var bad = Answered(await badRoute.ValidateAsync(new EngineRequest.PlanValidate("bad-plan"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(bad.Valid);
        var joined = string.Join("\n", bad.ValidationErrors);
        Assert.Contains("overlap", joined, StringComparison.Ordinal);
        Assert.Contains("earlier wave", joined, StringComparison.Ordinal);
        Assert.Contains("claims", joined, StringComparison.Ordinal);
        badRoute.Dispose();

        var missing = Assert.IsType<EngineResponse.Unanswered>(
            await route.ValidateAsync(new EngineRequest.PlanValidate("Bad_Id"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("not a valid plan id", missing.Message, StringComparison.Ordinal);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Plan_wire_round_trips_claim_request_and_report()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var directory = TempDir();
        using var store = new PlanLedgerStore(directory, () => T0);
        using var route = await SeededRouteAsync(repo, store);
        var identity = ProcessIdentity.Current();

        EngineRequest request = new EngineRequest.PlanClaim(
            "test-plan", "wire-1", "slot-1", "/tmp/slot-1", identity.Pid, identity.StartTimeTicks);
        var readRequest = Assert.IsType<EngineRequest.PlanClaim>(
            ProtocolJson.ReadRequest(ProtocolJson.Serialize(request)));
        Assert.Equal("wire-1", readRequest.IdempotencyKey);
        Assert.Equal("slot-1", readRequest.SlotName);

        var response = await route.StatusAsync(new EngineRequest.PlanStatus("test-plan"), cancellationToken: TestContext.Current.CancellationToken);
        var readResponse = Assert.IsType<EngineResponse.PlanReportAnswered>(
            ProtocolJson.ReadResponse(ProtocolJson.Serialize(response)));
        Assert.Equal("status", readResponse.Report.Kind);
        Assert.Equal(3, readResponse.Report.Slices.Length);
        Assert.Equal(["s1"], readResponse.Report.Slices.Single(s => s.SliceId == "s2").Dependencies);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Roslyn_generation_extracts_lines_and_refuses_an_unmatched_scope()
    {
        using var fixture = RoslynRepo();
        var ct = TestContext.Current.CancellationToken;

        var nodes = await WavePartitioner.FileNodesAsync(
            fixture.Solution,
            fixture.Solution.Projects.SelectMany(p => p.Documents).Select(d => fixture.Repo.Root.PathOf(d.FilePath!)).ToArray(),
            fixture.Graph,
            ct);
        var byPath = nodes.ToDictionary(node => node.Path, StringComparer.Ordinal);
        Assert.Equal(4, nodes.Count);
        Assert.True(byPath["Lib/IOrder.cs"].DeclaresContract);
        Assert.Contains("Lib/IOrder.cs", byPath["Lib/A.cs"].References);
        Assert.Contains("Lib/IOrder.cs", byPath["App/C.cs"].References);
        Assert.Equal(2, byPath["Lib/A.cs"].Lines);
        Assert.Equal("Lib", byPath["Lib/A.cs"].Project);
        Assert.Equal("App", byPath["App/C.cs"].Project);

        var plan = await WavePartitioner.BuildAsync(fixture.Generation, [], 8, ct);
        Assert.Equal(["Lib/IOrder.cs"], plan.SharedContracts);
        Assert.Equal("contracts", plan.Waves[0].Role);

        var lib = await WavePartitioner.BuildAsync(fixture.Generation, ["Lib"], 8, ct);
        Assert.Equal(3, lib.TotalFiles);

        var unmatched = await Assert.ThrowsAsync<ArgumentException>(() =>
            WavePartitioner.BuildAsync(fixture.Generation, ["NoSuchFolder"], 8, ct));
        Assert.Contains("matches no files", unmatched.Message, StringComparison.Ordinal);
    }

    /// <summary>One in-memory Roslyn fixture: a committed Lib/App repository, its solution, graph, and generation.</summary>
    private sealed record RoslynFixture(FixtureRepo Repo, AdhocWorkspace Workspace, Solution Solution, RepoGraph Graph, Generation Generation) : IDisposable
    {
        /// <summary>Deletes the repository and the workspace.</summary>
        public void Dispose()
        {
            Workspace.Dispose();
            Repo.Dispose();
        }
    }

    /// <summary>The Lib/App fixture: IOrder in Lib, A and B using it in Lib, and C using it from App.</summary>
    /// <returns>The committed repository with its two-project solution, graph, and generation.</returns>
    private static RoslynFixture RoslynRepo()
    {
        var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/IOrder.cs"] = "namespace Lib;\npublic interface IOrder { int Value { get; } }\n",
            ["Lib/A.cs"] = "namespace Lib;\npublic sealed class A : IOrder { public int Value => 1; }\n",
            ["Lib/B.cs"] = "namespace Lib;\npublic sealed class B { public IOrder? Order; }\n",
            ["App/C.cs"] = "using Lib;\nnamespace App;\npublic sealed class C { public IOrder? Order; }\n",
        });

        var workspace = new AdhocWorkspace();
        var libId = ProjectId.CreateNewId();
        var appId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(libId, VersionStamp.Create(), "Lib", "Lib", LanguageNames.CSharp, filePath: repo.Full("Lib/Lib.csproj"))
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]))
            .AddProject(ProjectInfo.Create(appId, VersionStamp.Create(), "App", "App", LanguageNames.CSharp, filePath: repo.Full("App/App.csproj"))
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)])
                .WithProjectReferences([new ProjectReference(libId)]));
        foreach (var relative in new[] { "Lib/IOrder.cs", "Lib/A.cs", "Lib/B.cs" })
            solution = solution.AddDocument(DocumentId.CreateNewId(libId), Path.GetFileName(relative), repo.Read(relative), filePath: repo.Full(relative));
        solution = solution.AddDocument(DocumentId.CreateNewId(appId), "C.cs", repo.Read("App/C.cs"), filePath: repo.Full("App/C.cs"));

        var graph = RepoGraph.FromStored(
        [
            ProjectOf(repo, "Lib", "Lib", ["Lib/IOrder.cs", "Lib/A.cs", "Lib/B.cs"], []),
            ProjectOf(repo, "App", "App", ["App/C.cs"], ["Lib/Lib.csproj"]),
        ],
        []);
        var generation = new Generation(
            0,
            "head",
            solution,
            solution,
            solution,
            solution,
            graph,
            Array.Empty<RepoPath>(),
            Array.Empty<RepoPath>(),
            0,
            Array.Empty<RepoPath>(),
            0,
            0);
        return new RoslynFixture(repo, workspace, solution, graph, generation);
    }

    /// <summary>One evaluated project node for the Roslyn fixture.</summary>
    /// <param name="repo">The fixture repository.</param>
    /// <param name="name">The project name without extension.</param>
    /// <param name="directory">The project directory relative to the root.</param>
    /// <param name="sources">The source paths relative to the root.</param>
    /// <param name="references">The referenced project paths relative to the root.</param>
    /// <returns>The project node.</returns>
    private static ProjectNode ProjectOf(FixtureRepo repo, string name, string directory, string[] sources, string[] references) => new()
    {
        Path = repo.PathOf($"{directory}/{name}.csproj"),
        Name = name,
        Directory = repo.PathOf(directory),
        References = [.. references.Select(repo.PathOf)],
        Sources = sources.Select(repo.PathOf).ToHashSet(),
        EvaluationInputs = new[] { repo.PathOf($"{directory}/{name}.csproj") }.ToHashSet(),
        AssetsFile = repo.PathOf($"{directory}/obj/project.assets.json"),
        IsTest = false,
        IsExecutable = false,
        UsesTestingPlatform = false,
        RequiresContainerRuntime = false,
        Framework = TestFramework.Unknown,
        TargetPaths = [],
    };
}
