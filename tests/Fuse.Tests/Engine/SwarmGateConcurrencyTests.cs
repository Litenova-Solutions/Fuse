using System.Collections.Immutable;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Fuse.Check.Analyzers;
using Fuse.Check.Diagnostics;
using Fuse.Check.Enrichment;
using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Check.Sessions;
using Fuse.Operations.Check;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Transport;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
namespace Fuse.Tests.Engine;

/// <summary>
///     Same-project swarm checks under concurrency: checks that run at the same time answer as each would alone
///     while their baseline pins overlap, a baseline pin is released only with the last check holding it, a
///     registered session's kept answer survives an edit in an unrelated sibling project, the kept store is
///     least-recently-used and trusts a file stamp only once it has settled, a stopped top-level session stays
///     another session while a stopped subagent counts as its parent, the declaration filter declines an
///     out-of-range column and an unattributed site edit, causes group a parent with its subagents, analyzer
///     runs in one view never stop another view's runs, one selector serves the span and file checks, and a
///     gate answer carries its phase times.
/// </summary>
public class SwarmGateConcurrencyTests
{
    private const string AddMissing = "'Calc' does not contain a definition for 'Add'";
    private const string GreetMissing = "'IGreeter' does not contain a definition for 'Greet'";

    [Fact]
    public async Task Concurrent_declaration_checks_each_reach_the_dependents()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "public int Add(", "public int Plus(");

        var reports = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => engine.CheckAsync("Lib/Calc.cs")));

        Assert.All(reports, report =>
        {
            Assert.Equal(
                ["App/Program.cs", "Lib.Tests/CalcTests.cs"],
                report.Errors.Select(e => e.Error.Path).Order(StringComparer.Ordinal));
            Assert.Contains(report.Errors, e => e.Error.Message.Contains(AddMissing, StringComparison.Ordinal));
        });
    }

    [Fact]
    public void A_baseline_pin_is_released_only_with_its_last_holder()
    {
        var cache = new DiagnosticCache(() => 0, new CompilationAnalyses());
        var path = FixtureRepo.CheckoutRoot.PathOf("Lib/Calc.cs");
        cache.PinBaseline(3);
        cache.PinBaseline(3);
        cache.PinBaseline(4);
        cache.StoreBaselineFile(3, path, [], compilationWide: true);
        cache.StoreBaselineFile(4, path, [], compilationWide: true);

        cache.ReleaseBaselinePin(3);

        Assert.Equal(1, cache.BaselinePinCount(3));
        Assert.True(cache.TryGetBaselineFile(3, path, compilationWide: true, out _));

        cache.ReleaseBaselinePin(3);

        Assert.Equal(0, cache.BaselinePinCount(3));
        Assert.False(cache.TryGetBaselineFile(3, path, compilationWide: true, out _));
        Assert.True(cache.TryGetBaselineFile(4, path, compilationWide: true, out _));

        cache.ReleaseBaselinePin(4);
        Assert.False(cache.HasBaselinePins);
    }

    [Fact]
    public void A_kept_answer_taken_counts_as_used()
    {
        var kept = new KeptCheck();
        var empty = new CheckResult([], 0, [], [], 0, false, 0, 0, 0);
        for (var i = 0; i < KeptCheck.MaxEntries; i++)
            kept.Keep($"kept-{i}", empty);

        Assert.True(kept.TryGet("kept-0", out _));
        kept.Keep("kept-new", empty);

        // kept-1 was unused the longest once kept-0 was taken again; kept-0 survives past the cap.
        Assert.True(kept.TryGet("kept-0", out _));
        Assert.False(kept.TryGet("kept-1", out _));
    }

    [Fact]
    public void A_file_stamp_is_trusted_only_once_settled()
    {
        Assert.False(KeptCheck.IsSettled(0, KeptCheck.SettledMilliseconds * TimeSpan.TicksPerMillisecond - 1));
        Assert.True(KeptCheck.IsSettled(0, KeptCheck.SettledMilliseconds * TimeSpan.TicksPerMillisecond));
    }

    [Fact]
    public void An_unsettled_file_is_rehashed_and_a_settled_one_is_not()
    {
        InTempDirectory(directory =>
        {
            var file = Path.Combine(directory, "Calc.cs");
            File.WriteAllText(file, "class Calc { int A = 1; }\n");

            // Unsettled: a same-length rewrite under the same stamp changes the key, because the hash is read
            // from the bytes instead of trusted from the stamp.
            var stamp = File.GetLastWriteTimeUtc(file);
            var before = KeptCheck.KeyFor("all", 0, null, true, "head", 1, 1, "records", [("Calc.cs", file)]);
            File.WriteAllText(file, "class Calc { int A = 2; }\n");
            File.SetLastWriteTimeUtc(file, stamp);
            var afterUnsettled = KeptCheck.KeyFor("all", 0, null, true, "head", 1, 1, "records", [("Calc.cs", file)]);
            Assert.NotEqual(before, afterUnsettled);

            // Settled: the stamp is trusted, so a rewrite under the same settled stamp is the same key.
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(-10));
            var settledStamp = File.GetLastWriteTimeUtc(file);
            var settled = KeptCheck.KeyFor("all", 0, null, true, "head", 1, 1, "records", [("Calc.cs", file)]);
            File.WriteAllText(file, "class Calc { int A = 3; }\n");
            File.SetLastWriteTimeUtc(file, settledStamp);
            var afterSettled = KeptCheck.KeyFor("all", 0, null, true, "head", 1, 1, "records", [("Calc.cs", file)]);
            Assert.Equal(settled, afterSettled);
        });
    }

    [Fact]
    public async Task A_registered_sessions_kept_answer_survives_an_unrelated_sibling_edit()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Sessions.BeginRegistration("w1", ["App/**"]);
        engine.Repo.Replace("App/Report.cs", "Lib.Formatter.Format(value)", "missingVar.ToString()");
        await engine.SyncAsync("App/Report.cs");

        var first = await engine.CheckAllAsSessionAsync("w1");
        Assert.Contains(first.Errors, e => e.Error.Path == "App/Report.cs");
        var bindings = BindingCount(engine);
        Assert.Equal(1, bindings);

        // An edit in Lib.Tests is outside the closure of App (App, Lib and App.Tests): the kept key is unchanged.
        engine.Repo.Replace("Lib.Tests/CalcTests.cs", "NewCalc().Add(1, 2)", "NewCalc().Add(1, missingTest)");
        var second = await engine.CheckAllAsSessionAsync("w1");

        Assert.Equal(bindings, BindingCount(engine));
        Assert.Contains(second.Errors, e => e.Error.Path == "App/Report.cs");
        Assert.DoesNotContain(second.Errors, e => e.Error.Path == "Lib.Tests/CalcTests.cs");

        // An edit inside the closure keys a new answer.
        engine.Repo.Replace("App/Report.cs", "missingVar.ToString(", "otherMissing.ToString(");
        var third = await engine.CheckAllAsSessionAsync("w1");

        Assert.Equal(bindings + 1, BindingCount(engine));
        Assert.Contains(third.Errors, e => e.Error.Message.Contains("otherMissing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stopped_top_level_session_stays_another_and_a_stopped_subagent_counts_as_its_parent()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "public int Add(", "public int Plus(");
        engine.Repo.Replace("Lib/Greeting.cs", "string Greet(string name);", "string Hail(string name);");
        await engine.SyncAsync("Lib/Calc.cs", "Lib/Greeting.cs");
        engine.Sessions.Record("A", [engine.Repo.PathOf("Lib/Calc.cs")]);
        engine.Sessions.MarkStopped("A");
        engine.Sessions.Record("P/worker", [engine.Repo.PathOf("Lib/Greeting.cs")]);
        engine.Sessions.MarkStopped("P/worker");

        // D15: stopping a top-level session settles nothing. A's edits are hidden from P, while the stopped
        // subagent's edits are P's own and told to P.
        var parent = await engine.CheckAllAsSessionAsync("P");

        Assert.DoesNotContain(parent.Errors, e => e.Error.Message.Contains(AddMissing, StringComparison.Ordinal));
        Assert.Contains(
            ["App/Program.cs", "Lib.Tests/GreeterTests.cs"],
            Paths(parent, GreetMissing));
        Assert.True(parent.LeftToOtherSessions > 0);
    }

    [Fact]
    public async Task The_declaration_filter_declines_an_out_of_range_column()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "public int Add(", "private int Add(");
        var result = await engine.CheckAsync("Lib/Calc.cs");
        engine.Sessions.Record("B", [engine.Repo.PathOf("Lib/Calc.cs")]);
        var error = Assert.Single(result.Errors, e => e.Error.Path == "App/Program.cs").Error;
        var generation = engine.Workspace.PinGeneration();
        var filter = new DeclarationFilter(engine.Workspace, engine.Sessions);
        var token = TestContext.Current.CancellationToken;
        var writers = engine.Sessions.WritersOf(generation.Changed);

        Assert.Equal(DeclarationFilter.Decision.Told, await filter.DecideAsync(error, "B", generation, writers, token));
        Assert.Equal(
            DeclarationFilter.Decision.Declined,
            await filter.DecideAsync(error with { Column = error.Column + 1000 }, "B", generation, writers, token));
    }

    [Fact]
    public async Task The_declaration_filter_declines_an_unattributed_site_edit()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "public int Add(", "private int Add(");
        engine.Repo.Replace("App/Program.cs", "calc.Add(1, 2));", "calc.Add(1, 2));\nSystem.Console.WriteLine(missingName);");
        var result = await engine.CheckAsync("Lib/Calc.cs", "App/Program.cs");
        engine.Sessions.Record("B", [engine.Repo.PathOf("Lib/Calc.cs")]);

        var error = Assert.Single(result.Errors, e => e.Error is { Path: "App/Program.cs", Id: "CS0122" }).Error;
        var generation = engine.Workspace.PinGeneration();
        var filter = new DeclarationFilter(engine.Workspace, engine.Sessions);

        // The declaring file traces to B, but the site file changed under no credited session, so the view decides.
        Assert.Equal(
            DeclarationFilter.Decision.Declined,
            await filter.DecideAsync(error, "B", generation, engine.Sessions.WritersOf(generation.Changed), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_cause_written_by_a_parent_and_its_subagent_names_the_parent()
    {
        var root = FixtureRepo.CheckoutRoot;
        var cause = new Cause.Removed("public int Add(int a, int b)");
        var error = new CompilerError("App/Program.cs", 4, 40, "CS1061", "'Calc' does not contain a definition for 'Add'");
        var reach = new Reach.Precise(
            new Dictionary<RepoPath, Cause> { [root.PathOf(error.Path)] = cause },
            CauseFiles: new Dictionary<Cause, RepoPath> { [cause] = root.PathOf("Lib/Calc.cs") });
        Dictionary<RepoPath, IReadOnlySet<string>> Writers(params string[] sessions) =>
            new() { [root.PathOf("Lib/Calc.cs")] = new HashSet<string>(sessions, StringComparer.Ordinal) };

        Assert.Equal("worker-a", Assert.Single(CauseLines.Attach([error], reach, root, [], Writers("worker-a", "worker-a/agent-1"))).CausedBy);
        Assert.Equal("worker-a", Assert.Single(CauseLines.Attach([error], reach, root, [], Writers("worker-a/agent-1"))).CausedBy);
        Assert.Null(Assert.Single(CauseLines.Attach([error], reach, root, [], Writers("worker-a", "worker-b/agent-1"))).CausedBy);
    }

    [Fact]
    public async Task A_run_in_one_view_never_stops_another_views_run()
    {
        var analyses = new CompilationAnalyses();
        var project = ProjectId.CreateNewId();
        var viewA = new object();
        var viewB = new object();
        var stoppedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Wrapper();
        var second = Wrapper();

        var running = analyses.RunAsync(
            project,
            baseline: false,
            viewA,
            first,
            everyAnalyzer: false,
            async stop =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    stoppedA.TrySetResult();
                }

                return ImmutableArray<Diagnostic>.Empty;
            },
            CancellationToken.None);
        await Task.Yield();

        // A newer compilation in another view leaves the first view's run going.
        await analyses.RunAsync(project, baseline: false, viewB, second, everyAnalyzer: false, _ => Task.FromResult(ImmutableArray<Diagnostic>.Empty), CancellationToken.None);
        Assert.False(stoppedA.Task.IsCompleted);

        // A newer compilation in the same view stops it.
        var third = Wrapper();
        await analyses.RunAsync(project, baseline: false, viewA, third, everyAnalyzer: false, _ => Task.FromResult(ImmutableArray<Diagnostic>.Empty), CancellationToken.None);
        await WaitFor.WaitForAsync(() => stoppedA.Task.IsCompleted, TestContext.Current.CancellationToken);
        await running;

        CompilationWithAnalyzers Wrapper()
        {
            var compilation = CSharpCompilation.Create(
                "SwarmView" + Guid.NewGuid().ToString("N"),
                [],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
            return compilation.WithAnalyzers([]);
        }
    }

    [Fact]
    public void The_span_and_file_checks_share_one_selector_when_given_one()
    {
        var root = FixtureRepo.CheckoutRoot;
        var selector = new AnalyzerSelector(() => 0, _ => { });
        var collector = new DiagnosticCollector(root, () => 0, _ => { }, selector);
        var span = new SpanChecker(root, selector);

        Assert.Same(selector, collector.Analyzers);
        Assert.Same(selector, span.Analyzers);
    }

    [Fact]
    public async Task Gate_json_carries_phase_times_and_brief_text_names_them()
    {
        var line = ProtocolJson.Serialize(new EngineResponse.CheckAnswered(new CheckReport([], 0, [], [], 0, false, 0, 0, 0)));
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        using var engine = new FakeEngine(repo.Root, line);

        var json = await GateOperation.RunAsync(repo.Root, repo.Path, ["--json"], null, TestContext.Current.CancellationToken);
        using var parsed = JsonDocument.Parse(json.Text);
        Assert.True(parsed.RootElement.GetProperty("queueMs").GetInt64() >= 0);
        Assert.True(parsed.RootElement.GetProperty("syncMs").GetInt64() >= 0);
        Assert.True(parsed.RootElement.GetProperty("bindMs").GetInt64() >= 0);
        Assert.True(parsed.RootElement.GetProperty("analyzerMs").GetInt64() >= 0);

        var brief = await GateOperation.RunAsync(repo.Root, repo.Path, ["--brief"], null, TestContext.Current.CancellationToken);
        Assert.Contains("gate phases: queue", brief.Text, StringComparison.Ordinal);
        Assert.Contains("sync", brief.Text, StringComparison.Ordinal);
        Assert.Contains("analyzers", brief.Text, StringComparison.Ordinal);
    }

    /// <summary>How many checks bound anything in <paramref name="engine"/>'s log.</summary>
    private static int BindingCount(InProcessEngine engine) =>
        engine.Log.Count(l => l.Contains("check: binding ", StringComparison.Ordinal));

    /// <summary>The files, in order, of the reported errors whose message holds <paramref name="message"/>.</summary>
    private static string[] Paths(CheckResult result, string message) =>
        [.. result.Errors.Where(e => e.Error.Message.Contains(message, StringComparison.Ordinal)).Select(e => e.Error.Path).Order(StringComparer.Ordinal)];

    private static void InTempDirectory(Action<string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-swarm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            test(directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A pipe server under the root's engine pipe name that reads each request and writes <c>line</c> back.</summary>
    private sealed class FakeEngine : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;

        public FakeEngine(RepoRoot root, string line)
        {
            var first = NewServer(root);
            _serving = ServeAsync(root, first, line, _stop.Token);
        }

        private static NamedPipeServerStream NewServer(RepoRoot root) =>
            new(root.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        private static async Task ServeAsync(RepoRoot root, NamedPipeServerStream pipe, string line, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stop);
                    var next = NewServer(root);
                    await PipeFraming.ReadLineAsync(pipe, stop);
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), stop);
                    await pipe.FlushAsync(stop);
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
