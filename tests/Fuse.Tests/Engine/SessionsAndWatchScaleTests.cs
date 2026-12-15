using Fuse.Check.Diagnostics;
using Fuse.Check.Sessions;
using Fuse.Engine.Background;
using Fuse.Engine.Routing;
using Fuse.Engine.Scheduling;
using Fuse.Engine.Server;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Operations.Session;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Requests;
using Fuse.Dotnet.Test;
using Fuse.Telemetry;
using Fuse.Testing.Model;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Engine;

/// <summary>
///     Wave 2 scale for sessions, guards and watch: compiled path patterns with dynamic-programming <c>**</c>
///     matching and subtree compression, atomic session batches with pid and start stamp, the cached process
///     liveness check and proactive reaper, refresh, guard caps and listing, watch sequence numbers with gap,
///     heartbeat, replay and worktree filtering, and the formula-scaled LRU bounds of the answer store, background
///     check, speculative warmer, session views and baseline store.
/// </summary>
public class SessionsAndWatchScaleTests
{
    private const long Gb = 1024L * 1024 * 1024;

    private static readonly RepoRoot Root = FixtureRepo.CheckoutRoot;
    private static readonly RepoPath Calc = Root.PathOf("Lib/Calc.cs");
    private static readonly RepoPath Report = Root.PathOf("App/Report.cs");

    // ---------- PathPattern ----------

    [Fact]
    public void Compiled_patterns_keep_their_segments_and_literal_first_segment()
    {
        var compiled = PathPattern.Compile("Lib/**/*.cs");
        Assert.Equal(["Lib", "**", "*.cs"], compiled.Segments);
        Assert.Equal("Lib", compiled.FirstSegmentKey);
        Assert.True(compiled.HasWildcards);
        Assert.Null(PathPattern.Compile("**/*.cs").FirstSegmentKey);
        Assert.Equal("Lib", PathPattern.Compile("Lib/*/*.cs").FirstSegmentKey);
    }

    [Fact]
    public void Many_double_star_segments_match_in_polynomial_time()
    {
        // The pre-rewrite recursion took exponential time on this shape; the dynamic-programming table answers at once.
        Assert.False(PathPattern.Matches("**/**/**/**/*.cs", "a/b/c/d/e/f/g/h/i/j.txt"));
        Assert.True(PathPattern.Matches("**/**/**/**/*.cs", "a/b/c/d/e/f/g/h/i/j.cs"));
        Assert.True(PathPattern.Matches("a/**/b/**/c/**/d.cs", "a/x/y/b/p/q/c/r/s/d.cs"));
        Assert.False(PathPattern.Matches("a/**/b/**/c/**/d.cs", "a/x/y/b/p/q/c/r/s/e.cs"));
        Assert.False(PathPattern.Matches("Lib/**", "Lib"));
        Assert.True(PathPattern.Matches("**", "anything/at/all.cs"));
    }

    [Fact]
    public void The_first_segment_index_tests_only_matching_first_segments()
    {
        var index = new PathPattern.PatternIndex(["Lib/**", "App/**", "**/*.cs", "Lib/*.cs"]);

        Assert.Equal(["Lib/**", "**/*.cs", "Lib/*.cs"], index.MatchingPatterns("Lib/Calc.cs"));
        // The Lib patterns stay in their literal-first bucket for an App path, while the wildcard-first
        // pattern is tested against it and matches: ** takes App and *.cs takes Report.cs.
        Assert.Equal(["App/**", "**/*.cs"], index.MatchingPatterns("App/Report.cs"));
        Assert.True(index.MatchesAny("Other/Notes.cs"));
        Assert.False(index.MatchesAny("Other/notes.txt"));
        Assert.Equal(4, index.Count);
    }

    [Fact]
    public void Subtree_compression_keeps_only_patterns_not_covered_by_another()
    {
        Assert.Equal(["src/**", "Lib/**"],
            PathPattern.Compress(["src/a/b.cs", "src/**", "src/a/**", "Lib/**", "Lib/Calc.cs", "src/**"]));
        Assert.Equal(["Lib"], PathPattern.Compress(["Lib/**", "Lib"]));
        Assert.Equal(["Lib"], PathPattern.Compress(["Lib", "Lib/**", "Lib/Calc.cs"]));
        Assert.Equal(["**"], PathPattern.Compress(["anything/**", "**", "Lib/*.cs"]));
        Assert.Equal(["Lib/**", "App/**"], PathPattern.Compress(["Lib/**", "App/**"]));
    }

    // ---------- SessionEdits: batch, caps, refresh ----------

