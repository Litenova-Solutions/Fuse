using System.Buffers;
using System.Text;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
namespace Fuse.Tests.Unit;

public class ScaleLimitsAndIdentityTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void PlanLimits_and_JudgeLimits_hold_v8_256_512_bounds_and_scaling_formulas()
    {
        Assert.Equal(256, PlanLimits.MaxWorkers);
        Assert.Equal(512, PlanLimits.MaxLiveRegistrations);
        Assert.Equal(256, PlanLimits.MaxPatternsPerRegistration);
        Assert.Equal(256, PlanLimits.MaxGuards);
        Assert.Equal(256, PlanLimits.MaxWatchSubscribers);
        Assert.Equal(512, PlanLimits.MaxWatchEventsPerSubscriber);
        Assert.Equal(16, PlanLimits.MaxBaselineStoreKeys);

        Assert.Equal(256, JudgeLimits.MaxCandidates);
        Assert.Equal(2 * 1024 * 1024, JudgeLimits.MaxDiffBytes);
        Assert.Equal(128 * 1024 * 1024, JudgeLimits.MaxTotalDiffBytes);

        Assert.Equal(16, PlanLimits.SessionViewsCap(1 * Gb));
        Assert.Equal(64, PlanLimits.SessionViewsCap(8 * Gb));
        Assert.Equal(256, PlanLimits.SessionViewsCap(64 * Gb));

        Assert.Equal(64, PlanLimits.KeptAnswersCap(1 * Gb));
        Assert.Equal(256, PlanLimits.KeptAnswersCap(8 * Gb));
        Assert.Equal(512, PlanLimits.KeptAnswersCap(32 * Gb));

        Assert.Equal(512, PlanLimits.SliceTestCacheCap(1 * Gb));
        Assert.Equal(1024, PlanLimits.SliceTestCacheCap(16 * Gb));
        Assert.Equal(4096, PlanLimits.SliceTestCacheCap(128 * Gb));
    }

    [Fact]
    public void ProcessIdentity_round_trips_tokens_and_checks_current_process_liveness()
    {
        var current = ProcessIdentity.Current();
        Assert.Equal(Environment.ProcessId, current.Pid);
        Assert.True(ProcessIdentity.IsAlive(current));

        var token = current.FormatToken();
        Assert.True(ProcessIdentity.TryParseToken(token, out var parsed));
        Assert.Equal(current, parsed);

        Assert.True(ProcessIdentity.TryParseToken("pid:42", out var legacy));
        Assert.Equal(new ProcessIdentity(42, null), legacy);

        Assert.False(ProcessIdentity.TryParseToken("pid:0", out _));
        Assert.False(ProcessIdentity.TryParseToken("pid:42@0", out _));
        Assert.False(ProcessIdentity.TryParseToken("other:42", out _));

        // Verify Linux /proc/<pid>/stat parsing skips parenthesized command names containing spaces and ')'.
        var statLine = "1234 (my (weird) proc) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 987654321 20 21";
        Assert.Equal(987654321L, ProcessIdentity.ParseLinuxStatStartTicks(statLine));

        // Wrong start ticks on current PID means PID reuse: not alive.
        if (current.StartTimeTicks is { } ticks)
            Assert.False(ProcessIdentity.IsAlive(new ProcessIdentity(current.Pid, ticks + 10_000_000_000L)));
    }

    [Fact]
    public void SessionId_FileKey_keeps_clean_names_and_hash_suffixes_altered_names_without_collision()
    {
        Assert.True(SessionId.TryParse("worker-1", out var clean));
        Assert.Equal("worker-1", clean.FileKey);

        Assert.True(SessionId.TryParse("a/b", out var slash));
        Assert.True(SessionId.TryParse("a:b", out var colon));
        Assert.NotEqual(slash.FileKey, colon.FileKey);
        Assert.StartsWith("a-b-", slash.FileKey, StringComparison.Ordinal);
        Assert.StartsWith("a-b-", colon.FileKey, StringComparison.Ordinal);
        Assert.Equal("a-b-".Length + 8, slash.FileKey.Length);

        Assert.True(SessionId.TryParse("...", out var dots));
        Assert.StartsWith("session-", dots.FileKey, StringComparison.Ordinal);
    }

    [Fact]
    public void SliceKey_normalizes_hex_to_lowercase()
    {
        var upper = new string('A', 64);
        Assert.True(SliceKey.TryParse(upper, out var key));
        Assert.Equal(new string('a', 64), key.Value);
        Assert.False(SliceKey.TryParse("not-hex!", out _));
    }

    [Fact]
    public void Restart_keeps_minimal_json_while_other_responses_echo_request_id_and_retryable()
    {
        var restartJson = ProtocolJson.Serialize(new EngineResponse.Restart());
        Assert.Equal("{\"status\":\"Restart\"}", restartJson);

        var ack = new EngineResponse.Acknowledged { RequestId = "req-42" };
        var ackRoundTrip = Assert.IsType<EngineResponse.Acknowledged>(ProtocolJson.ReadResponse(ProtocolJson.Serialize(ack)));
        Assert.Equal("req-42", ackRoundTrip.RequestId);

        var unanswered = new EngineResponse.Unanswered(ErrorCode.Timeout, "truncated") { Retryable = true, RequestId = "req-99" };
        var unansweredRoundTrip = Assert.IsType<EngineResponse.Unanswered>(ProtocolJson.ReadResponse(ProtocolJson.Serialize(unanswered)));
        Assert.True(unansweredRoundTrip.Retryable);
        Assert.Equal("req-99", unansweredRoundTrip.RequestId);
    }

    [Fact]
    public void New_session_guard_and_watch_wire_types_round_trip_via_utf8_buffers()
    {
        EngineRequest batch = new EngineRequest.BeginSessions(
        [
            new SessionRegistrationSpec("w1", ["src/**"], Pid: 123, ProcessStartTicks: 456789),
        ])
        {
            BuildId = "8.0.0/test",
            RequestId = "batch-1",
        };

        var buffer = new ArrayBufferWriter<byte>();
        ProtocolJson.Serialize(buffer, batch);
        Assert.Equal("8.0.0/test", ProtocolJson.ReadBuildId(buffer.WrittenSpan));
        var parsedBatch = Assert.IsType<EngineRequest.BeginSessions>(ProtocolJson.ReadRequest(buffer.WrittenSpan));
        Assert.Single(parsedBatch.Sessions);
        Assert.Equal(456789L, parsedBatch.Sessions[0].ProcessStartTicks);

        var refresh = Assert.IsType<EngineRequest.RefreshSession>(
            ProtocolJson.ReadRequest(ProtocolJson.Serialize(new EngineRequest.RefreshSession("w1") { BuildId = "8.0.0/test" })));
        Assert.Equal("w1", refresh.Name);

        var guards = Assert.IsType<EngineResponse.GuardsListed>(
            ProtocolJson.ReadResponse(ProtocolJson.Serialize(new EngineResponse.GuardsListed([new ReportedGuard("api", ["src/Api/**"])]))));
        Assert.Single(guards.Guards);

        var gap = new WatchEvent.Gap { Seq = 12, DroppedCount = 5, Message = "5 dropped" };
        var gapLine = gap.ToLine();
        Assert.Equal("gap", gapLine.EventType);
        Assert.Equal(12, gapLine.Seq);
        Assert.Equal(5, gapLine.DroppedCount);

        var began = new WatchEvent.SessionBegan { Seq = 13, Session = "w1", Patterns = ["src/**"], Pid = 123 };
        Assert.Equal("session_began", began.ToLine().EventType);

        var ended = new WatchEvent.SessionEnded { Seq = 14, Session = "w1", Reason = "pid_exited" };
        Assert.Equal("session_ended", ended.ToLine().EventType);
        Assert.Equal("pid_exited", ended.ToLine().Reason);

        Assert.Equal("8.0.0/test", ProtocolJson.ReadBuildId(Encoding.UTF8.GetBytes("{\"request\":\"FutureRequest\",\"nested\":{\"buildId\":\"wrong\"},\"buildId\":\"8.0.0/test\"}")));
    }
}
