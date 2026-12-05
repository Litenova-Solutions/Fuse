using Fuse.Check.Sessions;
using Fuse.Engine.Server;
using Fuse.Paths;
using Fuse.Protocol.Requests;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
/// The refactor guard pre-checks: a file another live session wrote alone is a session ownership conflict
/// naming the file and the session, a declaration change under a frozen guard pattern is a surface guard
/// conflict naming the guard, and own, joint, unattributed, and unfrozen files report nothing.
/// </summary>
public class RefactorGuardTests
{
    [Fact]
    public void A_plan_with_no_session_and_no_guards_reports_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var check = Check(repo, activeSession: null, touched: [calc], declarations: Declarations(calc, "public static int Add(int a, int b)"));

        Assert.Empty(check);
    }

    [Fact]
    public void A_file_only_another_session_wrote_is_a_session_ownership_conflict()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var sessions = new SessionEdits(repo.Root, null);
        sessions.Record("w2", [calc]);

        var check = Check(
            repo,
            sessions,
            new SurfaceGuardStore(repo.Root),
            "w1",
            [calc],
            Declarations(calc, "public static int Add(int a, int b)"));

        var conflict = Assert.Single(check);
        Assert.Equal(RefactorConflictKind.SessionOwnership, conflict.Kind);
        Assert.Equal(calc, conflict.Path);
        Assert.Contains("Lib/Calc.cs", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("w2", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_own_file_a_joint_file_and_a_file_no_session_wrote_report_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var report = repo.PathOf("App/Report.cs");
        var other = repo.PathOf("App/Other.cs");
        var sessions = new SessionEdits(repo.Root, null);
        sessions.Record("w1", [calc, report]);
        sessions.Record("w2", [report]);

        var check = Check(
            repo,
            sessions,
            new SurfaceGuardStore(repo.Root),
            "w1",
            [calc, report, other],
            new Dictionary<RepoPath, IReadOnlyList<string>>());

        Assert.Empty(check);
    }

    [Fact]
    public void A_missing_session_skips_the_ownership_check()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var sessions = new SessionEdits(repo.Root, null);
        sessions.Record("w2", [calc]);

        Assert.Empty(Check(repo, sessions, null, [calc], new Dictionary<RepoPath, IReadOnlyList<string>>()));
        Assert.Empty(Check(repo, sessions, "", [calc], new Dictionary<RepoPath, IReadOnlyList<string>>()));
        Assert.Empty(Check(repo, sessions, "   ", [calc], new Dictionary<RepoPath, IReadOnlyList<string>>()));
    }

    [Fact]
    public void A_file_matched_by_another_live_registration_belongs_to_that_registration()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var sessions = new SessionEdits(repo.Root, null);
        sessions.BeginRegistration("other", ["Lib/**"]);

        var check = Check(
            repo,
            sessions,
            new SurfaceGuardStore(repo.Root),
            "w1",
            [calc],
            new Dictionary<RepoPath, IReadOnlyList<string>>());

        var conflict = Assert.Single(check);
        Assert.Equal(RefactorConflictKind.SessionOwnership, conflict.Kind);
        Assert.Equal(calc, conflict.Path);
        Assert.Contains("other", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_declaration_change_under_a_frozen_pattern_is_a_surface_guard_conflict()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var store = new SurfaceGuardStore(repo.Root);
        store.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));

        var check = Check(
            repo,
            new SessionEdits(repo.Root, null),
            store,
            "w1",
            [calc],
            Declarations(calc, "public static int Add(int a, int b)"));

        var conflict = Assert.Single(check);
        Assert.Equal(RefactorConflictKind.SurfaceGuard, conflict.Kind);
        Assert.Equal(calc, conflict.Path);
        Assert.Contains("contracts", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("Lib/**", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("public static int Add(int a, int b)", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_outside_every_frozen_pattern_and_an_untouched_file_report_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var report = repo.PathOf("App/Report.cs");
        var store = new SurfaceGuardStore(repo.Root);
        store.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));

        var check = Check(
            repo,
            new SessionEdits(repo.Root, null),
            store,
            "w1",
            [report],
            Declarations(report, "public class Report", calc, "public static int Add(int a, int b)"));

        Assert.Empty(check);
    }

    [Fact]
    public void Conflicts_come_in_path_order_with_ownership_before_guard()
    {
        using var repo = FixtureRepo.CreateEmpty(StandardFiles());
        var calc = repo.PathOf("Lib/Calc.cs");
        var report = repo.PathOf("App/Report.cs");
        var sessions = new SessionEdits(repo.Root, null);
        sessions.Record("w2", [report, calc]);
        var store = new SurfaceGuardStore(repo.Root);
        store.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));

        var check = Check(
            repo,
            sessions,
            store,
            "w1",
            [calc, report],
            Declarations(calc, "public static int Add(int a, int b)"));

        Assert.Equal(3, check.Count);
        Assert.Equal(RefactorConflictKind.SessionOwnership, check[0].Kind);
        Assert.Equal(report, check[0].Path);
        Assert.Equal(RefactorConflictKind.SessionOwnership, check[1].Kind);
        Assert.Equal(calc, check[1].Path);
        Assert.Equal(RefactorConflictKind.SurfaceGuard, check[2].Kind);
        Assert.Equal(calc, check[2].Path);
    }

    private static IReadOnlyList<RefactorConflict> Check(
        FixtureRepo repo,
        string? activeSession,
        IReadOnlyList<RepoPath> touched,
        IReadOnlyDictionary<RepoPath, IReadOnlyList<string>> declarations) =>
        Check(repo, new SessionEdits(repo.Root, null), new SurfaceGuardStore(repo.Root), activeSession, touched, declarations);

    private static IReadOnlyList<RefactorConflict> Check(
        FixtureRepo repo,
        SessionEdits sessions,
        string? activeSession,
        IReadOnlyCollection<RepoPath> touched,
        IReadOnlyDictionary<RepoPath, IReadOnlyList<string>> declarations) =>
        Check(repo, sessions, new SurfaceGuardStore(repo.Root), activeSession, touched, declarations);

    private static IReadOnlyList<RefactorConflict> Check(
        FixtureRepo repo,
        SessionEdits sessions,
        SurfaceGuardStore store,
        string? activeSession,
        IReadOnlyCollection<RepoPath> touched,
        IReadOnlyDictionary<RepoPath, IReadOnlyList<string>> declarations) =>
        RefactorGuardCheck.Check(
            repo.Root,
            sessions,
            (files, changed) => [.. store.Violations(files, changed).Select(v => new RefactorGuardViolation(v.GuardName ?? "", v.ViolatedPattern ?? "", v.Declaration ?? ""))],
            activeSession,
            touched,
            declarations);

    private static Dictionary<RepoPath, IReadOnlyList<string>> Declarations(RepoPath file, params string[] headers) =>
        new() { [file] = headers };

    private static Dictionary<RepoPath, IReadOnlyList<string>> Declarations(RepoPath file, string header, RepoPath other, string otherHeader) =>
        new() { [file] = [header], [other] = [otherHeader] };

    private static Dictionary<string, string> StandardFiles() => new()
    {
        ["Lib/Calc.cs"] = "namespace Lib { public static class Calc { public static int Add(int a, int b) => a + b; } }",
        ["App/Report.cs"] = "namespace App { public class Report { } }",
        ["App/Other.cs"] = "namespace App { public class Other { } }",
    };
}
