using System.Globalization;
using Fuse.Operations.Swarm.Runner;
using Fuse.Protocol.Swarm;
namespace Fuse.Tests.Swarm;

/// <summary>
///     Covers the swarm runner preset's per-worker thread cap and environment, the prompt's edit and guardrail
///     instructions, and the worker process's quota and authentication detection and its timeout, stall and
///     cancellation termination.
/// </summary>
public class SwarmRunnerPresetTests
{
    /// <summary>How long a real worker process is kept alive before it exits on its own, in seconds.</summary>
    private const int HangSeconds = 30;

    [Theory]
    [InlineData(1, 32, 8)]
    [InlineData(4, 32, 4)]
    [InlineData(16, 32, 2)]
    [InlineData(64, 32, 1)]
    [InlineData(8, 4, 1)]
    public void Worker_processor_count_divides_the_host_between_wide_swarms(int concurrentWorkers, int hostProcessors, int expected) =>
        Assert.Equal(expected, SwarmRunnerPreset.WorkerProcessorCount(concurrentWorkers, hostProcessors));

    [Theory]
    [InlineData("agentastic")]
    [InlineData("muse")]
    [InlineData("opencode")]
    [InlineData("cmd:my-agent")]
    public void Resolve_injects_the_session_and_the_build_thread_cap(string token)
    {
        var preset = SwarmRunnerPreset.Resolve(token, "/w/work", "plan-run-a", "/p/prompt.md", "/p/done.json", "a");

        Assert.Equal("plan-run-a", preset.EnvironmentVariables["FUSE_SESSION"]);
        Assert.Equal(
            SwarmRunnerPreset.WorkerProcessorCount(1, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture),
            preset.EnvironmentVariables["DOTNET_PROCESSOR_COUNT"]);
        Assert.Equal("1", preset.EnvironmentVariables["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("1", preset.EnvironmentVariables["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"]);
        Assert.Equal("1", preset.EnvironmentVariables["DOTNET_NOLOGO"]);
    }

    [Fact]
    public void Resolve_caps_the_threads_of_a_wide_swarm_by_its_worker_count()
    {
        var preset = SwarmRunnerPreset.Resolve("agentastic", "/w/work", "plan-run-a", "/p/prompt.md", "/p/done.json", "a", concurrentWorkers: 16);

        Assert.Equal(
            SwarmRunnerPreset.WorkerProcessorCount(16, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture),
            preset.EnvironmentVariables["DOTNET_PROCESSOR_COUNT"]);
    }

    [Fact]
    public void Prompt_asks_for_a_fuse_check_and_names_the_guardrails()
    {
        var claim = new PlanReport.ClaimEntry("slice-a", 1, "backend", "slot-1", "/w/slice", "plan-run-slice-a", "base") { OwnedFiles = ["Lib/A.cs"] };

        var text = SwarmPromptComposer.Compose(null, "plan-run", claim, attempt: 1, [], []);

        Assert.Contains("`fuse check <changed-files> --brief`", text, StringComparison.Ordinal);
        Assert.Contains("`fuse find <query>`", text, StringComparison.Ordinal);
        Assert.Contains("`fuse outline <paths>`", text, StringComparison.Ordinal);
        Assert.Contains("`fuse refs --symbol <name> --callers [--depth <n>]`", text, StringComparison.Ordinal);
        Assert.Contains("`fuse path <from> <to>`", text, StringComparison.Ordinal);
        Assert.Contains("`fuse impact <paths>`", text, StringComparison.Ordinal);
        Assert.Contains("`dotnet build <project> -m:1 --disable-build-servers`", text, StringComparison.Ordinal);
        Assert.Contains("Never run `git reset`", text, StringComparison.Ordinal);
        Assert.Contains("Never modify files outside the slice's owned files and folders.", text, StringComparison.Ordinal);
        Assert.Contains("print your concise summary as your final assistant message", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Rework Round", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Prompt_on_a_rework_round_carries_the_blaming_diagnostics()
    {
        var claim = new PlanReport.ClaimEntry("slice-a", 1, "backend", "slot-1", "/w/slice", "plan-run-slice-a", "base") { OwnedFiles = ["Lib/A.cs"] };

        var text = SwarmPromptComposer.Compose(
            null,
            "plan-run",
            claim,
            attempt: 2,
            ["Lib/A.cs(3,5): error CS0103: The name 'Missing' does not exist"],
            ["slice-b"]);

        Assert.Contains("## Rework Round 2", text, StringComparison.Ordinal);
        Assert.Contains("The name 'Missing' does not exist", text, StringComparison.Ordinal);
        Assert.Contains("slice-b", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("429 Too Many Requests")]
    [InlineData("error: rate limit exceeded")]
    [InlineData("rate_limit_exceeded")]
    [InlineData("provider said too many requests")]
    [InlineData("quota exhausted")]
    [InlineData("insufficient_quota")]
    [InlineData("your credit balance is zero")]
    [InlineData("401 Unauthorized")]
    [InlineData("403 Forbidden")]
    [InlineData("invalid api key")]
    [InlineData("authentication failed")]
    [InlineData("not logged in")]
    public void Worker_log_reads_a_quota_or_auth_failure(string text) =>
        Assert.True(SwarmWorkerProcess.ReadsAsQuotaOrAuthFailure(text));

    [Theory]
    [InlineData("")]
    [InlineData("error CS0429: Unreachable expression code detected")]
    [InlineData("Build succeeded with 0 warnings")]
    public void Worker_log_reads_no_failure_from_an_ordinary_log(string text) =>
        Assert.False(SwarmWorkerProcess.ReadsAsQuotaOrAuthFailure(text));

    [Fact]
    public async Task Worker_timeout_kills_the_process_tree()
    {
        var directory = Directory.CreateTempSubdirectory("fuse-swarm-").FullName;
        try
        {
            var outcome = await SwarmWorkerProcess.ExecuteAsync(
                Invocation(directory, stallTimeout: TimeSpan.FromSeconds(HangSeconds), hardTimeout: TimeSpan.FromSeconds(1)),
                TestContext.Current.CancellationToken);

            Assert.True(outcome.TimedOut);
            Assert.False(outcome.Stalled);
            Assert.True(outcome.ElapsedMs < 30_000, $"the attempt took {outcome.ElapsedMs} ms");
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public async Task Worker_stall_kills_the_process_tree()
    {
        var directory = Directory.CreateTempSubdirectory("fuse-swarm-").FullName;
        try
        {
            var outcome = await SwarmWorkerProcess.ExecuteAsync(
                Invocation(directory, stallTimeout: TimeSpan.FromSeconds(1), hardTimeout: TimeSpan.FromSeconds(HangSeconds)),
                TestContext.Current.CancellationToken);

            Assert.True(outcome.Stalled);
            Assert.False(outcome.TimedOut);
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public async Task Worker_cancellation_kills_the_process_tree_and_throws()
    {
        var directory = Directory.CreateTempSubdirectory("fuse-swarm-").FullName;
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => SwarmWorkerProcess.ExecuteAsync(
                    Invocation(directory, stallTimeout: TimeSpan.FromSeconds(HangSeconds), hardTimeout: TimeSpan.FromSeconds(HangSeconds)),
                    cancellation.Token));
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public async Task Worker_with_empty_logs_and_no_done_file_still_reports_an_outcome()
    {
        var directory = Directory.CreateTempSubdirectory("fuse-swarm-").FullName;
        try
        {
            var invocation = Invocation(directory, stallTimeout: TimeSpan.FromSeconds(10), hardTimeout: TimeSpan.FromSeconds(10), exitsAtOnce: true);

            var outcome = await SwarmWorkerProcess.ExecuteAsync(invocation, TestContext.Current.CancellationToken);

            Assert.Equal(0, outcome.ExitCode);
            Assert.False(outcome.QuotaOrAuthFailure);
            Assert.False(File.Exists(invocation.DonePath));
            Assert.Equal(invocation.DonePath, outcome.DonePath);
            Assert.True(File.Exists(invocation.LogPath), "the standard output log was not created");
        }
        finally
        {
            Cleanup(directory);
        }
    }

    /// <summary>Builds an invocation that runs a hanging process, or one that exits at once and writes nothing.</summary>
    /// <param name="directory">The attempt's state folder.</param>
    /// <param name="stallTimeout">How long the worker may write no output before it is killed.</param>
    /// <param name="hardTimeout">The attempt's wall-clock limit.</param>
    /// <param name="exitsAtOnce">True to run a process that exits zero immediately instead of hanging.</param>
    /// <returns>The worker attempt.</returns>
    private static SwarmWorkerInvocation Invocation(string directory, TimeSpan stallTimeout, TimeSpan hardTimeout, bool exitsAtOnce = false)
    {
        var (executable, arguments) = (OperatingSystem.IsWindows(), exitsAtOnce) switch
        {
            (true, true) => ("cmd.exe", (IReadOnlyList<string>)["/c", "exit 0"]),
            (false, true) => ("/bin/sh", (IReadOnlyList<string>)["-c", "exit 0"]),
            (true, false) => ("cmd.exe", (IReadOnlyList<string>)["/c", $"ping -n {HangSeconds + 1} 127.0.0.1 >nul"]),
            (false, false) => ("/bin/sh", (IReadOnlyList<string>)["-c", $"exec sleep {HangSeconds}"]),
        };
        return new SwarmWorkerInvocation(
            "slice-a",
            "cmd:fake",
            executable,
            arguments,
            new Dictionary<string, string>(StringComparer.Ordinal),
            PromptViaStdin: false,
            "prompt text",
            Path.Combine(directory, "prompt.md"),
            directory,
            Path.Combine(directory, "worker.log"),
            Path.Combine(directory, "done.json"),
            stallTimeout,
            hardTimeout);
    }

    /// <summary>Deletes an attempt's state folder, tolerating a file a killed child still holds.</summary>
    /// <param name="directory">The attempt's state folder.</param>
    private static void Cleanup(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
