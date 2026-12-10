using Fuse.Client;
using Fuse.Failures;
using Fuse.Operations;
using Fuse.Operations.Build;
using Fuse.Operations.Session;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     <c>fuse build --msbuild</c> is read and never forwarded; a worker build the hook rewrote, or an isolated
///     parallel build over named projects with no custom MSBuild switch, asks the engine to verify the build first
///     and prints its answer, and every other answer falls through to the local build.
/// </summary>
public class VirtualBuildClientTests : IDisposable
{
    private readonly string? _savedSession;

    private EngineRequest? _sent;

    private int _transportCalls;

    public VirtualBuildClientTests()
    {
        _savedSession = Environment.GetEnvironmentVariable(SessionOperation.SessionVariable);
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, null);
        BuildOperation.VerifyBuildTransport = (root, request, timeout, cancellationToken) =>
        {
            _sent = request;
            _transportCalls++;
            return Task.FromResult<EngineResponse>(new EngineResponse.BuildVerified(Report(succeeded: true, mode: "roslyn-virtual")));
        };
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, _savedSession);
        BuildOperation.VerifyBuildTransport =
            (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken, BusyNotice.For());
        GC.SuppressFinalize(this);
    }

    // ----- --msbuild parsing -----

    [Fact]
    public void Msbuild_flag_is_read_and_never_forwarded()
    {
        var parsed = Assert.IsType<ParseResult<BuildArguments>.Parsed>(BuildArguments.Parse(["--msbuild", "App/App.csproj"]));

        Assert.True(parsed.Value.ForceMsBuild);
        Assert.Equal(["App/App.csproj"], parsed.Value.Passthrough);
        Assert.True(parsed.Value.ToOptions().ForceMsBuild);
    }

    [Fact]
    public void Msbuild_flag_is_off_without_the_token()
    {
        var parsed = Assert.IsType<ParseResult<BuildArguments>.Parsed>(BuildArguments.Parse(["App/App.csproj"]));

        Assert.False(parsed.Value.ForceMsBuild);
        Assert.Equal(BuildOptions.Default, parsed.Value.ToOptions());
    }

    [Fact]
    public void Msbuild_after_a_separator_is_a_dotnet_argument()
    {
        var parsed = Assert.IsType<ParseResult<BuildArguments>.Parsed>(BuildArguments.Parse(["--", "--msbuild"]));

        Assert.False(parsed.Value.ForceMsBuild);
        Assert.Equal(["--msbuild"], parsed.Value.Passthrough);
    }

    [Fact]
    public void From_rewrite_rides_along_on_the_options()
    {
        var parsed = Assert.IsType<ParseResult<BuildArguments>.Parsed>(BuildArguments.Parse(["--from-rewrite", "App/App.csproj"]));

        Assert.True(parsed.Value.ToOptions().FromRewrite);
    }

    [Theory]
    [InlineData("--msbuil", "--msbuild")]
    [InlineData("--parallel-artifact", "--parallel-artifacts")]
    public void A_near_miss_of_msbuild_or_parallel_artifacts_is_refused_with_what_it_meant(string token, string meant)
    {
        var refused = Assert.IsType<ParseResult<BuildArguments>.Refused>(BuildArguments.Parse([token]));

        Assert.Equal($"fuse: '{token}' is not a fuse build option; did you mean '{meant}'?", refused.Message);
    }

    [Fact]
    public void The_msbuild_token_is_stripped_from_raw_arguments()
    {
        var (filtered, forced) = BuildOperation.StripMsBuildFlag(["App/App.csproj", "--msbuild", "-v:q"]);
        var (untouched, notForced) = BuildOperation.StripMsBuildFlag(["App/App.csproj"]);

        Assert.True(forced);
        Assert.Equal(["App/App.csproj", "-v:q"], filtered);
        Assert.False(notForced);
        Assert.Equal(["App/App.csproj"], untouched);
    }

    // ----- candidacy -----

    [Theory]
    [InlineData("-p:Version=1", true)]
    [InlineData("-p", true)]
    [InlineData("--property:Version=1", true)]
    [InlineData("--property=Version=1", true)]
    [InlineData("-t:Rebuild", true)]
    [InlineData("-t", true)]
    [InlineData("--target:Build", true)]
    [InlineData("-c", true)]
    [InlineData("-cRelease", true)]
    [InlineData("-c:Release", true)]
    [InlineData("-f", true)]
    [InlineData("-fnet10.0", true)]
    [InlineData("--no-incremental", true)]
    [InlineData("--configuration", true)]
    [InlineData("--configuration=Release", true)]
    [InlineData("--framework=net10.0", true)]
    [InlineData("-P:Version=1", true)]
    [InlineData("-v:q", false)]
    [InlineData("-clp:ErrorsOnly;NoSummary", false)]
    [InlineData("-flp:PublicIssues", false)]
    [InlineData("-m:4", false)]
    [InlineData("-nr:false", false)]
    [InlineData("--no-restore", false)]
    [InlineData("--artifacts-path", false)]
    [InlineData("App/App.csproj", false)]
    public void Custom_msbuild_switches_disqualify_and_plain_switches_do_not(string token, bool custom)
    {
        Assert.Equal(custom, BuildOperation.HasCustomMsBuildSwitch([token]));
    }

    private static readonly string SampleRepoDir = Path.GetFullPath("sample-repo");

    [Fact]
    public void Csproj_targets_are_absolute_deduplicated_and_in_named_order()
    {
        var targets = BuildOperation.CsprojTargets(
            ["App/App.csproj", "-v:q", "./App/App.csproj", "App.slnx", "Lib/Lib.csproj", "-p:Out=Other.csproj"],
            SampleRepoDir);

        Assert.Equal([Path.GetFullPath("App/App.csproj", SampleRepoDir), Path.GetFullPath("Lib/Lib.csproj", SampleRepoDir)], targets);
    }

    [Fact]
    public void No_csproj_token_names_no_target()
    {
        Assert.Empty(BuildOperation.CsprojTargets(["Fuse.slnx", "-c", "Release"], SampleRepoDir));
        Assert.Empty(BuildOperation.CsprojTargets(["--", "App/App.csproj"], SampleRepoDir));
    }

    [Fact]
    public void A_rewritten_or_parallel_project_build_without_custom_switches_is_a_candidate()
    {
        Assert.True(BuildOperation.IsVerifyBuildCandidate(["App/App.csproj"], SampleRepoDir, fromRewrite: true, parallelArtifacts: false));
        Assert.True(BuildOperation.IsVerifyBuildCandidate(["App/App.csproj"], SampleRepoDir, fromRewrite: false, parallelArtifacts: true));
    }

    [Fact]
    public void A_plain_project_build_is_not_a_candidate()
    {
        Assert.False(BuildOperation.IsVerifyBuildCandidate(["App/App.csproj"], SampleRepoDir, fromRewrite: false, parallelArtifacts: false));
    }

    [Fact]
    public void A_custom_switch_or_a_solution_target_disqualifies_the_build()
    {
        Assert.False(BuildOperation.IsVerifyBuildCandidate(["App/App.csproj", "-c", "Release"], SampleRepoDir, fromRewrite: true, parallelArtifacts: true));
        Assert.False(BuildOperation.IsVerifyBuildCandidate(["Fuse.slnx"], SampleRepoDir, fromRewrite: true, parallelArtifacts: true));
    }

    // ----- engine routing -----

    [Fact]
    public async Task Roslyn_virtual_success_prints_the_compact_answer_stamped()
    {
        using var repo = EmptyRepo();
        var options = BuildOptions.Default with { FromRewrite = true };

        var answer = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], options, parallelArtifacts: false, includeTreeStamp: true, TestContext.Current.CancellationToken);

        Assert.NotNull(answer);
        var result = answer!;
        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("fuse: build succeeded", result.Text, StringComparison.Ordinal);
        Assert.Contains("; tree abc123def456 over 2 changed file(s)", result.Text, StringComparison.Ordinal);
        Assert.True(result.Text.EndsWith(BuildOperation.RoslynVirtualStamp, StringComparison.Ordinal), result.Text);
        var spec = Assert.IsType<EngineRequest.VerifyBuild>(_sent).Spec;
        Assert.Equal([repo.Full("App/App.csproj")], spec.Projects);
        Assert.Null(spec.Session);
        Assert.False(spec.IncludeWarnings);
        Assert.False(spec.ForceMsBuild);
    }

    [Fact]
    public async Task Roslyn_virtual_errors_print_as_build_errors()
    {
        using var repo = EmptyRepo();
        AnswerWith(new EngineResponse.BuildVerified(Report(
            succeeded: false,
            mode: "roslyn-virtual",
            errors: [new BuildVerifyReport.DiagnosticItem("App/Program.cs", 3, 30, "CS1061", "no Add", "App")])));

        var answer = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], BuildOptions.Default with { FromRewrite = true }, parallelArtifacts: false, includeTreeStamp: false, TestContext.Current.CancellationToken);

        Assert.NotNull(answer);
        var result = answer!;
        Assert.Equal(Outcome.ProblemsFound, result.Outcome);
        Assert.Contains("App/Program.cs(3,30): error CS1061: no Add", result.Text, StringComparison.Ordinal);
        Assert.Contains("fuse: build failed with 1 error(s)", result.Text, StringComparison.Ordinal);
        Assert.True(result.Text.EndsWith(BuildOperation.RoslynVirtualStamp, StringComparison.Ordinal), result.Text);
    }

    [Fact]
    public async Task Coalesced_answer_prints_without_the_roslyn_stamp()
    {
        using var repo = EmptyRepo();
        AnswerWith(new EngineResponse.BuildVerified(Report(succeeded: true, mode: "coalesced-msbuild")));

        var answer = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], BuildOptions.Default, parallelArtifacts: true, includeTreeStamp: false, TestContext.Current.CancellationToken);

        Assert.NotNull(answer);
        var result = answer!;
        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("fuse: build succeeded", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("via Roslyn", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fallback_report_falls_through_to_the_local_build()
    {
        using var repo = EmptyRepo();
        AnswerWith(new EngineResponse.BuildVerified(Report(succeeded: false, mode: "fallback") with { Eligible = false, FallbackReason = "a project file changed" }));

        var answer = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], BuildOptions.Default with { FromRewrite = true }, parallelArtifacts: false, includeTreeStamp: false, TestContext.Current.CancellationToken);

        Assert.Null(answer);
        Assert.Equal(1, _transportCalls);
    }

    [Fact]
    public async Task An_unanswered_engine_falls_through_to_the_local_build()
    {
        using var repo = EmptyRepo();
        AnswerWith(new EngineResponse.Unanswered(ErrorCode.Timeout, "the Fuse engine did not answer within 10 s"));

        var answer = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], BuildOptions.Default, parallelArtifacts: true, includeTreeStamp: false, TestContext.Current.CancellationToken);

        Assert.Null(answer);
    }

    [Fact]
    public async Task Forced_msbuild_rejects_a_roslyn_answer_but_takes_a_coalesced_one()
    {
        using var repo = EmptyRepo();
        var forced = BuildOptions.Default with { ForceMsBuild = true, FromRewrite = true };

        var roslyn = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], forced, parallelArtifacts: false, includeTreeStamp: false, TestContext.Current.CancellationToken);
        Assert.Null(roslyn);
        Assert.True(Assert.IsType<EngineRequest.VerifyBuild>(_sent).Spec.ForceMsBuild);

        AnswerWith(new EngineResponse.BuildVerified(Report(succeeded: true, mode: "coalesced-msbuild")));
        var coalesced = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], forced, parallelArtifacts: false, includeTreeStamp: false, TestContext.Current.CancellationToken);
        Assert.NotNull(coalesced);
    }

    [Fact]
    public async Task Warnings_are_requested_and_listed_when_asked()
    {
        using var repo = EmptyRepo();
        AnswerWith(new EngineResponse.BuildVerified(Report(
            succeeded: true,
            mode: "roslyn-virtual",
            warningCount: 1,
            warnings: [new BuildVerifyReport.DiagnosticItem("App/Program.cs", 1, 1, "CS0618", "obsolete", "App")])));
        var options = new BuildOptions(20, false, true, FromRewrite: true);

        var answer = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], options, parallelArtifacts: false, includeTreeStamp: false, TestContext.Current.CancellationToken);

        Assert.NotNull(answer);
        var result = answer!;
        Assert.True(Assert.IsType<EngineRequest.VerifyBuild>(_sent).Spec.IncludeWarnings);
        Assert.Contains("  App/Program.cs(1,1): warning CS0618: obsolete", result.Text, StringComparison.Ordinal);
        Assert.Contains("; 1 warning(s)", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_non_candidate_never_queries_the_engine()
    {
        using var repo = EmptyRepo();

        var plain = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj"], BuildOptions.Default, parallelArtifacts: false, includeTreeStamp: false, TestContext.Current.CancellationToken);
        var custom = await BuildOperation.TryVerifyBuildAsync(
            repo.Root, repo.Root.Path, ["App/App.csproj", "-c", "Release"], BuildOptions.Default with { FromRewrite = true }, parallelArtifacts: true, includeTreeStamp: false, TestContext.Current.CancellationToken);

        Assert.Null(plain);
        Assert.Null(custom);
        Assert.Equal(0, _transportCalls);
    }

    [Fact]
    public async Task A_parallel_artifacts_build_answers_from_the_engine_without_a_local_build()
    {
        using var repo = EmptyRepo();
        AnswerWith(new EngineResponse.BuildVerified(Report(succeeded: true, mode: "coalesced-msbuild")));

        var result = await BuildOperation.RunAsync(
            repo.Root, repo.Root.Path, [repo.Full("App/App.csproj"), "--parallel-artifacts"], BuildOptions.Default, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("fuse: build succeeded", result.Text, StringComparison.Ordinal);
        Assert.Equal(1, _transportCalls);
    }

    [Fact]
    public async Task A_raw_msbuild_token_reaches_the_engine_as_force_msbuild()
    {
        using var repo = EmptyRepo();
        AnswerWith(new EngineResponse.BuildVerified(Report(succeeded: true, mode: "coalesced-msbuild")));

        var result = await BuildOperation.RunAsync(
            repo.Root, repo.Root.Path, [repo.Full("App/App.csproj"), "--parallel-artifacts", "--msbuild"], BuildOptions.Default, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.True(Assert.IsType<EngineRequest.VerifyBuild>(_sent).Spec.ForceMsBuild);
    }

    private void AnswerWith(EngineResponse response) =>
        BuildOperation.VerifyBuildTransport = (root, request, timeout, cancellationToken) =>
        {
            _sent = request;
            _transportCalls++;
            return Task.FromResult(response);
        };

    private static FixtureRepo EmptyRepo() =>
        FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/App.csproj"] = "<Project></Project>\n",
            ["App/Program.cs"] = "class Program {}\n",
        });

    private static BuildVerifyReport Report(
        bool succeeded,
        string mode,
        int warningCount = 0,
        BuildVerifyReport.DiagnosticItem[]? errors = null,
        BuildVerifyReport.DiagnosticItem[]? warnings = null) =>
        new(
            Eligible: true,
            Mode: mode,
            Succeeded: succeeded,
            ElapsedMs: 250,
            FallbackReason: "",
            TreeHash: "abc123def456",
            TreeFiles: 2,
            WarningCount: warningCount,
            UpstreamDeclarationsUnchanged: true,
            Errors: errors,
            Warnings: warnings);
}
