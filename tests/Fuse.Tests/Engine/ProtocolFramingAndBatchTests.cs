using System.Buffers;
using System.IO.Pipes;
using System.Text;
using Fuse.Client;
using Fuse.Cli;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Operations;
using Fuse.Operations.Check;
using Fuse.Operations.Control;
using Fuse.Operations.Test;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     The v2 pipe framing, backoff, batch, lock, and CLI parse behavior: frames are bounded UTF-8 over one pooled
///     reader with a clean end told apart from a cut-off frame, retries wait with full jitter and Busy staggers by
///     queue position, <c>fuse batch</c> dispatches concurrently and emits in input order exiting 2 on any
///     Unanswered, engine copies and starts are single-flight under their split locks, and the test, watch, status,
///     and session words parse into <c>ParseResult&lt;T&gt;</c> before any repository is found.
/// </summary>
public class ProtocolFramingAndBatchTests
{
    [Fact]
    public async Task Two_lines_in_one_read_are_both_returned()
    {
        var reader = new PipeLineReader(new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}\n{\"b\":2}\n")));

        Assert.Equal("{\"a\":1}", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        Assert.Equal("{\"b\":2}", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        Assert.Null(await reader.ReadLineAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Two_frames_arriving_together_on_an_open_stream_are_both_returned_without_waiting_for_more()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        var reader = new PipeLineReader(pipe.Reader.AsStream());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, timeout.Token);
        try
        {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("one\ntwo\n"), cancellation.Token);
            await pipe.Writer.FlushAsync(cancellation.Token);

            Assert.Equal("one", await reader.ReadLineAsync(cancellation.Token));
            Assert.Equal("two", await reader.ReadLineAsync(cancellation.Token));
        }
        finally
        {
            reader.Complete();
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Fact]
    public async Task A_line_split_across_reads_is_joined_and_its_tail_read_at_the_end()
    {
        var reader = new PipeLineReader(new ChunkedStream(Encoding.UTF8.GetBytes("first line\nsecond"), chunk: 3));

        Assert.Equal("first line", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        Assert.Equal("second", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        Assert.Null(await reader.ReadLineAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Frames_carry_their_bytes_and_a_clean_end_is_empty()
    {
        var reader = new PipeLineReader(new MemoryStream(Encoding.UTF8.GetBytes("one\ntwo\n")));

        var first = await reader.ReadFrameAsync(TestContext.Current.CancellationToken);
        var second = await reader.ReadFrameAsync(TestContext.Current.CancellationToken);
        var end = await reader.ReadFrameAsync(TestContext.Current.CancellationToken);

        Assert.Equal("one", Encoding.UTF8.GetString(first.Bytes.Span));
        Assert.False(first.IsTruncatedEof);
        Assert.False(first.IsCleanEof);
        Assert.Equal("two", Encoding.UTF8.GetString(second.Bytes.Span));
        Assert.True(end.IsCleanEof);
        Assert.Equal(0, end.Bytes.Length);
    }

    [Fact]
    public async Task A_stream_ending_inside_a_frame_reports_it_truncated()
    {
        var reader = new PipeLineReader(new MemoryStream(Encoding.UTF8.GetBytes("{\"status\":\"Acknowledged\"")));

        var frame = await reader.ReadFrameAsync(TestContext.Current.CancellationToken);

        Assert.True(frame.IsTruncatedEof);
        Assert.False(frame.IsCleanEof);
        Assert.Equal("{\"status\":\"Acknowledged\"", Encoding.UTF8.GetString(frame.Bytes.Span));
    }

    [Fact]
    public async Task A_frame_at_the_limit_is_read_whole()
    {
        var text = new string('x', 1024);
        var reader = new PipeLineReader(new MemoryStream(Encoding.UTF8.GetBytes(text + "\n")), maxLineBytes: 1024);

        var frame = await reader.ReadFrameAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1024, frame.Bytes.Length);
        Assert.False(frame.IsTruncatedEof);
    }

    [Fact]
    public async Task A_frame_over_the_limit_is_refused()
    {
        var reader = new PipeLineReader(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 1025) + "\n")), maxLineBytes: 1024);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadFrameAsync(TestContext.Current.CancellationToken));

        Assert.Contains("1024", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_frame_that_reaches_the_limit_before_its_newline_is_refused()
    {
        var reader = new PipeLineReader(new ChunkedStream(Encoding.UTF8.GetBytes(new string('x', 3000)), chunk: 256), maxLineBytes: 1024);

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadFrameAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_one_shot_line_reader_returns_a_line_a_partial_line_then_null()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}\nstraggler"));

        Assert.Equal("{\"a\":1}", await PipeFraming.ReadLineAsync(stream, TestContext.Current.CancellationToken));
        Assert.Null(await PipeFraming.ReadLineAsync(new MemoryStream(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_request_serialized_straight_to_a_buffer_writer_round_trips_through_the_frame_reader()
    {
        var request = new EngineRequest.Ping { BuildId = "build-1", RequestId = "7-3", WaitMs = 250, WorktreeRoot = "/repo" };
        var buffer = new ArrayBufferWriter<byte>();
        ProtocolJson.Serialize(buffer, request);
        buffer.GetSpan(1)[0] = (byte)'\n';
        buffer.Advance(1);

        var reader = new PipeLineReader(new MemoryStream(buffer.WrittenMemory.ToArray()));
        var frame = await reader.ReadFrameAsync(TestContext.Current.CancellationToken);
        var answered = ProtocolJson.ReadRequest(frame.Bytes.Span);

        Assert.Equal("build-1", ProtocolJson.ReadBuildId(frame.Bytes.Span));
        Assert.IsType<EngineRequest.Ping>(answered);
        Assert.Equal("7-3", answered!.RequestId);
        Assert.Equal(250, answered.WaitMs);
    }

    [Fact]
    public void Restart_keeps_its_exact_minimal_shape_and_a_request_id_echoes_only_when_present()
    {
        Assert.Equal("{\"status\":\"Restart\"}", ProtocolJson.Serialize(new EngineResponse.Restart()));
        Assert.Contains("\"requestId\":\"9-1\"", ProtocolJson.Serialize(new EngineResponse.Restart { RequestId = "9-1" }));
        Assert.Contains("\"requestId\":\"9-2\"", ProtocolJson.Serialize(new EngineResponse.Acknowledged { RequestId = "9-2" }));
    }

    [Fact]
    public void A_retryable_unanswered_round_trips_its_flag()
    {
        var line = ProtocolJson.Serialize(new EngineResponse.Unanswered(ErrorCode.Timeout, "try again") { Retryable = true, RequestId = "9-3" });
        var read = Assert.IsType<EngineResponse.Unanswered>(ProtocolJson.ReadResponse(line));

        Assert.True(read.Retryable);
        Assert.Equal("9-3", read.RequestId);
        Assert.Equal(ErrorCode.Timeout, read.Code);
    }

    [Fact]
    public void The_attempt_cap_doubles_from_the_base_and_stops_at_the_maximum()
    {
        for (var attempt = 0; attempt <= 12; attempt++)
        {
            var capMs = Math.Min(Backoff.MaxDelay.TotalMilliseconds, Backoff.BaseDelay.TotalMilliseconds * Math.Pow(2, attempt));
            var expected = TimeSpan.FromTicks((long)(TimeSpan.FromMilliseconds(capMs).Ticks * 0.5));
            Assert.Equal(expected, Backoff.Compute(attempt, 0.5));
            Assert.Equal(TimeSpan.Zero, Backoff.Compute(attempt, 0.0));
            Assert.True(Backoff.Compute(attempt, 0.999) <= TimeSpan.FromMilliseconds(capMs));
        }
    }

    [Fact]
    public void The_restart_cap_doubles_from_300_milliseconds()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(150), Backoff.ComputeRestart(1, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(300), Backoff.ComputeRestart(2, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(600), Backoff.ComputeRestart(3, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(2500), Backoff.ComputeRestart(50, 0.5));
    }

    [Fact]
    public void Busy_waits_clamp_the_estimate_and_stagger_by_position()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(200), Backoff.ComputeBusy(0, 200, 0.0));
        Assert.Equal(TimeSpan.FromMilliseconds(50), Backoff.ComputeBusy(0, 0, 0.9));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), Backoff.ComputeBusy(0, 999_999, 0.0));
        Assert.Equal(TimeSpan.FromMilliseconds(350), Backoff.ComputeBusy(10, 100, 0.5));
        Assert.True(Backoff.ComputeBusy(10, 100, 0.5) > Backoff.ComputeBusy(0, 100, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), Backoff.ComputeBusy(100_000, 5000, 0.999));
    }

    [Fact]
    public void Drawn_delays_stay_inside_their_caps()
    {
        var random = new Random(42);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var delay = Backoff.ForAttempt(attempt, random);
            Assert.True(delay >= TimeSpan.Zero && delay <= Backoff.MaxDelay);
            var busy = Backoff.ForBusy(new EngineResponse.Busy(3, 250), random);
            Assert.True(busy >= TimeSpan.FromMilliseconds(250) && busy <= Backoff.MaxDelay);
        }
    }

    [Fact]
    public void Batch_concurrency_is_bounded_by_eight_and_the_processor_count() =>
        Assert.Equal(Math.Min(8, Math.Max(1, Environment.ProcessorCount)), BatchOperation.DispatchConcurrency);

    [Fact]
    public async Task Batch_dispatches_concurrently_and_emits_in_input_order()
    {
        var input = string.Join("\n", Enumerable.Range(0, 6).Select(i => $"{{\"request\":\"Ping\",\"requestId\":\"{i}\"}}")) + "\n";
        var output = new StringWriter();
        var inFlight = 0;
        var maxInFlight = 0;
        var gate = new Lock();

        var result = await BatchOperation.RunAsync(
            async (request, _, cancellationToken) =>
            {
                var index = int.Parse(request.RequestId);
                var now = Interlocked.Increment(ref inFlight);
                lock (gate)
                    maxInFlight = Math.Max(maxInFlight, now);
                try
                {
                    await Task.Delay((6 - index) * 30, cancellationToken);
                    return new EngineResponse.MemoryYielded(index, 0);
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
            new StringReader(input),
            output,
            TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Equal(0, result.ExitCode);
        Assert.True(maxInFlight >= Math.Min(2, BatchOperation.DispatchConcurrency), $"expected concurrent dispatch, saw at most {maxInFlight} in flight");
        var answers = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Assert.IsType<EngineResponse.MemoryYielded>(ProtocolJson.ReadResponse(line)).ReclaimedBytes).ToArray();
        Assert.Equal([0, 1, 2, 3, 4, 5], answers);
    }

    [Fact]
    public async Task Batch_exits_2_when_any_line_is_unanswered_and_still_emits_every_line_in_order()
    {
        var input = string.Join("\n", Enumerable.Range(0, 5).Select(i => $"{{\"request\":\"Ping\",\"requestId\":\"{i}\"}}")) + "\n";
        var output = new StringWriter();

        var result = await BatchOperation.RunAsync(
            (request, _, _) =>
            {
                var index = int.Parse(request.RequestId);
                Task<EngineResponse> answer = Task.FromResult<EngineResponse>(index == 2
                    ? new EngineResponse.Unanswered(ErrorCode.Internal, "not answered")
                    : new EngineResponse.MemoryYielded(index, 0));
                return answer;
            },
            new StringReader(input),
            output,
            TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Equal(2, result.ExitCode);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, lines.Length);
        Assert.Equal(0, Assert.IsType<EngineResponse.MemoryYielded>(ProtocolJson.ReadResponse(lines[0])).ReclaimedBytes);
        Assert.IsType<EngineResponse.Unanswered>(ProtocolJson.ReadResponse(lines[2]));
        Assert.Equal(4, Assert.IsType<EngineResponse.MemoryYielded>(ProtocolJson.ReadResponse(lines[4])).ReclaimedBytes);
    }

    [Fact]
    public async Task Batch_answers_an_unreadable_line_in_its_place_and_skips_blank_lines()
    {
        var sends = 0;
        var output = new StringWriter();

        var result = await BatchOperation.RunAsync(
            (_, _, _) =>
            {
                Interlocked.Increment(ref sends);
                return Task.FromResult<EngineResponse>(new EngineResponse.Acknowledged());
            },
            new StringReader("\nnot json\n{\"request\":\"Ping\"}\n\n"),
            output,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, sends);
        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Equal(2, result.ExitCode);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var invalid = Assert.IsType<EngineResponse.Unanswered>(ProtocolJson.ReadResponse(lines[0]));
        Assert.Contains("invalid batch request line", invalid.Message, StringComparison.Ordinal);
        Assert.IsType<EngineResponse.Acknowledged>(ProtocolJson.ReadResponse(lines[1]));
    }

    [Fact]
    public async Task Batch_refuses_arguments_before_any_send()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });

        var result = await BatchOperation.RunAsync(repo.Root, ["extra"], new StringReader(""), new StringWriter(), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains(BatchOperation.Usage, result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Watch_words_parse_to_a_result_before_any_repository()
    {
        var one = Parsed(SessionCliCommand.ParseWatch(["--session", "w1"]));
        Assert.Equal("w1", one.Session);
        Assert.False(one.All);
        Assert.False(one.Json);

        var all = Parsed(SessionCliCommand.ParseWatch(["--session=w2", "--json"]));
        Assert.Equal("w2", all.Session);
        Assert.True(all.Json);

        var every = Parsed(SessionCliCommand.ParseWatch(["--all"]));
        Assert.True(every.All);
        Assert.Null(every.Session);

        Assert.True(Refused(SessionCliCommand.ParseWatch([])));
        Assert.True(Refused(SessionCliCommand.ParseWatch(["--all", "--session", "w1"])));
        Assert.True(Refused(SessionCliCommand.ParseWatch(["--session"])));
        Assert.True(Refused(SessionCliCommand.ParseWatch(["--bogus"])));
        Assert.True(Refused(SessionCliCommand.ParseWatch(["--all", "--all"])));
        Assert.True(Refused(SessionCliCommand.ParseWatch(["--session", "w1", "--session", "w2"])));
        Assert.True(Refused(SessionCliCommand.ParseWatch(["--session", " "])));
    }

    [Fact]
    public void Status_words_parse_to_a_result_before_any_repository()
    {
        Assert.False(Parsed(ControlCliCommand.ParseStatus([])).Json);
        Assert.True(Parsed(ControlCliCommand.ParseStatus(["--json"])).Json);
        Assert.True(Parsed(ControlCliCommand.ParseStatus(["--json", "--json"])).Json);

        var refused = ControlCliCommand.ParseStatus(["--yaml"]);
        Assert.True(Refused(refused));
        Assert.Contains("--yaml", ((ParseResult<ControlCliCommand.StatusArguments>.Refused)refused).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Session_words_parse_their_subcommand_before_any_repository()
    {
        var begin = Parsed(SessionCliCommand.ParseSession(["begin", "w1", "--paths", "*.cs"]));
        Assert.Equal("begin", begin.Subcommand);
        Assert.Equal(["w1", "--paths", "*.cs"], begin.Rest);
        Assert.Equal("list", Parsed(SessionCliCommand.ParseSession(["list"])).Subcommand);

        Assert.True(Refused(SessionCliCommand.ParseSession([])));
        var bogus = SessionCliCommand.ParseSession(["bogus"]);
        Assert.True(Refused(bogus));
        Assert.Contains("bogus", ((ParseResult<SessionCliCommand.SessionArguments>.Refused)bogus).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Test_words_parse_to_a_result_with_their_scope_choices()
    {
        var plain = Parsed(TestCliCommand.ParseTest([], null));
        Assert.Empty(plain.Passthrough);
        Assert.False(plain.All);
        Assert.False(plain.Failed);
        Assert.Equal(TestOperation.DefaultMaxFailures, plain.MaxFailures);
        Assert.Null(plain.Session);

        Assert.True(Parsed(TestCliCommand.ParseTest(["--all"], null)).All);
        Assert.True(Parsed(TestCliCommand.ParseTest(["--failed"], null)).Failed);
        Assert.True(Refused(TestCliCommand.ParseTest(["--failed", "--all"], null)));
        Assert.True(Refused(TestCliCommand.ParseTest(["--failed", "Tests.csproj"], null)));

        var flags = Parsed(TestCliCommand.ParseTest(["--clean", "--no-cache", "--max-failures", "3"], null));
        Assert.True(flags.Clean);
        Assert.True(flags.NoCache);
        Assert.Equal(3, flags.MaxFailures);

        Assert.True(Refused(TestCliCommand.ParseTest(["--max-failures=0"], null)));
        Assert.True(Refused(TestCliCommand.ParseTest(["--max-failures", "2147483647"], null)));
        Assert.True(Refused(TestCliCommand.ParseTest(["--max-failures"], null)));
        Assert.True(Refused(TestCliCommand.ParseTest(["--max-failures", "many"], null)));
        Assert.True(Refused(TestCliCommand.ParseTest(["--session"], null)));

        var nearMiss = TestCliCommand.ParseTest(["--ally"], null);
        Assert.True(Refused(nearMiss));
        Assert.Contains("did you mean '--all'", ((ParseResult<TestCliCommand.TestArguments>.Refused)nearMiss).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Test_words_take_the_session_from_the_flag_or_the_environment_and_refuse_an_invalid_environment_one()
    {
        Assert.Equal("explicit", Parsed(TestCliCommand.ParseTest(["--session", "explicit"], new string('x', 300))).Session);
        Assert.Equal("worker-1", Parsed(TestCliCommand.ParseTest([], "worker-1")).Session);
        Assert.Null(Parsed(TestCliCommand.ParseTest([], "")).Session);
        Assert.Null(Parsed(TestCliCommand.ParseTest([], null)).Session);

        var refused = TestCliCommand.ParseTest([], new string('x', 300));
        Assert.True(Refused(refused));
        Assert.Contains("FUSE_SESSION", ((ParseResult<TestCliCommand.TestArguments>.Refused)refused).Message, StringComparison.Ordinal);
        Assert.True(Refused(TestCliCommand.ParseTest([], "bad\u0001name")));
    }

    [Fact]
    public void Gate_words_take_the_session_from_the_flag_or_the_environment_and_refuse_an_invalid_environment_one()
    {
        Assert.Equal("explicit", Parsed(GateOperation.Parse(["--session", "explicit"], new string('x', 300))).Session);
        Assert.Equal("worker-1", Parsed(GateOperation.Parse([], "worker-1")).Session);
        Assert.Null(Parsed(GateOperation.Parse([], "")).Session);
        Assert.Null(Parsed(GateOperation.Parse([], null)).Session);

        var refused = GateOperation.Parse([], new string('x', 300));
        Assert.True(Refused(refused));
        Assert.Contains("FUSE_SESSION", ((ParseResult<GateOperation.GateArguments>.Refused)refused).Message, StringComparison.Ordinal);
        Assert.True(Refused(GateOperation.Parse([], "bad\u0001name")));
    }

    [Fact]
    public void Check_refuses_a_set_but_invalid_environment_session()
    {
        Assert.Contains("FUSE_SESSION", CheckCliCommand.EnvironmentSessionRefusal(new string('x', 300))!, StringComparison.Ordinal);
        Assert.NotNull(CheckCliCommand.EnvironmentSessionRefusal("bad\u0001name"));
        Assert.Null(CheckCliCommand.EnvironmentSessionRefusal("worker-1"));
        Assert.Null(CheckCliCommand.EnvironmentSessionRefusal(""));
        Assert.Null(CheckCliCommand.EnvironmentSessionRefusal(null));
    }

    [Fact]
    public void Test_words_pass_everything_after_the_separator_to_dotnet_test()
    {
        var parsed = Parsed(TestCliCommand.ParseTest(["--session", "w1", "--", "--all", "--failed"], null));

        Assert.Equal("w1", parsed.Session);
        Assert.False(parsed.All);
        Assert.False(parsed.Failed);
        Assert.Equal(["--all", "--failed"], parsed.Passthrough);
    }

    [Fact]
    public void An_engine_copy_is_made_once_under_its_per_build_lock()
    {
        var scratch = NewScratch();
        try
        {
            var source = NewSource(scratch);
            var copies = Path.Combine(scratch, "copies");
            var sourceCalls = 0;
            string Home()
            {
                Interlocked.Increment(ref sourceCalls);
                return source;
            }

            var first = EngineLauncher.EngineHome(copies, "build-1", Home);
            var second = EngineLauncher.EngineHome(copies, "build-1", Home);

            Assert.Equal(first, second);
            Assert.Equal(1, sourceCalls);
            Assert.True(File.Exists(Path.Combine(first, ".complete")));
            Assert.True(File.Exists(Path.Combine(first, "fuse.dll")));
            Assert.Equal(Path.Combine(copies, "engine-copy-build-1.lock"), EngineLauncher.EngineCopyLockPath(copies, "build-1"));
            Assert.True(File.Exists(EngineLauncher.EngineCopyLockPath(copies, "build-1")));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void Concurrent_engine_copies_of_one_build_agree_on_one_home()
    {
        var scratch = NewScratch();
        try
        {
            var source = NewSource(scratch);
            var copies = Path.Combine(scratch, "copies");
            var sourceCalls = 0;
            var homes = new string[8];

            Parallel.For(0, homes.Length, i => homes[i] = EngineLauncher.EngineHome(copies, "build-2", () =>
            {
                Interlocked.Increment(ref sourceCalls);
                return source;
            }));

            Assert.All(homes, home => Assert.Equal(homes[0], home));
            Assert.Equal(1, sourceCalls);
            Assert.True(File.Exists(Path.Combine(homes[0], ".complete")));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void Orphan_staging_copies_older_than_the_grace_are_removed_and_young_ones_kept()
    {
        var scratch = NewScratch();
        try
        {
            var source = NewSource(scratch);
            var copies = Path.Combine(scratch, "copies");
            Directory.CreateDirectory(copies);
            var oldStaging = Path.Combine(copies, "build-3.aaaaaaaa");
            var youngStaging = Path.Combine(copies, "build-3.bbbbbbbb");
            Directory.CreateDirectory(oldStaging);
            Directory.CreateDirectory(youngStaging);
            File.WriteAllText(Path.Combine(oldStaging, "fuse.dll"), "stale");
            File.WriteAllText(Path.Combine(youngStaging, "fuse.dll"), "fresh");
            Directory.SetLastWriteTimeUtc(oldStaging, DateTime.UtcNow.AddHours(-1));

            var home = EngineLauncher.EngineHome(copies, "build-3", () => source);

            Assert.True(File.Exists(Path.Combine(home, ".complete")));
            Assert.False(Directory.Exists(oldStaging));
            Assert.True(Directory.Exists(youngStaging));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void The_start_lock_lives_in_the_repository_state_directory() =>
        Assert.Equal("/state/engine-start.lock", EngineLauncher.EngineStartLockPath("/state").Replace('\\', '/'));

    [Fact]
    public async Task A_pipe_with_no_socket_file_has_no_listener()
    {
        var name = "fuse-test-none-" + Guid.NewGuid().ToString("N");
        var expected = OperatingSystem.IsWindows();

        Assert.Equal(expected, await EngineClient.PipeHasListenerAsync(name, TestContext.Current.CancellationToken));
        Assert.Equal(expected, EngineClient.PipeHasListener(name));
    }

    [Fact]
    public void Session_file_keys_suffix_altered_names_so_they_never_collide()
    {
        Assert.True(SessionId.TryParse("worker-1", out var safe));
        Assert.Equal("worker-1", safe!.FileKey);
        Assert.True(SessionId.TryParse("a/b", out var slashed));
        Assert.True(SessionId.TryParse("a-b", out var dashed));
        Assert.NotEqual(slashed!.FileKey, dashed!.FileKey);
        Assert.StartsWith("a-b-", slashed.FileKey, StringComparison.Ordinal);
        Assert.Equal(12, slashed.FileKey.Length);
    }

    [Fact]
    public void Slice_keys_normalize_to_lowercase_hexadecimal()
    {
        Assert.True(SliceKey.TryParse("AbCDef01", out var key));
        Assert.Equal("abcdef01", key!.Value);
        Assert.False(SliceKey.TryParse("zz", out _));
        Assert.False(SliceKey.TryParse(null, out _));
        Assert.False(SliceKey.TryParse("", out _));
    }

    [Fact]
    public async Task Batch_over_a_real_engine_answers_every_line_in_order()
    {
        using var repo = FixtureRepo.CreateStandard();
        var input = string.Join("\n", Enumerable.Range(0, 3).Select(_ => ProtocolJson.Serialize(new EngineRequest.Ping()))) + "\n";
        var output = new StringWriter();

        var result = await BatchOperation.RunAsync(repo.Root, [], new StringReader(input), output, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.All(lines, line => Assert.IsType<EngineResponse.Acknowledged>(ProtocolJson.ReadResponse(line)));
    }

    [Fact]
    public async Task Concurrent_sends_over_one_session_each_read_their_own_answer()
    {
        using var repo = FixtureRepo.CreateStandard();

        await EngineClient.RunBatchSessionAsync(repo.Root, async send =>
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => send(new EngineRequest.Ping(), TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken)));
            Assert.All(answers, answer => Assert.IsType<EngineResponse.Acknowledged>(answer));
            var ids = answers.Select(answer => answer.RequestId).ToArray();
            Assert.All(ids, id => Assert.False(string.IsNullOrEmpty(id)));
            Assert.Equal(4, ids.Distinct().Count());
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_answer_cut_off_mid_frame_is_retried_then_unanswered_retryable()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        using var engine = new FakeDroppingEngine(repo.Root, truncate: true);

        var response = await EngineClient.SendAsync(repo.Root, new EngineRequest.Ping(), TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        var unanswered = Assert.IsType<EngineResponse.Unanswered>(response);
        Assert.True(unanswered.Retryable);
        Assert.Contains("middle of its answer", unanswered.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_closed_without_an_answer_is_unanswered_retryable()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        using var engine = new FakeDroppingEngine(repo.Root, truncate: false);

        var response = await EngineClient.SendAsync(repo.Root, new EngineRequest.Ping(), TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        var unanswered = Assert.IsType<EngineResponse.Unanswered>(response);
        Assert.True(unanswered.Retryable);
        Assert.Contains("closed the connection", unanswered.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("middle", unanswered.Message, StringComparison.Ordinal);
    }

    private static T Parsed<T>(ParseResult<T> result) => Assert.IsType<ParseResult<T>.Parsed>(result).Value;

    private static bool Refused<T>(ParseResult<T> result) => result is ParseResult<T>.Refused;

    private static string NewScratch() => Path.Combine(Path.GetTempPath(), "fuse-framing-test-" + Guid.NewGuid().ToString("N"));

    private static string NewSource(string scratch)
    {
        var source = Path.Combine(scratch, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "fuse.dll"), "payload");
        return source;
    }

    /// <summary>A read-only stream that returns at most <c>chunk</c> bytes per read, as a pipe can.</summary>
    private sealed class ChunkedStream(byte[] data, int chunk) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunk));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
    }

    /// <summary>
    ///     A pipe server under the root's engine pipe name that reads each request and then drops the connection,
    ///     either without an answer or after writing half of one without its newline, as a killed engine leaves it.
    /// </summary>
    private sealed class FakeDroppingEngine : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;

        public FakeDroppingEngine(Fuse.Paths.RepoRoot root, bool truncate)
        {
            var first = NewServer(root);
            _serving = ServeAsync(root, first, truncate, _stop.Token);
        }

        private static NamedPipeServerStream NewServer(Fuse.Paths.RepoRoot root) =>
            new(root.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        private static async Task ServeAsync(Fuse.Paths.RepoRoot root, NamedPipeServerStream pipe, bool truncate, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stop);
                    var next = NewServer(root);
                    await PipeFraming.ReadLineAsync(pipe, stop);
                    if (truncate)
                    {
                        await pipe.WriteAsync(Encoding.UTF8.GetBytes("{\"status\":\"Acknowledged\""), stop);
                        await pipe.FlushAsync(stop);
                    }

                    await pipe.DisposeAsync();
                    pipe = next;
                }
                catch (Exception e) when (e is OperationCanceledException or IOException)
                {
                    await pipe.DisposeAsync();
                    if (stop.IsCancellationRequested)
                        return;
                    pipe = NewServer(root);
                }
            }

            await pipe.DisposeAsync();
        }

        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _serving.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
            }

            _stop.Dispose();
        }
    }
}
