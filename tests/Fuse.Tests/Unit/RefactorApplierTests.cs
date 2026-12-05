using System.Text;
using Fuse.Client;
using Fuse.Operations.Refactor;
using Fuse.Operations.Session;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>Applies planned refactorings to a fixture repository: edits, moves, deletes, refusals, and rollback.</summary>
public class RefactorApplierTests : IDisposable
{
    private readonly string? _savedSession;

    private EngineRequest? _sent;

    public RefactorApplierTests()
    {
        _savedSession = Environment.GetEnvironmentVariable(SessionOperation.SessionVariable);
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, null);
        RefactorApplier.SessionTransport = (root, request, timeout, cancellationToken) =>
        {
            _sent = request;
            return Task.FromResult<EngineResponse>(new EngineResponse.Acknowledged());
        };
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, _savedSession);
        RefactorApplier.SessionTransport = (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Applies_an_edit_and_counts_it()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        var plan = CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")], [], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var applied = Assert.IsType<ApplyOutcome.Applied>(outcome);
        Assert.Equal((1, 0, 0), (applied.EditedFiles, applied.MovedFiles, applied.DeletedFiles));
        Assert.Contains("New", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Preserves_bom_and_crlf()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "x" });
        var body = "class Calc\r\n{\r\n    int Old() => 1;\r\n}\r\n";
        File.WriteAllBytes(repo.Full("Lib/Calc.cs"), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(body)]);
        var plan = CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")], [], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        Assert.IsType<ApplyOutcome.Applied>(outcome);
        var written = File.ReadAllBytes(repo.Full("Lib/Calc.cs"));
        Assert.Equal([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(body.Replace("Old", "New", StringComparison.Ordinal))], written);
    }

    [Fact]
    public void Refuses_a_dirty_plan_with_exit_1_and_writes_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { }\n" });
        var before = File.ReadAllBytes(repo.Full("Lib/Calc.cs"));
        var plan = new RefactorPlanReport(false, "rename", [], [], [], [], [ReportedError.Create("Lib/Calc.cs", 3, 1, "CS1061", "no Add")], [], null, 0);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var refused = Assert.IsType<ApplyOutcome.Refused>(outcome);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("--allow-errors", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(repo.Full("Lib/Calc.cs")));
    }

    [Fact]
    public void Applies_a_dirty_plan_with_allow_errors_but_still_refuses_conflicts()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        var errorsOnly = new RefactorPlanReport(false, "rename", [], [Edit(repo, "Lib/Calc.cs", "Old", "New")], [], [],
            [ReportedError.Create("Lib/Calc.cs", 3, 1, "CS1061", "no Add")], [], null, 0);

        var applied = RefactorApplier.Apply(repo.Root, errorsOnly, allowErrors: true);

        Assert.IsType<ApplyOutcome.Applied>(applied);

        var conflicted = errorsOnly with
        {
            Conflicts = [new ReportedRefactorConflict("SessionOwnership", "Lib/Calc.cs", "owned by worker-1")],
        };
        var refused = Assert.IsType<ApplyOutcome.Refused>(RefactorApplier.Apply(repo.Root, conflicted, allowErrors: true));
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("worker-1", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_a_stale_base_with_exit_2_and_writes_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n",
            ["Lib/Other.cs"] = "class Other { }\n",
        });
        var plan = CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New"), Edit(repo, "Lib/Other.cs", "Other", "Changed")], [], []);
        repo.Write("Lib/Other.cs", "class Other { int Touched() => 2; }\n");

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var refused = Assert.IsType<ApplyOutcome.Refused>(outcome);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Lib/Other.cs", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Old", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_a_missing_file_with_exit_2()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { }\n" });
        var plan = CleanPlan([], [], ["Lib/Calc.cs"]);
        repo.Delete("Lib/Calc.cs");

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var refused = Assert.IsType<ApplyOutcome.Refused>(outcome);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Lib/Calc.cs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_an_existing_destination_with_exit_2()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Old.cs"] = "class Old { }\n",
            ["Lib/New.cs"] = "class New { }\n",
        });
        var plan = CleanPlan([], [Move(repo, "Lib/Old.cs", "Lib/New.cs")], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var refused = Assert.IsType<ApplyOutcome.Refused>(outcome);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Lib/New.cs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Moves_a_file_and_creates_directories()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Old.cs"] = "class Old { }\n" });
        var plan = CleanPlan([], [Move(repo, "Lib/Old.cs", "Fresh/Nested/New.cs")], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var applied = Assert.IsType<ApplyOutcome.Applied>(outcome);
        Assert.Equal((0, 1, 0), (applied.EditedFiles, applied.MovedFiles, applied.DeletedFiles));
        Assert.False(File.Exists(repo.Full("Lib/Old.cs")));
        Assert.Equal("class Old { }\n", repo.Read("Fresh/Nested/New.cs"));
    }

    [Fact]
    public void Renames_casing_only()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Old.cs"] = "class Old { }\n" });
        var plan = CleanPlan([], [Move(repo, "Lib/Old.cs", "Lib/OLD.cs")], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        Assert.IsType<ApplyOutcome.Applied>(outcome);
        Assert.Equal("class Old { }\n", File.ReadAllText(Directory.GetFiles(repo.Full("Lib"), "*.cs").Single()));
    }

    [Fact]
    public void Moves_then_edits_the_moved_file()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Old.cs"] = "class Old { int Old() => 1; }\n" });
        var moved = "Lib/New.cs";
        var edit = EditAt(moved, BaseOf(repo, "Lib/Old.cs"), repo.Read("Lib/Old.cs"), "class Old", "class New");
        var plan = CleanPlan([edit], [Move(repo, "Lib/Old.cs", moved)], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var applied = Assert.IsType<ApplyOutcome.Applied>(outcome);
        Assert.Equal((1, 1, 0), (applied.EditedFiles, applied.MovedFiles, applied.DeletedFiles));
        Assert.False(File.Exists(repo.Full("Lib/Old.cs")));
        Assert.Contains("class New", repo.Read(moved), StringComparison.Ordinal);
    }

    [Fact]
    public void Deletes_a_file_and_cleans_empty_folders()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Empty/Gone.cs"] = "class Gone { }\n",
            ["Kept/Here.cs"] = "class Here { }\n",
        });
        var plan = CleanPlan([], [], ["Empty/Gone.cs"]);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var applied = Assert.IsType<ApplyOutcome.Applied>(outcome);
        Assert.Equal((0, 0, 1), (applied.EditedFiles, applied.MovedFiles, applied.DeletedFiles));
        Assert.False(Directory.Exists(repo.Full("Empty")));
        Assert.True(Directory.Exists(repo.Full("Kept")));
    }

    [Fact]
    public void Rolls_back_when_a_later_move_fails()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["A.cs"] = "class A { }\n",
            ["B.cs"] = "class B { }\n",
            ["Blocker"] = "not a directory\n",
        });
        var plan = CleanPlan([], [Move(repo, "A.cs", "Sub/A.cs"), Move(repo, "B.cs", "Blocker/B.cs")], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var refused = Assert.IsType<ApplyOutcome.Refused>(outcome);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Blocker", refused.Message, StringComparison.Ordinal);
        Assert.Equal("class A { }\n", repo.Read("A.cs"));
        Assert.Equal("class B { }\n", repo.Read("B.cs"));
        Assert.False(File.Exists(repo.Full("Sub/A.cs")));
    }

    [Fact]
    public void Refuses_an_edit_outside_the_file()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "short\n" });
        var baseSha = BaseOf(repo, "Lib/Calc.cs");
        var plan = CleanPlan([new PlannedEdit("Lib/Calc.cs", baseSha, [new TextSpanEdit(100, 2, "xx")])], [], []);
        var before = repo.Read("Lib/Calc.cs");

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var refused = Assert.IsType<ApplyOutcome.Refused>(outcome);
        Assert.Equal(2, refused.ExitCode);
        Assert.Equal(before, repo.Read("Lib/Calc.cs"));
    }

    [Fact]
    public void Refuses_a_file_that_is_not_utf8()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "x" });
        File.WriteAllBytes(repo.Full("Lib/Calc.cs"), [0x63, 0x6C, 0xE4, 0xFF, 0x73, 0x73]);
        var plan = CleanPlan([new PlannedEdit("Lib/Calc.cs", "00", [new TextSpanEdit(0, 1, "y")])], [], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        var refused = Assert.IsType<ApplyOutcome.Refused>(outcome);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Lib/Calc.cs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Credits_edited_and_destination_paths_to_the_session()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Old.cs"] = "class Old { int Old() => 1; }\n",
            ["Lib/Other.cs"] = "class Other { int Old() => 2; }\n",
        });
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, "worker-7");
        var edit = EditAt("Lib/New.cs", BaseOf(repo, "Lib/Old.cs"), repo.Read("Lib/Old.cs"), "class Old", "class New");
        var plan = CleanPlan([edit, Edit(repo, "Lib/Other.cs", "Old", "New")], [Move(repo, "Lib/Old.cs", "Lib/New.cs")], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        Assert.IsType<ApplyOutcome.Applied>(outcome);
        var credit = Assert.IsType<EngineRequest.RecordSessionEdits>(_sent);
        Assert.Equal("worker-7", credit.Session);
        Assert.Equal(["Lib/New.cs", "Lib/Other.cs"], credit.Paths.OrderBy(path => path, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Skips_the_session_credit_without_a_session()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        var plan = CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")], [], []);

        var outcome = RefactorApplier.Apply(repo.Root, plan, allowErrors: false);

        Assert.IsType<ApplyOutcome.Applied>(outcome);
        Assert.Null(_sent);
    }

    [Fact]
    public void Normalizes_crlf_and_lf_to_the_same_base()
    {
        var crlf = FileEncodingPreserver.Decode(Encoding.UTF8.GetBytes("a\r\nb\r\n"));
        var lf = FileEncodingPreserver.Decode(Encoding.UTF8.GetBytes("a\nb\n"));

        Assert.Equal("\r\n", crlf.Newline);
        Assert.Equal("\n", lf.Newline);
        Assert.Equal(
            FileEncodingPreserver.BaseSha256(FileEncodingPreserver.Normalize(crlf)),
            FileEncodingPreserver.BaseSha256(FileEncodingPreserver.Normalize(lf)));
    }

    [Fact]
    public void Retries_a_held_file_before_it_fails()
    {
        var waits = 0;
        var attempts = 0;
        Assert.Throws<IOException>(() => AtomicFileMover.MoveWithRetry(
            () =>
            {
                attempts++;
                throw new IOException("held");
            },
            _ => waits++));

        Assert.Equal(AtomicFileMover.MoveAttempts, attempts);
        Assert.Equal(AtomicFileMover.MoveAttempts - 1, waits);
    }

    private static RefactorPlanReport CleanPlan(PlannedEdit[] edits, PlannedMove[] moves, string[] deletes) =>
        new(true, "test", moves, edits, deletes, [], [], [], null, 0);

    private static PlannedEdit Edit(FixtureRepo repo, string relative, string oldText, string newText) =>
        EditAt(relative, BaseOf(repo, relative), repo.Read(relative), oldText, newText);

    private static PlannedEdit EditAt(string relative, string baseSha, string content, string oldText, string newText)
    {
        var start = content.IndexOf(oldText, StringComparison.Ordinal);
        Assert.True(start >= 0, $"test setup: '{oldText}' not found for {relative}");
        return new PlannedEdit(relative, baseSha, [new TextSpanEdit(start, oldText.Length, newText)]);
    }

    private static PlannedMove Move(FixtureRepo repo, string source, string target) =>
        new(source, target, BaseOf(repo, source));

    private static string BaseOf(FixtureRepo repo, string relative)
    {
        var bytes = File.ReadAllBytes(repo.Full(relative));
        var decoded = FileEncodingPreserver.Decode(bytes);
        return FileEncodingPreserver.BaseSha256(FileEncodingPreserver.Normalize(decoded));
    }
}