    [Fact]
    public void A_batch_registers_every_session_or_none_of_them()
    {
        InTempFiles((sessions, registrations) =>
        {
            var edits = new SessionEdits(Root, sessions, registrations, timeProvider: new ManualTimeProvider(DateTimeOffset.UtcNow));
            var changes = new List<SessionEdits.RegistrationChange>();
            edits.RegistrationChanged = changes.Add;

            edits.BeginRegistrations(
            [
                new SessionEdits.RegistrationSpec("w1", ["Lib/**"]),
                new SessionEdits.RegistrationSpec("w2", ["App/**"]),
            ]);

            Assert.Equal(["w1", "w2"], edits.LiveRegistrations().Select(r => SessionId.DisplayNameOf(r.Session)).Order(StringComparer.Ordinal));
            Assert.Equal(2, changes.Count(c => c.Reason == SessionEdits.ReasonBegan));

            var refused = Assert.Throws<FuseException>(() => edits.BeginRegistrations(
            [
                new SessionEdits.RegistrationSpec("w3", ["src/**"]),
                new SessionEdits.RegistrationSpec("w4", ["Lib/../App"]),
            ]));
            Assert.Equal(ErrorCode.InvalidPath, refused.Code);
            Assert.Null(edits.RegistrationFor("w3"));
            Assert.Equal(2, changes.Count(c => c.Reason == SessionEdits.ReasonBegan));
        });
    }

    [Fact]
    public void A_registration_compresses_patterns_under_one_subtree()
    {
        InTempFiles((sessions, registrations) =>
        {
            var edits = new SessionEdits(Root, sessions, registrations, timeProvider: new ManualTimeProvider(DateTimeOffset.UtcNow));
            edits.BeginRegistration("w1", ["src/**", "src/a/b.cs", "src/a/x.cs", "Lib/**"]);

            Assert.Equal(["src/**", "Lib/**"], edits.LiveRegistrations().Single().Patterns);
        });
    }

    [Fact]
    public void Pattern_bounds_follow_the_256_limit_after_compression()
    {
        InTempFiles((sessions, registrations) =>
        {
            var edits = new SessionEdits(Root, sessions, registrations, timeProvider: new ManualTimeProvider(DateTimeOffset.UtcNow));
            var tooMany = Assert.Throws<FuseException>(() =>
                edits.BeginRegistration("w1", [.. Enumerable.Range(0, 257).Select(i => $"Dir{i}/**")]));
            Assert.Equal(ErrorCode.InvalidPath, tooMany.Code);

            // 300 patterns the subtree already covers compress to the one subtree pattern and hold.
            edits.BeginRegistration("w1", ["src/**", .. Enumerable.Range(0, 299).Select(i => $"src/F{i}.cs")]);
            Assert.Equal(["src/**"], edits.RegistrationFor("w1")!.Patterns);
        });
    }

    [Fact]
    public void The_live_registration_bound_is_512_and_replacement_still_works_at_the_bound()
    {
        var edits = new SessionEdits(Root, null, null, timeProvider: new ManualTimeProvider(DateTimeOffset.UtcNow));
        for (var i = 0; i < SessionEdits.MaxLiveRegistrations; i++)
            edits.BeginRegistration($"w{i}", ["Lib/**"]);
        Assert.Equal(512, SessionEdits.MaxLiveRegistrations);

        var full = Assert.Throws<FuseException>(() => edits.BeginRegistration("one-more", ["Lib/**"]));
        Assert.Equal(ErrorCode.InvalidPath, full.Code);
        edits.BeginRegistration("w0", ["App/**"]);
        Assert.Equal(["App/**"], edits.RegistrationFor("w0")!.Patterns);
    }

