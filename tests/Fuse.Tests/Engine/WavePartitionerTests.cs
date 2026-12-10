using System.Text.Json;
using Fuse.Graph;
using Fuse.Inspection.Partition;
using Fuse.Operations;
using Fuse.Operations.Swarm;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Tests.Engine;

/// <summary>
///     The semantic wave partitioner over explicit file nodes and over a warm Roslyn solution, plus the
///     <c>fuse partition</c> argument, rendering, emit-file, and wire shapes. Expected wave numbers assume
///     Wave 0 holds shared contracts when the plan has any and parallel waves count upward from there, or from
///     0 when it has none.
/// </summary>
public class WavePartitionerTests
{
    private static WavePartitioner.FileNode Node(string path, bool contract = false, string? project = null, params string[] references) =>
        new(path, project, contract, references);

    private static string[] AllFiles(PartitionPlan plan) =>
        [.. plan.Waves.SelectMany(wave => wave.Partitions).SelectMany(slice => slice.Files).OrderBy(path => path, StringComparer.Ordinal)];

    private static PartitionWave WaveContaining(PartitionPlan plan, string file) =>
        plan.Waves.Single(wave => wave.Partitions.Any(slice => slice.Files.Contains(file)));

    private static string Describe(PartitionPlan plan) => string.Join("\n", plan.Waves.Select(wave =>
        $"{wave.Wave}:{wave.Role}:" + string.Join(";", wave.Partitions.Select(slice =>
            $"{slice.Name}=[{string.Join(",", slice.Files)}]"))));

