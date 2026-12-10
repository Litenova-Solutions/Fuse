using Fuse.Engine.Build;
using Fuse.Protocol.Swarm;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     Concurrent <c>VerifyBuild</c> fallbacks coalesce into one traversal build: requests inside the window share
///     one invocation of at most 32 projects, and its diagnostics come back filtered to each caller's project
///     closure, shared upstream errors included.
/// </summary>
public class CoalescedBuildCoordinatorTests
{
    [Fact]
    public async Task Requests_inside_the_window_share_one_build_of_their_distinct_projects()
    {
        using var repo = CreateRepo();
        var calls = new List<IReadOnlyList<string>>();
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(300),
            runBuild: (projects, _) =>
            {
                lock (calls)
                    calls.Add(projects);
                return Task.FromResult(Outcome(0, "", ""));
            });

        var first = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);
        var second = coordinator.VerifyAsync(Request(repo, "src/Other/Other.csproj"), TestContext.Current.CancellationToken);
        var again = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);

        var reports = await Task.WhenAll(first, second, again).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Single(calls);
        Assert.Equal(
            [repo.Full("src/App/App.csproj").Replace('\\', '/'), repo.Full("src/Other/Other.csproj").Replace('\\', '/')],
            calls[0].OrderBy(project => project, StringComparer.Ordinal));
        Assert.All(reports, report =>
        {
            Assert.True(report.Eligible);
            Assert.Equal("coalesced-msbuild", report.Mode);
            Assert.True(report.Succeeded);
            Assert.Empty(report.Errors);
            Assert.Equal(12, report.TreeHash?.Length);
        });
    }

    [Fact]
    public async Task Diagnostics_are_demultiplexed_to_the_requested_closure_plus_shared_errors()
    {
        using var repo = CreateRepo();
        var output = string.Join('\n',
            ErrorLine(repo, "src/Lib/Class1.cs", "CS1061", "lib error"),
            ErrorLine(repo, "src/App/Program.cs", "CS0103", "app error"),
            ErrorLine(repo, "src/Other/Other.cs", "CS0117", "other error"),
            "CSC : error CS5001: no entry point");
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(50),
            runBuild: (_, _) => Task.FromResult(Outcome(1, output, "")));

        var app = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);
        var other = coordinator.VerifyAsync(Request(repo, "src/Other/Other.csproj"), TestContext.Current.CancellationToken);
        var demuxed = await Task.WhenAll(app, other).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var appReport = demuxed[0];
        var otherReport = demuxed[1];

        // App references Lib, so the Lib error is its shared upstream error; the Other error is not its to see.
        Assert.Equal(["CS1061", "CS0103", "CS5001"], appReport.Errors.Select(error => error.Code));
        Assert.Equal(["Lib", "App", ""], appReport.Errors.Select(error => error.Project));
        Assert.False(appReport.Succeeded);

        Assert.Equal(["CS0117", "CS5001"], otherReport.Errors.Select(error => error.Code));
        Assert.False(otherReport.Succeeded);
    }

    [Fact]
    public async Task A_caller_whose_closure_is_clean_succeeds_even_when_another_project_failed()
    {
        using var repo = CreateRepo();
        var output = ErrorLine(repo, "src/Other/Other.cs", "CS0117", "other error");
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(50),
            runBuild: (_, _) => Task.FromResult(Outcome(1, output, "")));

        var app = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);
        var other = coordinator.VerifyAsync(Request(repo, "src/Other/Other.csproj"), TestContext.Current.CancellationToken);
        var answered = await Task.WhenAll(app, other).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var appReport = answered[0];
        var otherReport = answered[1];

        Assert.True(appReport.Succeeded);
        Assert.Empty(appReport.Errors);
        Assert.False(otherReport.Succeeded);
        Assert.Single(otherReport.Errors);
    }

    [Fact]
    public async Task Warnings_are_counted_for_every_caller_and_listed_only_when_asked()
    {
        using var repo = CreateRepo();
        var log = string.Join('\n',
            WarningLine(repo, "1", "src/Lib/Class1.cs", "CS0618", "lib warning"),
            WarningLine(repo, "1", "src/Other/Other.cs", "CS0672", "other warning"));
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(50),
            runBuild: (_, _) => Task.FromResult(Outcome(0, "", log)));

        var listed = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj", includeWarnings: true), TestContext.Current.CancellationToken);
        var unlisted = coordinator.VerifyAsync(Request(repo, "src/Other/Other.csproj"), TestContext.Current.CancellationToken);
        var warned = await Task.WhenAll(listed, unlisted).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var listedReport = warned[0];
        var unlistedReport = warned[1];

        // The Lib warning is App's upstream warning; the Other warning is not.
        Assert.Equal(1, listedReport.WarningCount);
        Assert.Equal(["CS0618"], listedReport.Warnings.Select(warning => warning.Code));
        Assert.Equal("Lib", Assert.Single(listedReport.Warnings).Project);

        Assert.Equal(1, unlistedReport.WarningCount);
        Assert.Empty(unlistedReport.Warnings);
    }

    [Fact]
    public async Task A_request_with_more_than_32_projects_splits_over_batches_of_at_most_32()
    {
        using var repo = CreateRepo(projectCount: 40);
        var calls = new List<int>();
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(30),
            runBuild: (projects, _) =>
            {
                lock (calls)
                    calls.Add(projects.Count);
                return Task.FromResult(Outcome(0, "", ""));
            });

        var request = new BuildVerifyRequest(
            [.. Enumerable.Range(0, 40).Select(i => repo.Full($"src/P{i:00}/P{i:00}.csproj"))]);
        var report = await coordinator.VerifyAsync(request, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(report.Eligible);
        Assert.True(report.Succeeded);
        Assert.Equal([32, 8], calls);
    }

    [Fact]
    public async Task Concurrent_requests_whose_projects_exceed_32_do_not_share_a_batch()
    {
        using var repo = CreateRepo(projectCount: 40);
        var calls = new List<int>();
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(500),
            runBuild: (projects, _) =>
            {
                lock (calls)
                    calls.Add(projects.Count);
                return Task.FromResult(Outcome(0, "", ""));
            });

        var first = new BuildVerifyRequest([.. Enumerable.Range(0, 20).Select(i => repo.Full($"src/P{i:00}/P{i:00}.csproj"))]);
        var second = new BuildVerifyRequest([.. Enumerable.Range(20, 20).Select(i => repo.Full($"src/P{i:00}/P{i:00}.csproj"))]);
        var firstTask = coordinator.VerifyAsync(first, TestContext.Current.CancellationToken);
        var secondTask = coordinator.VerifyAsync(second, TestContext.Current.CancellationToken);
        var reports = await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.All(reports, report => Assert.True(report.Succeeded));
        Assert.Equal([20, 20], calls);
    }

    [Fact]
    public async Task A_request_naming_no_csproj_answers_fallback_without_building()
    {
        using var repo = CreateRepo();
        var calls = 0;
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(20),
            runBuild: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(Outcome(0, "", ""));
            });

        var empty = await coordinator.VerifyAsync(new BuildVerifyRequest([]), TestContext.Current.CancellationToken);
        var notAProject = await coordinator.VerifyAsync(
            new BuildVerifyRequest(["README.md", repo.Full("src/App/Program.cs")]), TestContext.Current.CancellationToken);

        Assert.False(empty.Eligible);
        Assert.Equal("fallback", empty.Mode);
        Assert.Contains("no target projects", empty.FallbackReason, StringComparison.Ordinal);
        Assert.False(notAProject.Eligible);
        Assert.Contains("no .csproj target", notAProject.FallbackReason, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Relative_and_absolute_spellings_of_one_project_coalesce_to_one_target()
    {
        using var repo = CreateRepo();
        var calls = new List<IReadOnlyList<string>>();
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(50),
            runBuild: (projects, _) =>
            {
                lock (calls)
                    calls.Add(projects);
                return Task.FromResult(Outcome(0, "", ""));
            });

        var relative = coordinator.VerifyAsync(new BuildVerifyRequest(["src/App/App.csproj"]), TestContext.Current.CancellationToken);
        var absolute = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);
        await Task.WhenAll(relative, absolute).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Single(calls);
        Assert.Equal([repo.Full("src/App/App.csproj").Replace('\\', '/')], calls[0]);
    }

    [Fact]
    public async Task One_caller_cancelling_its_wait_leaves_the_shared_build_for_the_others()
    {
        using var repo = CreateRepo();
        var calls = 0;
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(300),
            runBuild: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(Outcome(0, "", ""));
            });
        using var leaving = new CancellationTokenSource();

        var staying = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);
        var givingUp = coordinator.VerifyAsync(Request(repo, "src/Other/Other.csproj"), leaving.Token);
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => givingUp);

        var report = await staying.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(report.Succeeded);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_build_that_cannot_run_answers_every_caller_ineligible()
    {
        using var repo = CreateRepo();
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(30),
            runBuild: (_, _) => throw new IOException("the build lock is gone"));

        var first = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);
        var second = coordinator.VerifyAsync(Request(repo, "src/Other/Other.csproj"), TestContext.Current.CancellationToken);
        var reports = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.All(reports, report =>
        {
            Assert.False(report.Eligible);
            Assert.Equal("fallback", report.Mode);
            Assert.Contains("the coalesced build could not run", report.FallbackReason, StringComparison.Ordinal);
            Assert.Contains("the build lock is gone", report.FallbackReason, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Disposing_the_coordinator_answers_queued_callers_ineligible()
    {
        using var repo = CreateRepo();
        var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromSeconds(30),
            runBuild: (_, _) => Task.FromResult(Outcome(0, "", "")));

        var waiting = coordinator.VerifyAsync(Request(repo, "src/App/App.csproj"), TestContext.Current.CancellationToken);
        Assert.Equal(1, coordinator.PendingCount);
        coordinator.Dispose();

        var report = await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(report.Eligible);
        Assert.Contains("shutting down", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Routing_and_node_arguments_follow_the_request_and_the_sdk()
    {
        Assert.Equal(BuildRoute.CoalescedMsBuild, CoalescedBuildCoordinator.RouteFor(new BuildVerifyRequest(["src/App/App.csproj"])));
        Assert.Equal(BuildRoute.CoalescedMsBuild, CoalescedBuildCoordinator.RouteFor(new BuildVerifyRequest(["src/App/App.csproj"], ForceMsBuild: true)));
        Assert.Equal(BuildRoute.Fallback, CoalescedBuildCoordinator.RouteFor(new BuildVerifyRequest([])));
        Assert.Equal(BuildRoute.Fallback, CoalescedBuildCoordinator.RouteFor(new BuildVerifyRequest(["notes.txt"])));

        Assert.Equal(["-graph", "-mt"], CoalescedBuildCoordinator.NodeArguments(supportsMultithreadedBuild: true, nodeBudget: 4));
        Assert.Equal(["-graph", "-m:4"], CoalescedBuildCoordinator.NodeArguments(supportsMultithreadedBuild: false, nodeBudget: 4));
        Assert.Equal(["-graph", "-m:1"], CoalescedBuildCoordinator.NodeArguments(supportsMultithreadedBuild: false, nodeBudget: 0));

        var tight = new OsMemorySnapshot(LoadBytes: 60L * 1024 * 1024 * 1024, TotalBytes: 64L * 1024 * 1024 * 1024, AvailableBytes: 0);
        var roomy = new OsMemorySnapshot(LoadBytes: 0, TotalBytes: 64L * 1024 * 1024 * 1024, AvailableBytes: 64L * 1024 * 1024 * 1024);
        Assert.Equal(1, CoalescedBuildCoordinator.NodeBudget(tight));
        Assert.Equal(Environment.ProcessorCount, CoalescedBuildCoordinator.NodeBudget(roomy));
        Assert.InRange(CoalescedBuildCoordinator.ChildHeapHardLimitBytes(tight), 1L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024);
    }

    [Fact]
    public void The_traversal_project_references_every_target_and_continues_past_failures()
    {
        var xml = CoalescedBuildCoordinator.TraversalProjectXml(["/repo/src/App/App.csproj", "/repo/src/Lib/Lib.csproj"]);

        Assert.Contains("<ProjectReference Include=\"/repo/src/App/App.csproj\" />", xml, StringComparison.Ordinal);
        Assert.Contains("<ProjectReference Include=\"/repo/src/Lib/Lib.csproj\" />", xml, StringComparison.Ordinal);
        Assert.Contains("<Target Name=\"Build\">", xml, StringComparison.Ordinal);
        Assert.Equal(4, xml.Split("ContinueOnError=\"ErrorAndContinue\"").Length - 1);
    }

    [Fact]
    public async Task The_real_traversal_build_answers_the_error_of_the_referenced_project()
    {
        using var repo = FixtureRepo.CreateStandard();
        repo.Replace("Lib/Calc.cs", "a * b;", "a * undefinedValue;");
        using var coordinator = new CoalescedBuildCoordinator(repo.Root);

        var report = await coordinator.VerifyAsync(
            new BuildVerifyRequest([repo.Full("App/App.csproj")]),
            TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromMinutes(3), TestContext.Current.CancellationToken);

        Assert.True(report.Eligible);
        Assert.Equal("coalesced-msbuild", report.Mode);
        Assert.False(report.Succeeded);
        Assert.Contains(report.Errors, error => error.Code == "CS0103" && error.Project == "Lib");
    }

    private static CoalescedBuildCoordinator.BuildOutcome Outcome(int exitCode, string output, string log) =>
        new(exitCode, output, log);

    private static BuildVerifyRequest Request(FixtureRepo repo, string project, bool includeWarnings = false) =>
        new([repo.Full(project)], IncludeWarnings: includeWarnings);

    private static string ErrorLine(FixtureRepo repo, string file, string code, string message) =>
        $"{repo.Full(file)}(10,5): error {code}: {message}";

    private static string WarningLine(FixtureRepo repo, string node, string file, string code, string message) =>
        $"{node}>{repo.Full(file)}(3,2): warning {code}: {message}";

    /// <summary>A repository with Lib, App (referencing Lib) and Other, plus numbered projects for the batch bounds.</summary>
    /// <param name="projectCount">How many numbered projects under <c>src/P00</c> and after to add.</param>
    private static FixtureRepo CreateRepo(int projectCount = 0)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>",
            ["src/Lib/Class1.cs"] = "public static class Class1 { }",
            ["src/App/App.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>",
            ["src/App/Program.cs"] = "public static class Program { }",
            ["src/Other/Other.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>",
            ["src/Other/Other.cs"] = "public static class Other { }",
        };
        for (var i = 0; i < projectCount; i++)
        {
            files[$"src/P{i:00}/P{i:00}.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>";
            files[$"src/P{i:00}/P{i:00}.cs"] = "public static class P { }";
        }

        return FixtureRepo.CreateEmpty(files);
    }
}
