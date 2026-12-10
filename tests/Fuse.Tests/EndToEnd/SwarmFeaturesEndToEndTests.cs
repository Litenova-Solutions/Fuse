using System.Text.Json;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.EndToEnd;

/// <summary>
///     The worker commands end to end through the real executable: <c>fuse fix</c> previews and applies
///     compiler-verified repairs without touching disk on a preview, <c>fuse gate --autofix</c> applies one
///     verified plan and leaves only the errors it could not repair, <c>fuse brief</c> prints the slice pack,
///     <c>fuse partition</c> places shared contracts in wave zero and emits the sessions and guards files,
///     an isolated worker build answers from warm Roslyn verification or falls back to MSBuild, and
///     <c>fuse judge --combine</c> bisects and shadow-tests candidates without writing the tree.
/// </summary>
public class SwarmFeaturesEndToEndTests
{
    [Fact]
    public async Task Fix_preview_then_apply_repairs_missing_using_typo_and_unused_using()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            // One new file holds three unambiguous faults: Calc needs its Lib using, Ad is one letter from
            // Add, and System.Text is never used. The file is written before any client starts the engine.
            repo.Write(
                "App/FixTarget.cs",
                "using System.Text;\n\nnamespace App;\n\npublic static class FixTarget\n{\n    public static int Run() => new Calc().Ad(1, 2);\n}\n");
            var before = repo.Read("App/FixTarget.cs");

            var preview = await FuseProcess.RunAsync(repo.Path, null, "fix", "App/FixTarget.cs");
            Assert.Equal(0, preview.ExitCode);
            Assert.StartsWith("fuse fix (preview):", preview.Stdout, StringComparison.Ordinal);
            Assert.Contains("edit: App/FixTarget.cs", preview.Stdout, StringComparison.Ordinal);
            Assert.Equal(before, repo.Read("App/FixTarget.cs"));

            var diff = await FuseProcess.RunAsync(repo.Path, null, "fix", "App/FixTarget.cs", "--diff");
            Assert.Equal(0, diff.ExitCode);
            Assert.Contains("diff --git a/App/FixTarget.cs", diff.Stdout, StringComparison.Ordinal);
            Assert.Contains("using Lib;", diff.Stdout, StringComparison.Ordinal);
            Assert.Equal(before, repo.Read("App/FixTarget.cs"));

            var applied = await FuseProcess.RunAsync(repo.Path, null, "fix", "App/FixTarget.cs", "--apply");
            Assert.Equal(0, applied.ExitCode);
            Assert.StartsWith("fuse fix (applied):", applied.Stdout, StringComparison.Ordinal);

            Assert.Contains("using Lib;", repo.Read("App/FixTarget.cs"), StringComparison.Ordinal);
            Assert.Contains(".Add(1, 2)", repo.Read("App/FixTarget.cs"), StringComparison.Ordinal);
            Assert.DoesNotContain("using System.Text;", repo.Read("App/FixTarget.cs"), StringComparison.Ordinal);
            Assert.DoesNotContain(".Ad(1, 2)", repo.Read("App/FixTarget.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Fix_apply_adds_the_missing_interface_stub()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write(
                "App/ReportService.cs",
                "namespace App;\n\npublic sealed class ReportService : Lib.IGreeter\n{\n}\n");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "fix", "App/ReportService.cs", "--apply");

            Assert.Equal(0, applied.ExitCode);
            Assert.StartsWith("fuse fix (applied):", applied.Stdout, StringComparison.Ordinal);
            Assert.Contains("Greet(string name)", repo.Read("App/ReportService.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Fix_apply_makes_an_awaiting_method_async()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write(
                "Lib/Loader.cs",
                "using System.Threading.Tasks;\n\nnamespace Lib;\n\npublic static class Loader\n{\n    public static void Fetch()\n    {\n        await Task.Delay(1);\n    }\n}\n");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "fix", "Lib/Loader.cs", "--apply");