    [Fact]
    public void Empty_input_partitions_to_no_waves()
    {
        var plan = WavePartitioner.Build([], 8);

        Assert.Equal(0, plan.TotalFiles);
        Assert.Empty(plan.SharedContracts);
        Assert.Empty(plan.Waves);
        Assert.Empty(plan.SessionsTsv);
        Assert.Empty(plan.GuardsTsv);
        Assert.Equal("0 file(s) partitioned into 0 wave(s), 0 worker slice(s), 0 shared contract(s)", plan.Summary);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65)]
    public void Workers_outside_1_to_64_are_refused(int workers) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => { WavePartitioner.Build([], workers); });

    [Fact]
    public void Null_files_are_refused() =>
        Assert.Throws<ArgumentNullException>(() => { WavePartitioner.Build(null!, 8); });

    [Fact]
    public void Shared_contract_referenced_from_two_clusters_lands_in_wave_zero()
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
        Assert.Equal(2, plan.Waves.Length);

        var contracts = plan.Waves[0];
        Assert.Equal(0, contracts.Wave);
        Assert.Equal("contracts", contracts.Role);
        var contractSlice = Assert.Single(contracts.Partitions);
        Assert.Equal("w0-contracts", contractSlice.Name);
        Assert.Equal(["Contracts/IOrder.cs"], contractSlice.Files);
        Assert.Equal(["Contracts/IOrder.cs"], contractSlice.Patterns);
        Assert.Equal(["Lib"], contractSlice.Projects);

        var parallel = plan.Waves[1];
        Assert.Equal(1, parallel.Wave);
        Assert.Equal("parallel", parallel.Role);
        Assert.Equal(2, parallel.Partitions.Length);
        Assert.Equal(["Lib/A.cs"], parallel.Partitions[0].Files);
        Assert.Equal(["Lib/B.cs"], parallel.Partitions[1].Files);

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
        Assert.Empty(plan.GuardsTsv);
        Assert.Equal(2, plan.Waves.Length);
        Assert.Equal("parallel", plan.Waves[0].Role);
        Assert.Equal(["Contracts/IOrder.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["Lib/A.cs"], Assert.Single(plan.Waves[1].Partitions).Files);
    }

    [Fact]
    public void Non_contract_hub_referenced_by_many_is_not_a_shared_contract()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Lib/Hub.cs"),
            Node("Lib/A.cs", references: ["Lib/Hub.cs"]),
            Node("Lib/B.cs", references: ["Lib/Hub.cs"]),
            Node("Lib/C.cs", references: ["Lib/Hub.cs"]),
        ],
        8);

        Assert.Empty(plan.SharedContracts);
        Assert.Empty(plan.GuardsTsv);
        Assert.Equal(["Lib/Hub.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal("parallel", plan.Waves[0].Role);
        Assert.Equal(3, plan.Waves[1].Partitions.Length);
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

        Assert.Equal(3, plan.Waves.Length);
        Assert.Equal([0, 1, 2], plan.Waves.Select(wave => wave.Wave).ToArray());
        Assert.All(plan.Waves, wave => Assert.Equal("parallel", wave.Role));
        Assert.Equal(["C.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["B.cs"], Assert.Single(plan.Waves[1].Partitions).Files);
        Assert.Equal(["A.cs"], Assert.Single(plan.Waves[2].Partitions).Files);
    }

    [Fact]
    public void Diamond_layers_the_joint_dependencies_between_base_and_top()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Top.cs", references: ["Left.cs", "Right.cs"]),
            Node("Left.cs", references: ["Base.cs"]),
            Node("Right.cs", references: ["Base.cs"]),
            Node("Base.cs"),
        ],
        8);

        Assert.Equal(3, plan.Waves.Length);
        Assert.Equal(["Base.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(2, plan.Waves[1].Partitions.Length);
        Assert.Equal(["Top.cs"], Assert.Single(plan.Waves[2].Partitions).Files);
    }

    [Fact]
    public void Cycle_stays_in_one_slice_and_its_dependent_in_a_later_wave()
    {
        var plan = WavePartitioner.Build(
        [
            Node("A.cs", references: ["B.cs"]),
            Node("B.cs", references: ["A.cs"]),
            Node("C.cs", references: ["A.cs"]),
        ],
        8);

        Assert.Equal(2, plan.Waves.Length);
        var cycle = Assert.Single(plan.Waves[0].Partitions);
        Assert.Equal(["A.cs", "B.cs"], cycle.Files);
        Assert.Equal(["C.cs"], Assert.Single(plan.Waves[1].Partitions).Files);
        Assert.Equal(WaveContaining(plan, "A.cs"), WaveContaining(plan, "B.cs"));
    }

    [Fact]
    public void Contract_inside_a_cycle_with_a_single_outside_referrer_is_not_shared()
    {
        var plan = WavePartitioner.Build(
        [
            Node("Contracts/IOrder.cs", contract: true, references: ["Lib/A.cs"]),
            Node("Lib/A.cs", references: ["Contracts/IOrder.cs"]),
            Node("Lib/B.cs", references: ["Contracts/IOrder.cs"]),
        ],
        8);

        Assert.Empty(plan.SharedContracts);
        Assert.Empty(plan.GuardsTsv);
        Assert.Equal("parallel", plan.Waves[0].Role);
        Assert.Equal(["Contracts/IOrder.cs", "Lib/A.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["Lib/B.cs"], Assert.Single(plan.Waves[1].Partitions).Files);
    }

    [Fact]
    public void Independent_files_balance_greedily_across_the_asked_slices()
    {
        var plan = WavePartitioner.Build(
        [
            Node("F1.cs"), Node("F2.cs"), Node("F3.cs"),
            Node("F4.cs"), Node("F5.cs"), Node("F6.cs"),
        ],
        3);

        var wave = Assert.Single(plan.Waves);
        Assert.Equal(3, wave.Partitions.Length);
        Assert.Equal(["F1.cs", "F4.cs"], wave.Partitions[0].Files);
        Assert.Equal(["F2.cs", "F5.cs"], wave.Partitions[1].Files);
        Assert.Equal(["F3.cs", "F6.cs"], wave.Partitions[2].Files);
        Assert.Equal(["F1.cs", "F2.cs", "F3.cs", "F4.cs", "F5.cs", "F6.cs"], AllFiles(plan));
    }

    [Fact]
    public void Workers_cap_slices_per_wave_and_one_worker_takes_each_wave_alone()
    {
        var files = Enumerable.Range(1, 10).Select(n => Node($"F{n}.cs")).ToArray();

        var two = WavePartitioner.Build(files, 2);
        var slices = Assert.Single(two.Waves).Partitions;
        Assert.Equal(2, slices.Length);
        Assert.Equal([5, 5], slices.Select(slice => slice.Files.Length).ToArray());

        var one = WavePartitioner.Build([Node("A.cs", references: ["B.cs"]), Node("B.cs")], 1);
        Assert.All(one.Waves, wave => Assert.Single(wave.Partitions));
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
            Node("Contracts/IOrder.cs", contract: true, project: "Lib"),
            Node("Lib/A.cs", project: "Lib", references: ["Contracts/IOrder.cs"]),
            Node("Lib/B.cs", project: "App", references: ["Contracts/IOrder.cs", "Lib/A.cs"]),
            Node("App/C.cs", project: "App"),
        ];

        var forward = WavePartitioner.Build(files, 2);
        var reversed = WavePartitioner.Build([.. files.Reverse()], 2);

        Assert.Equal(Describe(forward), Describe(reversed));
        Assert.Equal(forward.Summary, reversed.Summary);
        Assert.Equal(forward.SessionsTsv, reversed.SessionsTsv);
        Assert.Equal(forward.GuardsTsv, reversed.GuardsTsv);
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
    public async Task Roslyn_solution_extracts_type_edges_and_the_shared_interface()
    {
        using var fixture = RoslynRepo();
        var ct = TestContext.Current.CancellationToken;

        var nodes = await WavePartitioner.FileNodesAsync(fixture.Solution, fixture.Solution.Projects.SelectMany(p => p.Documents).Select(d => fixture.Repo.Root.PathOf(d.FilePath!)).ToArray(), fixture.Graph, ct);

        var byPath = nodes.ToDictionary(node => node.Path, StringComparer.Ordinal);
        Assert.Equal(4, nodes.Count);
        Assert.True(byPath["Lib/IOrder.cs"].DeclaresContract);
        Assert.False(byPath["Lib/A.cs"].DeclaresContract);
        Assert.Contains("Lib/IOrder.cs", byPath["Lib/A.cs"].References);
        Assert.Contains("Lib/IOrder.cs", byPath["Lib/B.cs"].References);
        Assert.Contains("Lib/IOrder.cs", byPath["App/C.cs"].References);
        Assert.Equal("Lib", byPath["Lib/A.cs"].Project);
        Assert.Equal("App", byPath["App/C.cs"].Project);
    }

    [Fact]
    public async Task Roslyn_generation_partitions_the_full_repository_with_the_interface_in_wave_zero()
    {
        using var fixture = RoslynRepo();

        var plan = await WavePartitioner.BuildAsync(fixture.Generation, [], 8, TestContext.Current.CancellationToken);

        Assert.Equal(4, plan.TotalFiles);
        Assert.Equal(["Lib/IOrder.cs"], plan.SharedContracts);
        Assert.Equal("contracts", plan.Waves[0].Role);
        Assert.Equal(["Lib/IOrder.cs"], Assert.Single(plan.Waves[0].Partitions).Files);
        Assert.Equal(["contracts\tLib/IOrder.cs"], plan.GuardsTsv);
        Assert.Equal(["App/C.cs", "Lib/A.cs", "Lib/B.cs", "Lib/IOrder.cs"], AllFiles(plan));
    }

    [Fact]
    public async Task Roslyn_generation_honours_a_directory_scope_and_a_single_file_scope()
    {
        using var fixture = RoslynRepo();
        var ct = TestContext.Current.CancellationToken;

        var lib = await WavePartitioner.BuildAsync(fixture.Generation, ["Lib"], 8, ct);
        Assert.Equal(3, lib.TotalFiles);
        Assert.Equal(["Lib/IOrder.cs"], lib.SharedContracts);

        var single = await WavePartitioner.BuildAsync(fixture.Generation, ["App/C.cs"], 8, ct);
        Assert.Equal(1, single.TotalFiles);
        Assert.Empty(single.SharedContracts);
        Assert.Equal(["App/C.cs"], AllFiles(single));
    }

    [Fact]
    public void Partition_arguments_default_to_eight_workers_and_the_full_repository()
    {
        var parsed = Assert.IsType<ParseResult<PartitionArguments>.Parsed>(PartitionArguments.Parse([])).Value;

        Assert.Empty(parsed.Paths);
        Assert.Equal(8, parsed.Workers);
        Assert.Null(parsed.EmitSessions);
        Assert.Null(parsed.EmitGuards);
        Assert.False(parsed.Json);
    }

    [Fact]
    public void Partition_arguments_parse_paths_workers_emits_and_json_in_both_spellings()
    {
        var parsed = Assert.IsType<ParseResult<PartitionArguments>.Parsed>(PartitionArguments.Parse(
            ["Lib", "App/C.cs", "--workers", "4", "--emit-sessions", "sessions.tsv", "--emit-guards=guards.tsv", "--json"])).Value;

        Assert.Equal(["Lib", "App/C.cs"], parsed.Paths);
        Assert.Equal(4, parsed.Workers);
        Assert.Equal("sessions.tsv", parsed.EmitSessions);
        Assert.Equal("guards.tsv", parsed.EmitGuards);
        Assert.True(parsed.Json);

        var equals = Assert.IsType<ParseResult<PartitionArguments>.Parsed>(PartitionArguments.Parse(["--workers=64"])).Value;
        Assert.Equal(64, equals.Workers);
        var least = Assert.IsType<ParseResult<PartitionArguments>.Parsed>(PartitionArguments.Parse(["--workers=1"])).Value;
        Assert.Equal(1, least.Workers);
    }

    [Theory]
    [InlineData("--workers", "0")]
    [InlineData("--workers=65")]
    [InlineData("--workers", "abc")]
    [InlineData("--workers=")]
    public void Partition_arguments_refuse_a_workers_count_outside_1_to_64(params string[] args)
    {
        var refused = Assert.IsType<ParseResult<PartitionArguments>.Refused>(PartitionArguments.Parse(args));
        Assert.Contains("fuse: --workers takes a count of 1 to 64", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Partition_arguments_refuse_missing_option_values()
    {
        var workers = Assert.IsType<ParseResult<PartitionArguments>.Refused>(PartitionArguments.Parse(["--workers"]));
        Assert.Contains("fuse: --workers takes a count of 1 to 64\nusage: fuse partition", workers.Message, StringComparison.Ordinal);

        var sessions = Assert.IsType<ParseResult<PartitionArguments>.Refused>(PartitionArguments.Parse(["--emit-sessions"]));
        Assert.Contains("fuse: --emit-sessions takes a file path", sessions.Message, StringComparison.Ordinal);

        var guards = Assert.IsType<ParseResult<PartitionArguments>.Refused>(PartitionArguments.Parse(["--emit-guards=  "]));
        Assert.Contains("fuse: --emit-guards takes a file path", guards.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Partition_arguments_refuse_an_unknown_option_and_keep_paths_after_the_terminator()
    {
        var refused = Assert.IsType<ParseResult<PartitionArguments>.Refused>(PartitionArguments.Parse(["--bogus"]));
        Assert.Contains("fuse: '--bogus' is not a fuse partition option\nusage: fuse partition", refused.Message, StringComparison.Ordinal);

        var parsed = Assert.IsType<ParseResult<PartitionArguments>.Parsed>(PartitionArguments.Parse(
            ["--", "--json", "--workers", "-Notes.cs"])).Value;
        Assert.Equal(["--json", "--workers", "-Notes.cs"], parsed.Paths);
        Assert.False(parsed.Json);
        Assert.Equal(8, parsed.Workers);
    }

    [Fact]
    public void Partition_arguments_drop_help_tokens()
    {
        var parsed = Assert.IsType<ParseResult<PartitionArguments>.Parsed>(PartitionArguments.Parse(["--help", "-h", "--json"])).Value;
        Assert.True(parsed.Json);
        Assert.Empty(parsed.Paths);
    }

    private static PartitionReport SampleReport(string[]? sessions = null, string[]? guards = null) => new(
        "4 file(s) partitioned into 2 wave(s), 3 worker slice(s), 1 shared contract(s)",
        4,
        ["Lib/IOrder.cs"],
        [
            new PartitionReport.WaveEntry(0, "contracts", [new PartitionReport.SliceEntry("w0-contracts", ["Lib"], ["Lib/IOrder.cs"], ["Lib/IOrder.cs"])]),
            new PartitionReport.WaveEntry(
                1,
                "parallel",
                [
                    new PartitionReport.SliceEntry("w1-slice-1", ["Lib"], ["Lib/A.cs"], ["Lib/A.cs"]),
                    new PartitionReport.SliceEntry("w1-slice-2", null, ["App/C.cs"], ["App/C.cs"]),
                ]),
        ],
        sessions,
        guards);

    [Fact]
    public void Partition_renderer_prints_waves_slices_and_owned_files()
    {
        var result = PartitionRenderer.Render(SampleReport(), json: false);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("fuse: 4 file(s) partitioned into 2 wave(s), 3 worker slice(s), 1 shared contract(s)", result.Text, StringComparison.Ordinal);
        Assert.Contains("\nwave 0 (contracts):\n  w0-contracts (1 file(s)) [Lib]:\n    Lib/IOrder.cs", result.Text, StringComparison.Ordinal);
        Assert.Contains("\nwave 1 (parallel):\n  w1-slice-1 (1 file(s)) [Lib]:\n    Lib/A.cs", result.Text, StringComparison.Ordinal);
        Assert.Contains("\n  w1-slice-2 (1 file(s)):\n    App/C.cs", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Partition_renderer_prints_an_empty_plan_as_its_summary_only()
    {
        var fallback = PartitionRenderer.Render(new PartitionReport("", 0), json: false);
        Assert.Equal("fuse: 0 file(s) partitioned", fallback.Text);

        var named = PartitionRenderer.Render(new PartitionReport("0 file(s) partitioned into 0 wave(s), 0 worker slice(s), 0 shared contract(s)", 0), json: false);
        Assert.Equal("fuse: 0 file(s) partitioned into 0 wave(s), 0 worker slice(s), 0 shared contract(s)", named.Text);
    }

    [Fact]
    public void Partition_renderer_prints_json_with_the_wire_fields()
    {
        var result = PartitionRenderer.Render(SampleReport(), json: true);

        Assert.Equal(Outcome.Clean, result.Outcome);
        using var parsed = JsonDocument.Parse(result.Text);
        Assert.Equal(4, parsed.RootElement.GetProperty("totalFiles").GetInt32());
        Assert.Equal("Lib/IOrder.cs", parsed.RootElement.GetProperty("sharedContracts")[0].GetString());
        Assert.Equal("w0-contracts", parsed.RootElement.GetProperty("waves")[0].GetProperty("slices")[0].GetProperty("name").GetString());
        Assert.Equal("App/C.cs", parsed.RootElement.GetProperty("waves")[1].GetProperty("slices")[1].GetProperty("files")[0].GetString());
    }

    [Fact]
    public void Partition_renderer_derives_sessions_and_guards_lines_and_prefers_the_wire_lines()
    {
        var derived = SampleReport();
        Assert.Equal(
            ["w0-contracts\tLib/IOrder.cs", "w1-slice-1\tLib/A.cs", "w1-slice-2\tApp/C.cs"],
            PartitionRenderer.SessionsTsvOf(derived));
        Assert.Equal(["contracts\tLib/IOrder.cs"], PartitionRenderer.GuardsTsvOf(derived));

        var wired = SampleReport(sessions: ["x\ty"], guards: ["g\tp"]);
        Assert.Equal(["x\ty"], PartitionRenderer.SessionsTsvOf(wired));
        Assert.Equal(["g\tp"], PartitionRenderer.GuardsTsvOf(wired));
    }

    [Fact]
    public void Emit_file_writes_one_line_per_entry_and_refuses_an_unwritable_path()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-partition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var file = Path.Combine(directory, "sessions.tsv");
            Assert.Null(PartitionOperation.WriteEmitFile(file, ["a\tb", "c\td"]));
            Assert.Equal("a\tb\nc\td\n", File.ReadAllText(file));

            var empty = Path.Combine(directory, "empty.tsv");
            Assert.Null(PartitionOperation.WriteEmitFile(empty, []));
            Assert.Equal("", File.ReadAllText(empty));

            var missing = Path.Combine(directory, "no-such-dir", "sessions.tsv");
            var refusal = PartitionOperation.WriteEmitFile(missing, ["a\tb"]);
            Assert.Contains("fuse: cannot write", refusal, StringComparison.Ordinal);
            Assert.Contains(missing, refusal, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Partition_operation_refuses_bad_arguments_before_any_engine_request()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "public class Calc {}\n" });

        var result = await PartitionOperation.RunAsync(repo.Root, ["--workers", "0"], TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Contains("fuse: --workers takes a count of 1 to 64", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Partition_operation_refuses_an_invalid_path_before_any_engine_request()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "public class Calc {}\n" });

        var result = await PartitionOperation.RunAsync(
            repo.Root,
            new PartitionArguments(["\0bad"], 8, null, null, false),
            TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Contains("named in the partition is not a valid path", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Partition_request_and_report_round_trip_on_the_wire()
    {
        EngineRequest request = new EngineRequest.Partition(new PartitionRequest(["Lib"], 4));
        var requestJson = ProtocolJson.Serialize(request);
        Assert.StartsWith("{\"request\":\"Partition\",", requestJson, StringComparison.Ordinal);
        var readRequest = Assert.IsType<EngineRequest.Partition>(ProtocolJson.ReadRequest(requestJson));
        Assert.Equal(4, readRequest.Spec.Workers);
        Assert.Equal(["Lib"], readRequest.Spec.Paths);

        EngineResponse response = new EngineResponse.PartitionAnswered(SampleReport());
        var readResponse = ProtocolJson.ReadResponse(ProtocolJson.Serialize(response));
        var answered = Assert.IsType<EngineResponse.PartitionAnswered>(readResponse);
        Assert.Equal(4, answered.Report.TotalFiles);
        Assert.Equal(["Lib/IOrder.cs"], answered.Report.SharedContracts);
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
            Array.Empty<Fuse.Paths.RepoPath>(),
            Array.Empty<Fuse.Paths.RepoPath>(),
            0,
            Array.Empty<Fuse.Paths.RepoPath>(),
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