    [Fact]
    public void Refresh_restarts_the_hours_and_refuses_an_unknown_name()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 10, 29, 10, 0, 0, TimeSpan.Zero));
        InTempFiles((sessions, registrations) =>
        {
            var edits = new SessionEdits(Root, sessions, registrations, timeProvider: time);
            edits.BeginRegistration("w1", ["Lib/**"]);
            time.Advance(TimeSpan.FromHours(3));

            Assert.True(edits.RefreshRegistration("w1"));
            time.Advance(TimeSpan.FromHours(3));
            Assert.Equal(["registered:w1"], edits.WritersOf([Calc])[Calc]);

            time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
            Assert.False(edits.WritersOf([Calc]).ContainsKey(Calc));
            Assert.False(edits.RefreshRegistration("w1"));
            Assert.False(edits.RefreshRegistration("never-registered"));
        });
    }

    [Fact]
    public void A_tied_process_is_checked_by_pid_and_start_stamp_with_a_one_second_cache()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 10, 29, 10, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var alive = true;
        InTempFiles((sessions, registrations) =>
        {
            var edits = new SessionEdits(
                Root, sessions, registrations,
                timeProvider: time,
                processIsAlive: identity =>
                {
                    calls++;
                    return alive && identity.Pid == 4242 && identity.StartTimeTicks == 111;
                });
            var changes = new List<SessionEdits.RegistrationChange>();
            edits.RegistrationChanged = changes.Add;
            edits.BeginRegistration("w1", ["Lib/**"], pid: 4242, processStartTicks: 111);
            Assert.Contains("pid:4242@111", File.ReadAllText(registrations), StringComparison.Ordinal);

            Assert.Equal(["registered:w1"], edits.WritersOf([Calc])[Calc]);
            var afterFirstRead = calls;
            Assert.True(afterFirstRead >= 1);
            Assert.Equal(["registered:w1"], edits.WritersOf([Calc])[Calc]);
            Assert.Equal(afterFirstRead, calls);

            time.Advance(TimeSpan.FromMilliseconds(1100));
            Assert.Equal(["registered:w1"], edits.WritersOf([Calc])[Calc]);
            Assert.Equal(afterFirstRead + 1, calls);

            alive = false;
            edits.ReapNow();
            Assert.Equal(afterFirstRead + 1, calls);
            time.Advance(TimeSpan.FromMilliseconds(1100));
            edits.ReapNow();

            Assert.False(edits.WritersOf([Calc]).ContainsKey(Calc));
            var ended = Assert.Single(changes, c => c.Reason == SessionEdits.ReasonProcessExited);
            Assert.Equal("w1", ended.Session);
        });
    }

    [Fact]
    public void The_start_stamp_survives_a_restart_and_a_reused_pid_ends_the_registration()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 10, 29, 10, 0, 0, TimeSpan.Zero));
        InTempFiles((sessions, registrations) =>
        {
            new SessionEdits(Root, sessions, registrations, timeProvider: time)
                .BeginRegistration("w1", ["Lib/**"], pid: 4242, processStartTicks: 111);

            var restarted = new SessionEdits(
                Root, sessions, registrations, timeProvider: time,
                processIsAlive: identity => identity.Pid == 4242 && identity.StartTimeTicks == 111);
            Assert.Equal(["registered:w1"], restarted.WritersOf([Calc])[Calc]);

            // The same pid now belongs to a process that started somewhere else: pid reuse ends the registration.
            var reused = new SessionEdits(
                Root, sessions, registrations, timeProvider: time,
                processIsAlive: identity => identity.Pid == 4242 && identity.StartTimeTicks == 222);
            Assert.False(reused.WritersOf([Calc]).ContainsKey(Calc));
        });
    }

    private static void InTempFiles(Action<string, string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-sessions-scale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            test(Path.Combine(directory, "sessions.tsv"), Path.Combine(directory, "registered-sessions.tsv"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---------- SurfaceGuardStore ----------

    [Fact]
    public void Guard_caps_hold_256_guards_and_256_patterns_after_compression()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var store = new SurfaceGuardStore(repo.Root);
        for (var i = 0; i < SurfaceGuardStore.MaxGuards; i++)
            store.Apply(new FreezeGuardRequest($"g{i}", false, ["Lib/**"]));
        Assert.Equal(256, SurfaceGuardStore.MaxGuards);
        Assert.Equal(256, SurfaceGuardStore.MaxPatternsPerGuard);
        Assert.Equal(256, store.GuardCount);

        var full = Assert.Throws<FuseException>(() => store.Apply(new FreezeGuardRequest("one-more", false, ["Lib/**"])));
        Assert.Equal(ErrorCode.InvalidPath, full.Code);
        store.Apply(new FreezeGuardRequest("g0", false, ["App/**"]));
        Assert.Equal(["App/**"], store.ListGuards().Single(g => g.Name == "g0").Patterns);

        var tooMany = Assert.Throws<FuseException>(() =>
            store.Apply(new FreezeGuardRequest("g0", false, [.. Enumerable.Range(0, 257).Select(i => $"Dir{i}/**")])));
        Assert.Equal(ErrorCode.InvalidPath, tooMany.Code);
        Assert.Equal(["App/**"], store.ListGuards().Single(g => g.Name == "g0").Patterns);
    }

    [Fact]
    public void A_guard_compresses_patterns_and_lists_what_it_freezes()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var store = new SurfaceGuardStore(repo.Root);
        store.Apply(new FreezeGuardRequest("contracts", false, ["src/**", "src/Api/**", "src/Api/Endpoints.cs", "Lib/**"]));
        store.Apply(new FreezeGuardRequest("models", false, ["App/**"]));

        var listed = store.ListGuards();
        Assert.Equal(["contracts", "models"], listed.Select(g => g.Name));
        Assert.Equal(["src/**", "Lib/**"], listed[0].Patterns);
        Assert.Equal(["App/**"], listed[1].Patterns);
        Assert.True(store.MatchesAnyGuard("src/Api/Endpoints.cs"));
        Assert.False(store.MatchesAnyGuard("Other/Thing.cs"));
    }

    [Fact]
    public void Violations_deduplicate_by_guard_path_and_declaration_surface_within_one_computation()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var store = new SurfaceGuardStore(repo.Root);
        store.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));
        Dictionary<RepoPath, IReadOnlyList<string>> declarations = new()
        {
            [calc] = ["public static int Add(int a, int b)", "public static int Add(int a, int b)", "public static int Sub(int a, int b)"],
        };

        var events = store.Violations([calc], declarations);

        Assert.Equal(2, events.Count);
        Assert.Equal(["public static int Add(int a, int b)", "public static int Sub(int a, int b)"], events.Select(e => e.Declaration));
    }

    [Fact]
    public void Guard_reads_and_writes_concurrent_with_changes_stay_consistent()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var store = new SurfaceGuardStore(repo.Root);
        store.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));
        Dictionary<RepoPath, IReadOnlyList<string>> declarations = new() { [calc] = ["public static int Add(int a, int b)"] };

        Parallel.Invoke(
            () =>
            {
                for (var i = 0; i < 50; i++)
                    store.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));
            },
            () =>
            {
                for (var i = 0; i < 50; i++)
                {
                    Assert.True(store.HasGuards);
                    Assert.True(store.MatchesAnyGuard("Lib/Calc.cs"));
                    Assert.Single(store.ListGuards());
                    Assert.True(store.Violations([calc], declarations).Count is 0 or 1);
                }
            });

        Assert.Single(store.Violations([calc], declarations));
        Assert.Equal(["Lib/**"], new SurfaceGuardStore(repo.Root).ListGuards().Single().Patterns);
    }

    // ---------- WatchHub ----------

    [Fact]
    public async Task Published_events_carry_monotonic_sequence_numbers()
    {
        var hub = new WatchHub();
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "before" });
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "second" });

        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        subscription.CancelAfter(TimeSpan.FromSeconds(5));
        await using var reader = hub.SubscribeAsync(session: null, all: true, subscription.Token).GetAsyncEnumerator(subscription.Token);
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "third" });

        var third = await ReadNextAsync(reader);
        Assert.Equal("third", third.Message);
        Assert.Equal(3, third.Seq);
    }

    [Fact]
    public async Task A_resuming_subscription_reads_its_heartbeat_then_what_it_missed()
    {
        var hub = new WatchHub();
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "m1" });
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "m2" });

        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        subscription.CancelAfter(TimeSpan.FromSeconds(5));
        await using var reader = hub.SubscribeAsync(new WatchScope.AllSessions(), resumeAfter: 1, worktreeRootFilter: null, subscription.Token)
            .GetAsyncEnumerator(subscription.Token);

        var heartbeat = await ReadNextAsync(reader);
        var missed = await ReadNextAsync(reader);
        Assert.IsType<WatchEvent.Heartbeat>(heartbeat);
        Assert.Equal(1, heartbeat.Seq);
        Assert.Equal("m2", missed.Message);
        Assert.Equal(2, missed.Seq);

        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "m3" });
        var live = await ReadNextAsync(reader);
        Assert.Equal("m3", live.Message);
        Assert.Equal(3, live.Seq);
    }

    [Fact]
    public async Task Resume_reports_a_gap_for_events_that_left_the_replay()
    {
        var hub = new WatchHub(keptEvents: 512, maxSubscribers: 256, maxAggregateBytes: long.MaxValue, replayEvents: 3);
        for (var i = 1; i <= 6; i++)
            hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = $"m{i}" });

        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        subscription.CancelAfter(TimeSpan.FromSeconds(5));
        await using var reader = hub.SubscribeAsync(new WatchScope.AllSessions(), resumeAfter: 1, worktreeRootFilter: null, subscription.Token)
            .GetAsyncEnumerator(subscription.Token);

        Assert.IsType<WatchEvent.Heartbeat>(await ReadNextAsync(reader));
        var gap = Assert.IsType<WatchEvent.Gap>(await ReadNextAsync(reader));
        Assert.Equal(2, gap.DroppedCount);
        Assert.Equal("m4", (await ReadNextAsync(reader)).Message);
        Assert.Equal("m5", (await ReadNextAsync(reader)).Message);
        Assert.Equal("m6", (await ReadNextAsync(reader)).Message);
    }

    [Fact]
    public async Task A_slow_reader_gets_a_gap_then_the_512_events_kept_for_it()
    {
        var hub = new WatchHub();
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var reader = hub.SubscribeAsync(session: null, all: true, subscription.Token).GetAsyncEnumerator(subscription.Token);
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "m0" });
        var first = await ReadNextAsync(reader);
        Assert.Equal("m0", first.Message);

        for (var i = 1; i <= WatchHub.KeptEvents + 5; i++)
            hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = $"m{i}" });

        subscription.CancelAfter(TimeSpan.FromSeconds(5));
        var rest = await ReadUntilCancelledAsync(reader);

        var gap = Assert.IsType<WatchEvent.Gap>(rest[0]);
        Assert.Equal(5, gap.DroppedCount);
        var events = rest.Skip(1).ToList();
        Assert.Equal(WatchHub.KeptEvents, events.Count);
        Assert.Equal(512, WatchHub.KeptEvents);
        Assert.Equal("m6", events[0].Message);
        Assert.Equal($"m{WatchHub.KeptEvents + 5}", events[^1].Message);
        Assert.All(events.Zip(events.Skip(1)), pair => Assert.True(pair.Second.Seq > pair.First.Seq));
    }

    [Fact]
    public async Task The_subscriber_cap_refuses_one_subscription_past_it()
    {
        var hub = new WatchHub(keptEvents: 4, maxSubscribers: 2, maxAggregateBytes: long.MaxValue, replayEvents: 16);
        using var first = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var second = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Assert.NotNull(hub.SubscribeAsync(new WatchScope.AllSessions(), first.Token));
        Assert.NotNull(hub.SubscribeAsync(new WatchScope.AllSessions(), second.Token));
        Assert.Equal(2, hub.SubscriberCount);

        var refused = Assert.Throws<FuseException>(() => hub.SubscribeAsync(new WatchScope.AllSessions(), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.Busy, refused.Code);

        first.Cancel();
        second.Cancel();
        var deadline = Environment.TickCount64 + 5000;
        while (hub.SubscriberCount > 0 && Environment.TickCount64 < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(0, hub.SubscriberCount);
    }

    [Fact]
    public async Task A_worktree_filter_reads_only_that_worktrees_events_and_events_without_one()
    {
        var hub = new WatchHub();
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        subscription.CancelAfter(TimeSpan.FromSeconds(5));
        await using var reader = hub.SubscribeAsync(new WatchScope.AllSessions(), resumeAfter: 0, worktreeRootFilter: "/repo/a", subscription.Token)
            .GetAsyncEnumerator(subscription.Token);

        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", WorktreeRoot = "/repo/a", Message = "in-a" });
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", WorktreeRoot = "/repo/b", Message = "in-b" });
        hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = "noroot" });

        Assert.IsType<WatchEvent.Heartbeat>(await ReadNextAsync(reader));
        Assert.Equal("in-a", (await ReadNextAsync(reader)).Message);
        Assert.Equal("noroot", (await ReadNextAsync(reader)).Message);
    }

    [Fact]
    public async Task The_aggregate_byte_cap_sheds_oldest_events_from_full_buffers()
    {
        var hub = new WatchHub(keptEvents: 512, maxSubscribers: 4, maxAggregateBytes: 10_000, replayEvents: 16);
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var reader = hub.SubscribeAsync(session: null, all: true, subscription.Token).GetAsyncEnumerator(subscription.Token);

        for (var i = 0; i < 4; i++)
            hub.Publish(new WatchEvent.CheckUpdated { Session = "a", Message = $"m{i}-" + new string('x', 4000) });

        subscription.CancelAfter(TimeSpan.FromSeconds(5));
        var read = await ReadUntilCancelledAsync(reader);

        var only = Assert.Single(read);
        Assert.StartsWith("m3-", only.Message, StringComparison.Ordinal);
    }

    private static async Task<WatchEvent> ReadNextAsync(IAsyncEnumerator<WatchEvent> reader)
    {
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        return reader.Current;
    }

    private static async Task<List<WatchEvent>> ReadUntilCancelledAsync(IAsyncEnumerator<WatchEvent> reader)
    {
        var read = new List<WatchEvent>();
        try
        {
            while (await reader.MoveNextAsync())
                read.Add(reader.Current);
        }
        catch (OperationCanceledException)
        {
            // The token ended the trailing read; the events read so far are the answer.
        }

        return read;
    }

    // ---------- SessionRoute ----------

    [Fact]
    public async Task Session_requests_publish_began_and_ended_and_list_guards_through_the_route()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var edits = new SessionEdits(
            repo.Root, null,
            Path.Combine(repo.Root.StateDirectory, "registered-sessions.tsv"),
            timeProvider: new ManualTimeProvider(DateTimeOffset.UtcNow));
        var guards = new SurfaceGuardStore(repo.Root);
        var hub = new WatchHub();
        var route = new SessionRoute(edits, guards, hub, repo.Root, new EngineLog(repo.Root.StateDirectory));
        var token = TestContext.Current.CancellationToken;
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(token);
        subscription.CancelAfter(TimeSpan.FromSeconds(10));
        await using var reader = hub.SubscribeAsync(session: null, all: true, subscription.Token).GetAsyncEnumerator(subscription.Token);

        var self = ProcessIdentity.Current();
        Assert.IsType<EngineResponse.Acknowledged>(await route.SessionAsync(
            new EngineRequest.BeginSessions([new SessionRegistrationSpec("w1", ["Lib/**"], Pid: self.Pid, ProcessStartTicks: self.StartTimeTicks)]), token));
        var began = Assert.IsType<WatchEvent.SessionBegan>(await ReadNextAsync(reader));
        Assert.Equal("w1", began.Session);
        Assert.Equal(["Lib/**"], began.Patterns);
        Assert.Equal(self.Pid, began.Pid);

        Assert.IsType<EngineResponse.Acknowledged>(await route.SessionAsync(new EngineRequest.RefreshSession("w1"), token));
        Assert.IsType<WatchEvent.SessionBegan>(await ReadNextAsync(reader));

        Assert.IsType<EngineResponse.Acknowledged>(await route.SessionAsync(new EngineRequest.EndSession("w1"), token));
        var ended = Assert.IsType<WatchEvent.SessionEnded>(await ReadNextAsync(reader));
        Assert.Equal("w1", ended.Session);
        Assert.Equal(SessionEdits.ReasonEnded, ended.Reason);

        Assert.IsType<EngineResponse.Unanswered>(await route.SessionAsync(new EngineRequest.RefreshSession("w1"), token));
        Assert.IsType<EngineResponse.Acknowledged>(await route.SessionAsync(
            new EngineRequest.SessionGuard(new FreezeGuardRequest("contracts", false, ["Lib/**"])), token));
        var listed = Assert.IsType<EngineResponse.GuardsListed>(await route.SessionAsync(new EngineRequest.ListGuards(), token));
        Assert.Equal("contracts", Assert.Single(listed.Guards).Name);
        Assert.Equal(["Lib/**"], Assert.Single(listed.Guards).Patterns);
    }

    // ---------- AnswerStore ----------

    [Fact]
    public void The_kept_answer_limit_scales_from_the_ceiling_and_evicts_least_recently_used()
    {
        Assert.Equal(64, AnswerStore.KeptLimitForCeilingBytes(2 * Gb));
        Assert.Equal(256, AnswerStore.KeptLimitForCeilingBytes(8 * Gb));
        Assert.Equal(512, AnswerStore.KeptLimitForCeilingBytes(32 * Gb));

        var state = NewTempDirectory();
        try
        {
            var store = new AnswerStore(state, ceilingBytes: 2 * Gb);
            Assert.Equal(64, store.KeptLimit);
            for (var i = 0; i < 64; i++)
                store.Keep($"k{i}", null, 1, "tree", EmptyReport());
            Assert.True(store.TryGet("k0", out _));
            store.Keep("k64", null, 1, "tree", EmptyReport());

            Assert.False(store.TryGet("k1", out _));
            Assert.True(store.TryGet("k0", out _));
            Assert.True(store.TryGet("k64", out _));
        }
        finally
        {
            DeleteDirectory(state);
        }
    }

    [Fact]
    public void Session_answers_evict_least_recently_used_first()
    {
        var state = NewTempDirectory();
        try
        {
            var store = new AnswerStore(state, ceilingBytes: 2 * Gb);
            for (var i = 0; i < 64; i++)
                store.Keep($"key{i}", $"s{i}", 1, "tree", EmptyReport());
            Assert.True(store.TryGetSession("s0", out _));
            store.Keep("key64", "s64", 1, "tree", EmptyReport());

            Assert.False(store.TryGetSession("s1", out _));
            Assert.True(store.TryGetSession("s0", out _));
            Assert.True(store.TryGetSession("s64", out _));
        }
        finally
        {
            DeleteDirectory(state);
        }
    }

    // ---------- BackgroundCheck ----------

    [Fact]
    public async Task A_run_resumes_after_the_session_it_finished_on()
    {
        Assert.Equal(512, BackgroundCheck.MaxCheckedSessions);
        var state = NewTempDirectory();
        try
        {
            var store = new AnswerStore(state);
            var generation = 1;
            var failB = true;
            var runs = new List<string>();
            var background = new BackgroundCheck(
                () => [Named("a", generation), Named("b", generation), Named("c", generation)],
                _ => null,
                store,
                (session, _) =>
                {
                    lock (runs)
                        runs.Add(session.Session);
                    if (failB && session.Session == "b")
                    {
                        failB = false;
                        throw new InvalidOperationException("stop this run");
                    }

                    return Task.CompletedTask;
                },
                _ => { },
                TimeSpan.Zero);
            using (background)
            {
                background.Schedule(1, TestContext.Current.CancellationToken);
                await background.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
                generation = 2;
                background.Schedule(2, TestContext.Current.CancellationToken);
                await background.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }

            Assert.Equal(["a", "b", "b", "c", "a"], runs);
        }
        finally
        {
            DeleteDirectory(state);
        }
    }

    [Fact]
    public async Task Checked_sessions_evict_least_recently_used_past_512()
    {
        var state = NewTempDirectory();
        try
        {
            var store = new AnswerStore(state);
            var current = Enumerable.Range(0, 513).Select(i => Named($"s{i}", 1)).ToList();
            var runs = new List<string>();
            var background = new BackgroundCheck(
                () => current,
                _ => null,
                store,
                (session, _) =>
                {
                    lock (runs)
                        runs.Add(session.Session);
                    return Task.CompletedTask;
                },
                _ => { },
                TimeSpan.Zero);
            using (background)
            {
                background.Schedule(1, TestContext.Current.CancellationToken);
                await background.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
                Assert.Equal(512, background.CheckedCount);

                lock (runs)
                    runs.Clear();
                current = [Named("s0", 1), Named("s1", 1)];
                background.Schedule(1, TestContext.Current.CancellationToken);
                await background.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }

            Assert.Equal(["s0"], runs);
        }
        finally
        {
            DeleteDirectory(state);
        }
    }

    // ---------- SpeculativeTestWarmer ----------

    [Fact]
    public async Task Warmed_fingerprints_are_bounded_to_1024_oldest_first()
    {
        Assert.Equal(1024, SpeculativeTestWarmer.MaxWarmedFingerprints);
        var scheduler = new Scheduler(readerCount: 2);
        var budget = new MemoryBudget(ceilingBytes: 1L << 60, workingSet: () => 0, memoryLoad: () => 0, totalAvailable: () => 1L << 60);
        var warmer = new SpeculativeTestWarmer(
            scheduler,
            budget,
            (_, _) => Task.FromResult(new TestPlanResult([], 0, 0, "")),
            (_, _) => Task.FromResult<TestRunSummary?>(null),
            _ => { },
            _ => false,
            () => [Calc],
            _ => { },
            snapshot: () => new OsMemorySnapshot(32 * Gb, 64 * Gb, 32 * Gb),
            pressure: () => OsMemoryPressure.None);
        try
        {
            for (var i = 0; i <= SpeculativeTestWarmer.MaxWarmedFingerprints; i++)
            {
                Assert.True(warmer.TrySchedule(new BackgroundCheck.SessionFiles($"w{i}", 1, [Calc]), 0, TestContext.Current.CancellationToken));
                await warmer.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }

            Assert.Equal(SpeculativeTestWarmer.MaxWarmedFingerprints, warmer.WarmedCount);
            Assert.False(warmer.TrySchedule(new BackgroundCheck.SessionFiles($"w{SpeculativeTestWarmer.MaxWarmedFingerprints}", 1, [Calc]), 0, TestContext.Current.CancellationToken));

            // The first fingerprint was evicted oldest-first, so the same clean check may warm again.
            Assert.True(warmer.TrySchedule(new BackgroundCheck.SessionFiles("w0", 1, [Calc]), 0, TestContext.Current.CancellationToken));
            await warmer.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(SpeculativeTestWarmer.MaxWarmedFingerprints, warmer.WarmedCount);
        }
        finally
        {
            warmer.Dispose();
            scheduler.Dispose();
        }
    }

    // ---------- SessionViews + BaselineStore ----------

    [Fact]
    public void Session_views_scale_by_the_128_mb_formula_and_evict_least_recently_used()
    {
        Assert.Equal(16, PlanLimits.MinSessionViews);
        Assert.Equal(256, PlanLimits.MaxSessionViews);
        Assert.Equal(16, SessionViews.MinMaxKept);
        Assert.Equal(256, SessionViews.MaxMaxKept);
        Assert.Equal(16, SessionViews.MaxKeptForCeilingBytes(0));
        Assert.Equal(16, SessionViews.MaxKeptForCeilingBytes(1 * Gb));
        Assert.Equal(64, SessionViews.MaxKeptForCeilingBytes(8 * Gb));
        Assert.Equal(128, SessionViews.MaxKeptForCeilingBytes(16 * Gb));
        Assert.Equal(256, SessionViews.MaxKeptForCeilingBytes(64 * Gb));
        Assert.Equal(64, new SessionViews(8 * Gb).KeptLimit);

        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;

        Solution Next()
        {
            var info = ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Default, "P", "P", LanguageNames.CSharp);
            solution = solution.AddProject(info);
            return solution;
        }

        var store = new SessionViews(1 * Gb);
        Assert.Equal(16, store.KeptLimit);
        var source = Next();
        for (var i = 0; i < store.KeptLimit + 1; i++)
            store.Add(source, $"set-{i}", [], Next());

        Assert.Equal(store.KeptLimit, store.Count);
        Assert.False(store.TryTake(source, "set-0", out _));
        Assert.True(store.TryTake(source, $"set-{store.KeptLimit}", out _));
    }

    [Fact]
    public void Baseline_prune_keeps_the_16_most_recently_written_keys()
    {
        Assert.Equal(16, PlanLimits.MaxBaselineStoreKeys);
        var state = NewTempDirectory();
        try
        {
            var baseline = Path.Combine(state, "baseline");
            var first = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 20; i++)
            {
                var directory = Path.Combine(baseline, $"key{i:D2}");
                Directory.CreateDirectory(directory);
                var file = Path.Combine(directory, "f.json");
                File.WriteAllText(file, "{}");
                File.SetLastWriteTimeUtc(file, first.AddMinutes(i));
                Directory.SetLastWriteTimeUtc(directory, first.AddMinutes(i));
            }

            BaselineStore.Prune(state);

            var remaining = Directory.EnumerateDirectories(baseline).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(16, remaining.Length);
            Assert.Equal("key04", remaining[0]);
            Assert.Equal("key19", remaining[^1]);
        }
        finally
        {
            DeleteDirectory(state);
        }
    }

    // ---------- SessionRegistrationReader ----------

    [Fact]
    public void The_registration_reader_checks_pid_and_start_stamp()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var path = SessionRegistrationReader.FilePath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var expires = DateTimeOffset.UtcNow.AddHours(1).UtcTicks;
        var current = ProcessIdentity.Current();
        Assert.NotNull(current.StartTimeTicks);
        File.WriteAllLines(path,
        [
            $"{expires}\tw1\tLib/**\t{current.FormatToken()}",
            $"{expires}\treused\tLib/**\tpid:{current.Pid}@{current.StartTimeTicks!.Value + 10_000_000_000L}",
            $"{expires}\tw2\tLib/**\tpid:{current.Pid}",
            $"{expires}\tgone\tLib/**\tpid:{int.MaxValue}",
            $"{expires}\tbadtoken\tLib/**\tpid:notanumber",
        ]);

        var live = SessionRegistrationReader.ReadLive(repo.Root, DateTimeOffset.UtcNow);

        Assert.Equal(["w1", "w2"], live.Select(s => s.Name));
        Assert.Equal(current.Pid, live[0].Pid);
    }

    private static BackgroundCheck.SessionFiles Named(string session, long generation) =>
        new(session, generation, [Root.PathOf("src/Fuse/Program.cs")]);

    private static CheckReport EmptyReport() => new([], 1, [], [], 0, false, 0, 0, 0);

    private static string NewTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-sessions-scale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A state directory a test could not delete is in the temp directory, which the system cleans.
        }
    }

    private static Dictionary<string, string> StandardFiles() => new()
    {
        ["Lib/Calc.cs"] = "namespace Lib { public static class Calc { public static int Add(int a, int b) => a + b; } }",
        ["App/Report.cs"] = "namespace App { public class Report { } }",
    };
}