            Assert.Equal(0, applied.ExitCode);
            Assert.StartsWith("fuse fix (applied):", applied.Stdout, StringComparison.Ordinal);
            Assert.Contains("async Task Fetch()", repo.Read("Lib/Loader.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Gate_autofix_applies_the_verified_repair_and_answers_clean()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            // Written before any client starts the engine, so the gate's first check sees the introduced
            // error and the auto-fix stage repairs the one-letter typo.
            repo.Write(
                "App/GateTarget.cs",
                "namespace App;\n\npublic static class GateTarget\n{\n    public static int Run() => new Lib.Calc().Ad(1, 2);\n}\n");

            var gate = await FuseProcess.RunAsync(repo.Path, null, "gate", "--autofix");

            Assert.Equal(0, gate.ExitCode);
            Assert.Contains("fuse fix (applied):", gate.Stdout, StringComparison.Ordinal);
            Assert.Contains(".Add(1, 2)", repo.Read("App/GateTarget.cs"), StringComparison.Ordinal);
            Assert.DoesNotContain(".Ad(1, 2)", repo.Read("App/GateTarget.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Gate_autofix_leaves_an_unfixable_error_and_writes_nothing()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            // Renaming Add to Plus breaks every caller by more than one letter, so no deterministic fix
            // exists: the gate still fails on the remaining error and the tree is untouched.
            repo.Replace("Lib/Calc.cs", "public int Add(", "public int Plus(");
            var before = repo.Read("Lib/Calc.cs");

            var gate = await FuseProcess.RunAsync(repo.Path, null, "gate", "--autofix");

            Assert.Equal(1, gate.ExitCode);
            Assert.Contains("CS1061", gate.Stdout, StringComparison.Ordinal);
            Assert.Equal(before, repo.Read("Lib/Calc.cs"));
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Brief_prints_the_slice_pack_as_text_and_as_json()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var text = await FuseProcess.RunAsync(repo.Path, null, "brief", "App/Program.cs");

            Assert.Equal(0, text.ExitCode);
            Assert.Contains("1 owned file(s)", text.Stdout, StringComparison.Ordinal);
            Assert.Contains("owning projects: App", text.Stdout, StringComparison.Ordinal);
            Assert.Contains("Lib.Calc (Lib, Lib/Calc.cs)", text.Stdout, StringComparison.Ordinal);
            Assert.Contains("public int Add(int a, int b)", text.Stdout, StringComparison.Ordinal);
            Assert.Contains("test fixtures:", text.Stdout, StringComparison.Ordinal);
            Assert.Contains("ReportTests", text.Stdout, StringComparison.Ordinal);

            var json = await FuseProcess.RunAsync(repo.Path, null, "brief", "App/Program.cs", "--json");

            Assert.Equal(0, json.ExitCode);
            using var parsed = JsonDocument.Parse(json.Stdout);
            Assert.Equal("App/Program.cs", parsed.RootElement.GetProperty("ownedFiles")[0].GetString());
            Assert.Equal("App", parsed.RootElement.GetProperty("owningProjects")[0].GetString());
            Assert.Equal(16384, parsed.RootElement.GetProperty("budgetBytes").GetInt32());
            Assert.False(parsed.RootElement.GetProperty("truncated").GetBoolean());
            Assert.True(
                parsed.RootElement.GetProperty("referencedSymbols").EnumerateArray()
                    .Any(symbol => symbol.GetProperty("symbol").GetString() == "Lib.Calc"),
                json.Stdout);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Partition_places_the_shared_interface_in_wave_zero_and_emits_sessions_and_guards()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            // A dedicated interface referenced from the App and Lib.Tests projects, committed before any
            // client starts the engine, so the warm solution holds it as a shared contract file.
            repo.Write("Lib/IOrder.cs", "namespace Lib;\n\npublic interface IOrder\n{\n    string Describe();\n}\n");
            repo.Write(
                "App/OrderUse.cs",
                "namespace App;\n\npublic static class OrderUse\n{\n    public static string Describe(Lib.IOrder order) => order.Describe();\n}\n");
            repo.Write(
                "Lib.Tests/OrderUse.cs",
                "using Lib;\n\nnamespace Lib.Tests;\n\npublic class OrderUseTests\n{\n    [Fact]\n    public void Describes() => Assert.Equal(\"order\", new OrderUseStub().Describe());\n\n    private sealed class OrderUseStub : IOrder\n    {\n        public string Describe() => \"order\";\n    }\n}\n");
            repo.Commit();

            var plan = await FuseProcess.RunAsync(
                repo.Path, null, "partition", "--json", "--emit-sessions", "sessions.tsv", "--emit-guards", "guards.tsv");

            Assert.Equal(0, plan.ExitCode);
            using var parsed = JsonDocument.Parse(plan.Stdout);
            Assert.Equal(13, parsed.RootElement.GetProperty("totalFiles").GetInt32());
            Assert.Contains(
                "Lib/IOrder.cs",
                parsed.RootElement.GetProperty("sharedContracts").EnumerateArray().Select(c => c.GetString() ?? ""));
            var waveZero = parsed.RootElement.GetProperty("waves")[0];
            Assert.Equal("contracts", waveZero.GetProperty("role").GetString());
            Assert.Contains(
                "Lib/IOrder.cs",
                waveZero.GetProperty("slices").EnumerateArray()
                    .SelectMany(slice => slice.GetProperty("files").EnumerateArray())
                    .Select(file => file.GetString() ?? ""));
            var owned = parsed.RootElement.GetProperty("waves").EnumerateArray()
                .SelectMany(wave => wave.GetProperty("slices").EnumerateArray())
                .SelectMany(slice => slice.GetProperty("files").EnumerateArray())
                .Select(file => file.GetString() ?? "")
                .ToList();
            Assert.Equal(13, owned.Count);
            Assert.Equal(owned.Distinct(StringComparer.Ordinal).Count(), owned.Count);

            var sessions = File.ReadAllLines(repo.Full("sessions.tsv"));
            Assert.NotEmpty(sessions);
            Assert.All(sessions, line => Assert.True(line.Contains('\t'), line));
            Assert.Contains(sessions, line => line.EndsWith("\tLib/IOrder.cs", StringComparison.Ordinal));
            Assert.Contains("contracts\tLib/IOrder.cs", File.ReadAllLines(repo.Full("guards.tsv")));

            // The emitted sessions file registers every slice with the session command it was written for.
            var begun = await FuseProcess.RunAsync(repo.Path, null, "session", "begin", "--from", "sessions.tsv");
            Assert.Equal(0, begun.ExitCode);
            var listed = await FuseProcess.RunAsync(repo.Path, null, "session", "list");
            Assert.Equal(0, listed.ExitCode);
            Assert.Contains("w0-contracts", listed.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Worker_command_refusals_exit_2_and_name_their_usage()
    {
        using var repo = FixtureRepo.CreateStandard();

        var noPaths = await FuseProcess.RunAsync(repo.Path, null, "brief");
        Assert.Equal(2, noPaths.ExitCode);
        Assert.Contains("usage: fuse brief", noPaths.Stderr, StringComparison.Ordinal);

        var smallBudget = await FuseProcess.RunAsync(repo.Path, null, "brief", "App/Program.cs", "--budget", "1024");
        Assert.Equal(2, smallBudget.ExitCode);
        Assert.Contains("outside the range 2048 to 131072", smallBudget.Stderr, StringComparison.Ordinal);

        var missingSlice = await FuseProcess.RunAsync(repo.Path, null, "brief", "Lib/Missing.cs");
        Assert.Equal(2, missingSlice.ExitCode);

        var fixOption = await FuseProcess.RunAsync(repo.Path, null, "fix", "--bogus");
        Assert.Equal(2, fixOption.ExitCode);
        Assert.Contains("not a fuse fix option", fixOption.Stderr, StringComparison.Ordinal);

        var workers = await FuseProcess.RunAsync(repo.Path, null, "partition", "--workers", "0");
        Assert.Equal(2, workers.ExitCode);
        Assert.Contains("1 to 64", workers.Stderr, StringComparison.Ordinal);

        var partitionOption = await FuseProcess.RunAsync(repo.Path, null, "partition", "--bogus");
        Assert.Equal(2, partitionOption.ExitCode);
        Assert.Contains("not a fuse partition option", partitionOption.Stderr, StringComparison.Ordinal);

        var raceBisect = await FuseProcess.RunAsync(repo.Path, null, "judge", "--race", "x.patch", "--bisect");
        Assert.Equal(2, raceBisect.ExitCode);
        Assert.Contains("--bisect applies to --combine", raceBisect.Stderr, StringComparison.Ordinal);

        var missingPatch = await FuseProcess.RunAsync(repo.Path, null, "judge", "--combine", "no-such-candidate.patch");
        Assert.Equal(2, missingPatch.ExitCode);
        Assert.Contains("does not exist", missingPatch.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_csharp_only_worker_build_answers_without_msbuild_and_other_builds_fall_back()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            // A C#-only edit in the named project is verified warm, with the stamp that says no MSBuild ran.
            repo.Replace("Lib/Calc.cs", "a + b;", "a + b + 0;");
            var virtualBuild = await FuseProcess.RunAsync(repo.Path, null, "build", "Lib/Lib.csproj", "--parallel-artifacts");
            Assert.Equal(0, virtualBuild.ExitCode);
            Assert.Contains("build succeeded", virtualBuild.Stdout, StringComparison.Ordinal);
            Assert.Contains("(via Roslyn without MSBuild)", virtualBuild.Stdout, StringComparison.Ordinal);

            // Forcing MSBuild never takes the warm answer, and no stamp claims it did.
            var forced = await FuseProcess.RunAsync(repo.Path, null, "build", "Lib/Lib.csproj", "--parallel-artifacts", "--msbuild");
            Assert.Equal(0, forced.ExitCode);
            Assert.Contains("build succeeded", forced.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("via Roslyn without MSBuild", forced.Stdout, StringComparison.Ordinal);

            // A changed project file is a build input warm verification cannot honor, so the build falls
            // back to real MSBuild and succeeds without the stamp.
            repo.Replace("Lib/Lib.csproj", "</Project>", "<!-- build -->\n</Project>");
            var fallback = await FuseProcess.RunAsync(repo.Path, null, "build", "Lib/Lib.csproj", "--parallel-artifacts");
            Assert.Equal(0, fallback.ExitCode);
            Assert.Contains("build succeeded", fallback.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("via Roslyn without MSBuild", fallback.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Judge_combine_bisect_separates_the_breaking_candidate_and_writes_nothing()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("clean.patch", PatchFor(repo, "Lib/Greeting.cs", "\"Hello \" + name", "\"Hello, \" + name"));
            repo.Write("breaking.patch", PatchFor(repo, "Lib/Calc.cs", "public int Add(", "public int Plus("));
            repo.Write(
                "other.patch",
                PatchFor(repo, "Lib/Formatter.cs", "value.ToString(System.Globalization.CultureInfo.InvariantCulture)", "value.ToString()"));

            var text = await FuseProcess.RunAsync(
                repo.Path, null, "judge", "--combine", "clean.patch", "breaking.patch", "other.patch", "--bisect");

            Assert.Equal(1, text.ExitCode);
            Assert.Contains("bisect: green subset clean.patch, other.patch; failing breaking.patch", text.Stdout, StringComparison.Ordinal);
            Assert.Contains("failing: breaking.patch:", text.Stdout, StringComparison.Ordinal);
            Assert.Contains("CS1061", text.Stdout, StringComparison.Ordinal);

            // A JSON combine of two or more candidates carries the same bisect outcome without the flag.
            var json = await FuseProcess.RunAsync(
                repo.Path, null, "judge", "--combine", "clean.patch", "breaking.patch", "other.patch", "--json");

            Assert.Equal(1, json.ExitCode);
            using var parsed = JsonDocument.Parse(json.Stdout);
            var bisect = parsed.RootElement.GetProperty("bisect");
            var green = bisect.GetProperty("greenSubset").EnumerateArray().Select(c => c.GetString() ?? "").ToArray();
            Assert.Equal(["clean.patch", "other.patch"], green);
            Assert.Equal("breaking.patch", bisect.GetProperty("failingCandidates")[0].GetString());
            Assert.Contains(
                "CS1061",
                bisect.GetProperty("failureReasons").GetProperty("breaking.patch").GetString(),
                StringComparison.Ordinal);

            // Judging evaluates in memory: every patched file still holds its committed text.
            Assert.Contains("public int Add(", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
            Assert.Contains("\"Hello \" + name", repo.Read("Lib/Greeting.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Judge_combine_test_shadow_runs_the_affected_tests_without_writing_the_tree()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("clean.patch", PatchFor(repo, "Lib/Calc.cs", "a * b;", "a * b + 0;"));
            repo.Write("breaking.patch", PatchFor(repo, "Lib/Calc.cs", "a * b;", "a * b + 1;"));

            // The clean combined fork compiles and its shadow tests pass in memory.
            var clean = await FuseProcess.RunAsync(repo.Path, null, "judge", "--combine", "clean.patch", "--test");

            Assert.Equal(0, clean.ExitCode);
            Assert.Contains("tests:", clean.Stdout, StringComparison.Ordinal);
            Assert.Contains("0 failed", clean.Stdout, StringComparison.Ordinal);

            // The breaking combined fork also compiles, so the shadow tests are what refuse it, and the
            // verdict names the test that failed while the working tree keeps the committed text.
            var breaking = await FuseProcess.RunAsync(repo.Path, null, "judge", "--combine", "breaking.patch", "--test");

            Assert.Equal(1, breaking.ExitCode);
            Assert.Contains("tests:", breaking.Stdout, StringComparison.Ordinal);
            Assert.Contains("1 failed", breaking.Stdout, StringComparison.Ordinal);
            Assert.Contains("CalcTests.Multiplies", breaking.Stdout, StringComparison.Ordinal);
            Assert.Contains("a * b;", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
            Assert.DoesNotContain("a * b + 1;", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    /// <summary>The git diff of replacing oldText with newText in the file, with the file restored after.</summary>
    private static string PatchFor(FixtureRepo repo, string relative, string oldText, string newText)
    {
        repo.Replace(relative, oldText, newText);
        try
        {
            return FixtureRepo.Run(repo.Root.Path, "git", "diff", "--no-color", "--", relative);
        }
        finally
        {
            repo.Replace(relative, newText, oldText);
        }
    }
}
