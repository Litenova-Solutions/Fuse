using Fuse.Tests.Fixtures;
namespace Fuse.Tests.EndToEnd;

/// <summary>
/// Moves files and folders through the real <c>fuse refactor</c> command: namespace rewrites, caller
/// updates, sibling usings, refusals, adjust-namespaces, and judging the applied diff with
/// <c>fuse judge --combine</c>.
/// </summary>
public class RefactorMoveProcessTests
{
    [Fact]
    public async Task Move_of_a_single_file_to_a_directory_rewrites_its_namespace_and_its_callers()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Formatter.cs", "--to", "Lib/Formatting");
            Assert.Equal(0, preview.ExitCode);
            Assert.Contains("move: Lib/Formatter.cs -> Lib/Formatting/Formatter.cs", preview.Stdout, StringComparison.Ordinal);
            Assert.Contains("plan: clean", preview.Stdout, StringComparison.Ordinal);

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Formatter.cs", "--to", "Lib/Formatting", "--apply");
            Assert.Equal(0, applied.ExitCode);
            Assert.Contains("fuse refactor (applied)", applied.Stdout, StringComparison.Ordinal);
            Assert.False(File.Exists(repo.Full("Lib/Formatter.cs")));
            Assert.Contains("namespace Lib.Formatting;", repo.Read("Lib/Formatting/Formatter.cs"), StringComparison.Ordinal);
            Assert.Contains("Lib.Formatting.Formatter.Format", repo.Read("App/Report.cs"), StringComparison.Ordinal);

