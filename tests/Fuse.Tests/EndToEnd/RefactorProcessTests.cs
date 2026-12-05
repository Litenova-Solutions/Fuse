using Fuse.Operations.Session;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.EndToEnd;

/// <summary>
/// <c>fuse refactor</c> from the command line: a preview touches nothing, a diff carries rename headers, an
/// apply writes callers across projects, a batch manifest previews and applies as one transaction, an apply
/// credits the calling session, and conflicts and bad arguments are refused with the documented exit codes.
/// </summary>
public class RefactorProcessTests
{
    [Fact]
    public async Task Rename_preview_reports_the_plan_and_touches_nothing()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var before = repo.Read("Lib/Calc.cs");

            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc.Add", "--to", "Plus");

            Assert.Equal(0, preview.ExitCode);
            Assert.Contains("preview", preview.Stdout, StringComparison.Ordinal);
            Assert.Contains("Lib/Calc.cs", preview.Stdout, StringComparison.Ordinal);
            Assert.Equal(before, repo.Read("Lib/Calc.cs"));
            Assert.False(File.Exists(repo.Full("Lib/Plus.cs")));
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Rename_diff_of_a_type_rename_carries_rename_headers()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var diff = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc", "--to", "Calculator", "--diff");

            Assert.Equal(0, diff.ExitCode);
            Assert.Contains("rename from Lib/Calc.cs", diff.Stdout, StringComparison.Ordinal);
            Assert.Contains("rename to Lib/Calculator.cs", diff.Stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(repo.Full("Lib/Calc.cs")));
            Assert.False(File.Exists(repo.Full("Lib/Calculator.cs")));
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Rename_apply_writes_callers_across_projects()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc.Add", "--to", "Plus", "--apply");

            Assert.Equal(0, applied.ExitCode);
            Assert.Contains("applied", applied.Stdout, StringComparison.Ordinal);
            Assert.Contains("Plus(int a, int b)", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
            Assert.Contains(".Plus(1, 2)", repo.Read("App/Program.cs"), StringComparison.Ordinal);
            Assert.Contains(".Plus(1, 2)", repo.Read("Lib.Tests/CalcTests.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Batch_manifest_previews_then_applies_as_one_transaction()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("batch.json", """{"operations": [{"op": "Rename", "target": {"by": "BySymbol", "qualifiedName": "Lib.Calc.Mul"}, "newName": "Multiply"}, {"op": "FixUsings", "paths": ["Lib/Calc.cs"]}]}""");
            var before = repo.Read("Lib/Calc.cs");

            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "batch", "--file", "batch.json");

            Assert.Equal(0, preview.ExitCode);
            Assert.Contains("preview", preview.Stdout, StringComparison.Ordinal);
            Assert.Equal(before, repo.Read("Lib/Calc.cs"));

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "batch", "--file", "batch.json", "--apply");

            Assert.Equal(0, applied.ExitCode);
            Assert.Contains("applied", applied.Stdout, StringComparison.Ordinal);
            Assert.Contains("Multiply(int a, int b)", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
            Assert.Contains(".Multiply(2, 3)", repo.Read("Lib.Tests/CalcTests.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Batch_from_stdin_applies()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var stdin = """{"op": "Rename", "target": {"by": "BySymbol", "qualifiedName": "Lib.Calc.Mul"}, "newName": "Multiply"}""";

            var applied = await FuseProcess.RunAsync(repo.Path, stdin, "refactor", "batch", "--apply");

            Assert.Equal(0, applied.ExitCode);
            Assert.Contains("Multiply(int a, int b)", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Apply_credits_edited_paths_to_the_calling_session()
    {
        using var repo = FixtureRepo.CreateStandard();
        var saved = Environment.GetEnvironmentVariable(SessionOperation.SessionVariable);
        try
        {
            Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, "w1");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc.Add", "--to", "Plus", "--apply");

            Assert.Equal(0, applied.ExitCode);
            var lines = File.ReadAllLines(Path.Combine(repo.Root.StateDirectory, "sessions.tsv"));
            Assert.Contains("Lib/Calc.cs\tw1", lines);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, saved);
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Rename_preview_with_another_session_owning_the_file_reports_a_conflict()
    {
        using var repo = FixtureRepo.CreateStandard();
        var saved = Environment.GetEnvironmentVariable(SessionOperation.SessionVariable);
        try
        {
            Assert.Equal(0, (await FuseProcess.RunAsync(repo.Path, null, "session", "begin", "w2", "--paths", "Lib/**")).ExitCode);
            Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, "w1");

            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc.Add", "--to", "Plus");

            Assert.Equal(1, preview.ExitCode);
            Assert.Contains("SessionOwnership", preview.Stdout, StringComparison.Ordinal);
            Assert.Contains("w2", preview.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, saved);
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Rename_apply_refuses_a_conflict_and_writes_nothing_even_with_allow_errors()
    {
        using var repo = FixtureRepo.CreateStandard();
        var saved = Environment.GetEnvironmentVariable(SessionOperation.SessionVariable);
        try
        {
            Assert.Equal(0, (await FuseProcess.RunAsync(repo.Path, null, "session", "begin", "w2", "--paths", "Lib/**")).ExitCode);
            Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, "w1");
            var before = repo.Read("Lib/Calc.cs");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc.Add", "--to", "Plus", "--apply", "--allow-errors");

            Assert.Equal(1, applied.ExitCode);
            Assert.Contains("w2", applied.Stdout, StringComparison.Ordinal);
            Assert.Equal(before, repo.Read("Lib/Calc.cs"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, saved);
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Rename_preview_under_a_frozen_guard_reports_a_surface_guard_conflict()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            Assert.Equal(0, (await FuseProcess.RunAsync(repo.Path, null, "session", "guard", "contracts", "--freeze", "Lib/**")).ExitCode);

            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc.Add", "--to", "Plus");

            Assert.Equal(1, preview.ExitCode);
            Assert.Contains("SurfaceGuard", preview.Stdout, StringComparison.Ordinal);
            Assert.Contains("contracts", preview.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Unknown_symbol_and_a_missing_name_are_refused()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var unknown = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Nope.Missing", "--to", "Found");

            Assert.Equal(2, unknown.ExitCode);
            Assert.Contains("Nope.Missing", unknown.Stderr, StringComparison.Ordinal);

            var missingName = await FuseProcess.RunAsync(repo.Path, null, "refactor", "rename", "--symbol", "Lib.Calc.Add");

            Assert.Equal(2, missingName.ExitCode);
            Assert.Contains("--to", missingName.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Batch_over_the_operation_bound_is_refused()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var step = """{"op": "FixUsings", "paths": ["Lib/Calc.cs"]}""";
            repo.Write("batch.json", """{"operations": [""" + string.Join(",", Enumerable.Repeat(step, 251)) + "]}");

            var refused = await FuseProcess.RunAsync(repo.Path, null, "refactor", "batch", "--file", "batch.json");

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains("250", refused.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }
}
