using System.Text.Json;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.EndToEnd;

/// <summary>
///     <c>fuse outline</c> over a real repository: a file's skeleton with 1-based line numbers, a directory, a glob,
///     a project, the compact type index, the JSON report, and the refusals for an empty scope, an unknown option,
///     an invalid or unmatched pattern, a non-C# file, an unknown project, and a directory past the skeleton cap.
/// </summary>
public class OutlineProcessTests
{
    [Fact]
    public async Task Outline_of_a_file_prints_its_namespace_type_and_members_with_line_numbers()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var result = await FuseProcess.RunAsync(repo.Path, null, "outline", "Lib/Calc.cs");

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("", result.Stderr);
            Assert.Contains("// Lib/Calc.cs", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("namespace Lib;", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("L3: public class Calc", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("L5:   public int Add(int a, int b)", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("L7:   public int Mul(int a, int b)", result.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("a + b", result.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Outline_condenses_doc_summaries_and_attributes()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/Annotated.cs", """
                namespace Lib;

                /// <summary>A documented widget.</summary>
                [System.Obsolete("old")]
                public sealed class Widget
                {
                    /// <summary>The size.</summary>
                    [System.ComponentModel.DefaultValue(1)]
                    public int Size { get; init; }
                }
                """);
            repo.Commit("annotated");

            var result = await FuseProcess.RunAsync(repo.Path, null, "outline", "Lib/Annotated.cs");

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("/// A documented widget.", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("L5: [System.Obsolete(\"old\")] public sealed class Widget", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("/// The size.", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("L9:   [System.ComponentModel.DefaultValue(1)] public int Size { get; init; }", result.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Outline_of_a_directory_and_a_glob_lists_every_csharp_file_sorted()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            repo.Write("Lib/notes.txt", "not C#\n");

            var directory = await FuseProcess.RunAsync(repo.Path, null, "outline", "Lib");
            Assert.Equal(0, directory.ExitCode);
            Assert.Contains("// Lib/Calc.cs", directory.Stdout, StringComparison.Ordinal);
            Assert.Contains("// Lib/Formatter.cs", directory.Stdout, StringComparison.Ordinal);
            Assert.Contains("// Lib/Greeting.cs", directory.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("notes.txt", directory.Stdout, StringComparison.Ordinal);
            var calc = directory.Stdout.IndexOf("// Lib/Calc.cs", StringComparison.Ordinal);
            var formatter = directory.Stdout.IndexOf("// Lib/Formatter.cs", StringComparison.Ordinal);
            var greeting = directory.Stdout.IndexOf("// Lib/Greeting.cs", StringComparison.Ordinal);
            Assert.True(calc >= 0 && calc < formatter && formatter < greeting, directory.Stdout);

            var glob = await FuseProcess.RunAsync(repo.Path, null, "outline", "Lib/**/*.cs");
            Assert.Equal(0, glob.ExitCode);
            Assert.Contains("// Lib/Calc.cs", glob.Stdout, StringComparison.Ordinal);
            Assert.Contains("// Lib/Greeting.cs", glob.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("// App/", glob.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Outline_of_a_project_by_name_and_by_path_covers_its_sources()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var byName = await FuseProcess.RunAsync(repo.Path, null, "outline", "--project", "Lib");
            Assert.Equal(0, byName.ExitCode);
            Assert.Contains("// Lib/Calc.cs", byName.Stdout, StringComparison.Ordinal);
            Assert.Contains("// Lib/Formatter.cs", byName.Stdout, StringComparison.Ordinal);
            Assert.Contains("// Lib/Greeting.cs", byName.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("// App/", byName.Stdout, StringComparison.Ordinal);

            var byPath = await FuseProcess.RunAsync(repo.Path, null, "outline", "--project", "Lib/Lib.csproj");
            Assert.Equal(0, byPath.ExitCode);
            Assert.Contains("// Lib/Calc.cs", byPath.Stdout, StringComparison.Ordinal);
            Assert.Contains("// Lib/Greeting.cs", byPath.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Types_mode_prints_one_line_per_declared_type_with_its_base_list()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var result = await FuseProcess.RunAsync(repo.Path, null, "outline", "Lib", "--types");

            Assert.Equal(0, result.ExitCode);
            string[] expected =
            [
                "Lib.Calc (class, Lib/Calc.cs:3)",
                "Lib.Formatter (static class, Lib/Formatter.cs:3)",
                "Lib.IGreeter (interface, Lib/Greeting.cs:3)",
                "Lib.Greeter (sealed class, Lib/Greeting.cs:8) : IGreeter",
            ];
            Assert.Equal(string.Join('\n', expected), result.Stdout);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Json_emits_the_structured_outline_report()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var result = await FuseProcess.RunAsync(repo.Path, null, "outline", "Lib/Calc.cs", "--json");

            Assert.Equal(0, result.ExitCode);
            using var document = JsonDocument.Parse(result.Stdout);
            var root = document.RootElement;
            Assert.False(root.GetProperty("typesOnly").GetBoolean());
            Assert.Equal(1, root.GetProperty("fileCount").GetInt32());
            Assert.Equal(1, root.GetProperty("typeCount").GetInt32());
            var file = Assert.Single(root.GetProperty("files").EnumerateArray());
            Assert.Equal("Lib/Calc.cs", file.GetProperty("path").GetString());
            Assert.Equal("Lib", file.GetProperty("namespace").GetString());
            var declaration = Assert.Single(file.GetProperty("declarations").EnumerateArray());
            Assert.Equal("class", declaration.GetProperty("kind").GetString());
            Assert.Equal("public class Calc", declaration.GetProperty("signature").GetString());
            Assert.Equal(3, declaration.GetProperty("line").GetInt32());
            Assert.Equal(2, declaration.GetProperty("members").GetArrayLength());
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task An_empty_scope_an_unknown_option_and_an_invalid_or_unmatched_pattern_are_refused()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var empty = await FuseProcess.RunAsync(repo.Path, null, "outline");
            Assert.Equal(2, empty.ExitCode);
            Assert.Equal("", empty.Stdout);
            Assert.Contains("usage: fuse outline <paths...> [--project <name-or-path>] [--types] [--json]", empty.Stderr, StringComparison.Ordinal);

            var bogus = await FuseProcess.RunAsync(repo.Path, null, "outline", "--bogus");
            Assert.Equal(2, bogus.ExitCode);
            Assert.Contains("'--bogus' is not a fuse outline option", bogus.Stderr, StringComparison.Ordinal);

            var invalid = await FuseProcess.RunAsync(repo.Path, null, "outline", "Lib/**bad/*.cs");
            Assert.Equal(2, invalid.ExitCode);
            Assert.Contains("is not a valid path pattern", invalid.Stderr, StringComparison.Ordinal);

            var unmatched = await FuseProcess.RunAsync(repo.Path, null, "outline", "Missing/**/*.cs");
            Assert.Equal(2, unmatched.ExitCode);
            Assert.Equal("", unmatched.Stdout);
            Assert.Contains("\"Missing/**/*.cs\" named in the outline matches no C# file", unmatched.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task A_non_csharp_file_and_an_unknown_project_are_refused()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var nonCSharp = await FuseProcess.RunAsync(repo.Path, null, "outline", "Fixture.slnx");
            Assert.Equal(2, nonCSharp.ExitCode);
            Assert.Contains("none of the files named in the outline is a C# file in this repository: Fixture.slnx", nonCSharp.Stderr, StringComparison.Ordinal);

            var project = await FuseProcess.RunAsync(repo.Path, null, "outline", "--project", "Missing");
            Assert.Equal(2, project.ExitCode);
            Assert.Contains("outline names no project \"Missing\"", project.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task A_directory_past_the_skeleton_cap_is_refused_and_types_mode_still_covers_it()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            for (var i = 0; i < 201; i++)
                repo.Write($"Many/C{i}.cs", $"namespace Many;\n\npublic class C{i}\n{{\n}}\n");
            repo.Commit("many files");

            var refused = await FuseProcess.RunAsync(repo.Path, null, "outline", "Many");
            Assert.Equal(2, refused.ExitCode);
            Assert.Equal("", refused.Stdout);
            Assert.Contains("outline matches 201 C# files, more than the 200 one outline covers", refused.Stderr, StringComparison.Ordinal);
            Assert.Contains("--types", refused.Stderr, StringComparison.Ordinal);

            var types = await FuseProcess.RunAsync(repo.Path, null, "outline", "Many", "--types");
            Assert.Equal(0, types.ExitCode);
            Assert.Contains("Many.C0 (class, Many/C0.cs:3)", types.Stdout, StringComparison.Ordinal);
            Assert.Contains("Many.C200 (class, Many/C200.cs:3)", types.Stdout, StringComparison.Ordinal);
            Assert.Equal(201, types.Stdout.Split('\n').Length);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }
}