            var check = await FuseProcess.RunAsync(repo.Path, null, "check");
            Assert.Equal(0, check.ExitCode);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_of_a_single_file_to_a_file_path_preserves_block_scoped_style()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/Legacy/Thing.cs", "namespace Lib.Legacy {\npublic sealed class Thing { }\n}\n");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Legacy/Thing.cs", "--to", "Lib/Modern/Thing.cs", "--apply");
            Assert.Equal(0, applied.ExitCode);
            Assert.False(File.Exists(repo.Full("Lib/Legacy/Thing.cs")));
            Assert.Contains("namespace Lib.Modern {", repo.Read("Lib/Modern/Thing.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_with_no_namespace_keeps_the_declared_namespace_and_the_callers()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Formatter.cs", "--to", "Lib/Formatting", "--no-namespace", "--apply");
            Assert.Equal(0, applied.ExitCode);
            Assert.Contains("namespace Lib;", repo.Read("Lib/Formatting/Formatter.cs"), StringComparison.Ordinal);
            Assert.Contains("Lib.Formatter.Format", repo.Read("App/Report.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_of_multiple_files_to_a_directory_rewrites_each_namespace()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Calc.cs", "Lib/Formatter.cs", "--to", "Lib/Core", "--apply");
            Assert.Equal(0, applied.ExitCode);
            Assert.Contains("namespace Lib.Core;", repo.Read("Lib/Core/Calc.cs"), StringComparison.Ordinal);
            Assert.Contains("namespace Lib.Core;", repo.Read("Lib/Core/Formatter.cs"), StringComparison.Ordinal);
            Assert.Contains("Lib.Core.Calc", repo.Read("App/Program.cs"), StringComparison.Ordinal);
            Assert.Contains("Lib.Core.Formatter", repo.Read("App/Report.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_of_a_folder_preserves_the_nested_layout()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/Features/Top.cs", "namespace Lib.Features;\npublic sealed class Top { }\n");
            repo.Write("Lib/Features/Sub/Nested.cs", "namespace Lib.Features.Sub;\npublic sealed class Nested { }\n");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Features", "--to", "Lib/Core", "--apply");
            Assert.Equal(0, applied.ExitCode);
            Assert.False(File.Exists(repo.Full("Lib/Features/Top.cs")));
            Assert.False(File.Exists(repo.Full("Lib/Features/Sub/Nested.cs")));
            Assert.Contains("namespace Lib.Core;", repo.Read("Lib/Core/Top.cs"), StringComparison.Ordinal);
            Assert.Contains("namespace Lib.Core.Sub;", repo.Read("Lib/Core/Sub/Nested.cs"), StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_adds_a_sibling_using_when_the_moved_file_keeps_an_unqualified_reference()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/Sub/Config.cs", "namespace Lib.Sub;\npublic sealed class Config { }\n");
            repo.Write("Lib/Sub/Widget.cs", "namespace Lib.Sub;\npublic sealed class Widget { public Config? Settings; }\n");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Sub/Widget.cs", "--to", "Lib/Models", "--apply");
            Assert.Equal(0, applied.ExitCode);
            var moved = repo.Read("Lib/Models/Widget.cs");
            Assert.Contains("namespace Lib.Models;", moved, StringComparison.Ordinal);
            Assert.Contains("using Lib.Sub;", moved, StringComparison.Ordinal);
            Assert.Contains("Config? Settings", moved, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_rewrites_qualified_static_alias_and_cref_references_and_prunes_the_old_using()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write(
                "App/Consumer.cs",
                "using Lib;\nusing static Lib.Formatter;\nusing Alias = Lib.Formatter;\nnamespace App;\n/// <see cref=\"Lib.Formatter\"/>\npublic static class Consumer\n{\n    public static string Run(int value) => Format(value) + Alias.Format(value) + Lib.Formatter.Format(value) + typeof(Lib.Formatter).Name + nameof(Lib.Formatter);\n}\n");

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Formatter.cs", "--to", "Lib/Formatting", "--apply");
            Assert.Equal(0, applied.ExitCode);
            var consumer = repo.Read("App/Consumer.cs");
            Assert.Contains("using static Lib.Formatting.Formatter;", consumer, StringComparison.Ordinal);
            Assert.Contains("using Alias = Lib.Formatting.Formatter;", consumer, StringComparison.Ordinal);
            Assert.Contains("<see cref=\"Lib.Formatting.Formatter\"/>", consumer, StringComparison.Ordinal);
            Assert.Contains("Lib.Formatting.Formatter.Format(value)", consumer, StringComparison.Ordinal);
            Assert.Contains("typeof(Lib.Formatting.Formatter).Name", consumer, StringComparison.Ordinal);
            Assert.Contains("nameof(Lib.Formatting.Formatter)", consumer, StringComparison.Ordinal);
            Assert.DoesNotContain("using Lib;", consumer, StringComparison.Ordinal);

            var check = await FuseProcess.RunAsync(repo.Path, null, "check");
            Assert.Equal(0, check.ExitCode);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_onto_an_existing_file_and_outside_the_repository_is_refused()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var ontoExisting = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Calc.cs", "--to", "Lib/Formatter.cs");
            Assert.Equal(1, ontoExisting.ExitCode);
            Assert.Contains("DestinationExists", ontoExisting.Stdout, StringComparison.Ordinal);
            Assert.Contains("plan: not clean", ontoExisting.Stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(repo.Full("Lib/Calc.cs")));

            var outside = Path.Combine(Path.GetTempPath(), "fuse-outside-" + Guid.NewGuid().ToString("N") + ".cs");
            var outsideResult = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Calc.cs", "--to", outside);
            Assert.Equal(1, outsideResult.ExitCode);
            Assert.Contains("OutOfRepository", outsideResult.Stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(repo.Full("Lib/Calc.cs")));
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_into_a_project_without_a_consumer_reference_is_refused_as_a_missing_project_reference()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Calc.cs", "--to", "App/Core/Calc.cs");
            Assert.Equal(1, preview.ExitCode);
            Assert.Contains("MissingProjectReference", preview.Stdout, StringComparison.Ordinal);
            Assert.Contains("ProjectReference", preview.Stdout, StringComparison.Ordinal);

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Calc.cs", "--to", "App/Core/Calc.cs", "--apply");
            Assert.Equal(1, applied.ExitCode);
            Assert.True(File.Exists(repo.Full("Lib/Calc.cs")));
            Assert.False(File.Exists(repo.Full("App/Core/Calc.cs")));
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_that_would_make_a_reference_ambiguous_is_a_conflict_not_a_broken_build()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget { }\n");
            repo.Write("Lib/Other.cs", "namespace Other;\npublic sealed class Gadget { }\n");
            repo.Write("Lib/Store/Gadget.cs", "namespace Lib.Store;\npublic sealed class Gadget { }\n");
            repo.Write("Lib/Consumer.cs", "using Lib;\nusing Other;\nnamespace Lib;\npublic sealed class Consumer { public Widget? Held; public Gadget? Tool; }\n");

            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Widget.cs", "--to", "Lib/Store");
            Assert.Equal(1, preview.ExitCode);
            Assert.Contains("AmbiguousUsing", preview.Stdout, StringComparison.Ordinal);
            Assert.Contains("ambiguous", preview.Stdout, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(repo.Full("Lib/Widget.cs")));
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Adjust_namespaces_rewrites_a_mismatched_namespace_and_its_callers()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("App/Features/Order.cs", "namespace Wrong;\npublic sealed class Order { }\n");
            repo.Write("App/Features/OrderUser.cs", "using Wrong;\nnamespace App.Features;\npublic static class OrderUser { public static Order? Current; }\n");
            repo.Write("App/CheckOrder.cs", "namespace App;\npublic static class CheckOrder { public static Wrong.Order? Current; }\n");

            var preview = await FuseProcess.RunAsync(repo.Path, null, "refactor", "adjust-namespaces", "App/Features");
            Assert.Equal(0, preview.ExitCode);
            Assert.Contains("App/Features/Order.cs", preview.Stdout, StringComparison.Ordinal);

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "adjust-namespaces", "App/Features", "--apply");
            Assert.Equal(0, applied.ExitCode);
            Assert.Contains("namespace App.Features;", repo.Read("App/Features/Order.cs"), StringComparison.Ordinal);
            var user = repo.Read("App/Features/OrderUser.cs");
            Assert.DoesNotContain("using Wrong;", user, StringComparison.Ordinal);
            Assert.Contains("Order? Current", user, StringComparison.Ordinal);
            Assert.Contains("App.Features.Order? Current", repo.Read("App/CheckOrder.cs"), StringComparison.Ordinal);

            var check = await FuseProcess.RunAsync(repo.Path, null, "check");
            Assert.Equal(0, check.ExitCode);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Move_diff_uses_rename_headers_and_judge_combines_the_applied_worktree()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var diff = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Formatter.cs", "--to", "Lib/Formatting", "--diff");
            Assert.Equal(0, diff.ExitCode);
            Assert.Contains("rename from ", diff.Stdout, StringComparison.Ordinal);
            Assert.Contains("rename to ", diff.Stdout, StringComparison.Ordinal);

            var patchPath = Path.Combine(Path.GetTempPath(), "fuse-move-diff-" + Guid.NewGuid().ToString("N") + ".patch");
            try
            {
                File.WriteAllText(patchPath, diff.Stdout);
                var judged = await FuseProcess.RunAsync(repo.Path, null, "judge", "--combine", patchPath);
                Assert.Equal(0, judged.ExitCode);
                Assert.Contains("fuse judge (combine)", judged.Stdout, StringComparison.Ordinal);
            }
            finally
            {
                if (File.Exists(patchPath))
                    File.Delete(patchPath);
            }

            var applied = await FuseProcess.RunAsync(repo.Path, null, "refactor", "move", "Lib/Formatter.cs", "--to", "Lib/Formatting", "--apply");
            Assert.Equal(0, applied.ExitCode);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }
}
