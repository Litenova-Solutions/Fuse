using Fuse.Engine.Build;
using Fuse.Failures;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

public class VirtualBuildRunnerTests
{
    private static async Task<BuildVerifyReport> VerifyAsync(InProcessEngine engine, string[] projects, bool includeWarnings = false, bool forceMsBuild = false, string? session = null)
    {
        var runner = new VirtualBuildRunner(engine.Workspace);
        var response = await runner.VerifyBuildAsync(
            new EngineRequest.VerifyBuild(new BuildVerifyRequest(projects, Session: session, IncludeWarnings: includeWarnings, ForceMsBuild: forceMsBuild)),
            TestContext.Current.CancellationToken);
        return Assert.IsType<EngineResponse.BuildVerified>(response).Report;
    }

    [Fact]
    public async Task Clean_tree_verifies_virtually()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var report = await VerifyAsync(engine, [engine.Repo.Full("Lib/Lib.csproj")], session: "w3-virtual-build-test");
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.Equal("roslyn-virtual", report.Mode);
        Assert.True(report.Succeeded);
        Assert.Empty(report.Errors);
        Assert.Equal("", report.FallbackReason);
        Assert.False(string.IsNullOrEmpty(report.TreeHash));
        Assert.True(report.UpstreamDeclarationsUnchanged);
    }

    [Fact]
    public async Task Relative_project_path_verifies_and_stamps_the_tree()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "a * b;", "a * b + 1;");
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.True(report.Succeeded);
        Assert.Empty(report.Errors);
        Assert.True(report.TreeFiles >= 1, $"TreeFiles was {report.TreeFiles}");
    }

    [Fact]
    public async Task New_error_in_target_is_reported()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "a * b;", "a * undefinedValue;");
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.False(report.Succeeded);
        var error = Assert.Single(report.Errors);
        Assert.Equal("CS0103", error.Code);
        Assert.Equal("Lib/Calc.cs", error.File);
        Assert.Equal("Lib", error.Project);
        Assert.True(error.Line >= 1 && error.Column >= 1, $"line {error.Line}, column {error.Column}");
    }

    [Fact]
    public async Task Error_in_dependency_is_reported_for_the_dependent_target()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "a * b;", "a * undefinedValue;");
        var report = await VerifyAsync(engine, ["App/App.csproj"]);
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.False(report.Succeeded);
        Assert.Contains(report.Errors, error => error.Code == "CS0103" && error.Project == "Lib");
        Assert.False(report.UpstreamDeclarationsUnchanged);
    }

    [Fact]
    public async Task Upstream_is_unchanged_on_a_clean_tree()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var report = await VerifyAsync(engine, ["App/App.csproj"]);
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.True(report.Succeeded);
        Assert.True(report.UpstreamDeclarationsUnchanged);
    }

    [Fact]
    public async Task Analyzer_error_raised_to_error_is_reported()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Strict/Thing.cs", "public static int Value() => 1;", "public static int Value() => new int[0].Length + 1;");
        var report = await VerifyAsync(engine, ["Strict/Strict.csproj"]);
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.False(report.Succeeded);
        Assert.Contains(report.Errors, error => error.Code == "CA1825" && error.Project == "Strict");
    }

    [Fact]
    public async Task Emit_only_error_is_reported()
    {
        var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".gitignore"] = "bin/\nobj/\n",
            ["App/App.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """,
            ["App/Program.cs"] = """
                namespace EmitOnly;

                public static class Program
                {
                    public static void Main()
                    {
                    }
                }
                """,
        });
        FixtureRepo.Run(repo.Root.Path, "dotnet", "build", "App/App.csproj", "-nologo", "-v:q");
        repo.Write("App/Program.cs", """
            namespace EmitOnly;

            public static class Program
            {
            }
            """);
        await using var engine = await InProcessEngine.StartAsync(repo);
        var report = await VerifyAsync(engine, ["App/App.csproj"]);
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.False(report.Succeeded);
        Assert.Contains(report.Errors, error => error.Code == "CS5001");
    }

    [Fact]
    public async Task Error_in_multi_targeted_project_is_reported_once()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Multi/Shape.cs", "=> count;", "=> count + missing;");
        var report = await VerifyAsync(engine, ["Multi/Multi.csproj"]);
        Assert.True(report.Eligible, report.FallbackReason);
        Assert.False(report.Succeeded);
        Assert.Single(report.Errors, error => error.Code == "CS0103");
        Assert.Single(report.Errors);
    }

    [Fact]
    public async Task Warnings_are_counted_always_and_listed_when_requested()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "public int Mul(int a, int b) => a * b;", "public int Mul(int a, int b)\n    {\n        int unused = 0;\n        return a * b;\n    }");
        var quiet = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.True(quiet.Eligible, quiet.FallbackReason);
        Assert.True(quiet.Succeeded);
        Assert.Empty(quiet.Errors);
        Assert.Empty(quiet.Warnings);
        Assert.True(quiet.WarningCount >= 1, $"WarningCount was {quiet.WarningCount}");
        var listed = await VerifyAsync(engine, ["Lib/Lib.csproj"], includeWarnings: true);
        Assert.True(listed.Succeeded);
        Assert.Contains(listed.Warnings, warning => warning.Code == "CS0219" && warning.Project == "Lib");
        Assert.True(listed.WarningCount >= 1, $"WarningCount was {listed.WarningCount}");
    }

    [Fact]
    public async Task Force_msbuild_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"], forceMsBuild: true);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.False(report.Succeeded);
        Assert.Contains("MSBuild", report.FallbackReason, StringComparison.Ordinal);
        Assert.Empty(report.Errors);
    }

    [Fact]
    public async Task No_projects_named_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var report = await VerifyAsync(engine, []);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("no target projects", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_project_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var report = await VerifyAsync(engine, ["Lib/Missing.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("Lib/Missing.csproj", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Empty_project_string_is_refused_as_an_invalid_path()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var runner = new VirtualBuildRunner(engine.Workspace);
        var response = await runner.VerifyBuildAsync(
            new EngineRequest.VerifyBuild(new BuildVerifyRequest([" "])),
            TestContext.Current.CancellationToken);
        var refused = Assert.IsType<EngineResponse.Unanswered>(response);
        Assert.Equal(ErrorCode.InvalidPath, refused.Code);
    }

    [Fact]
    public async Task Changed_project_file_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Lib.csproj", "<Nullable>enable</Nullable>", "<Nullable>enable</Nullable>\n    <!-- edited -->");
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("Lib/Lib.csproj", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_directory_build_props_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Write("Directory.Build.props", "<Project>\n</Project>\n");
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("Directory.Build.props", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_razor_file_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Write("Lib/Widget.razor", "<p>hello</p>\n");
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("Lib/Widget.razor", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_resx_file_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Write("Lib/Strings.resx", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<root />\n");
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("Lib/Strings.resx", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_additional_file_falls_back()
    {
        var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".gitignore"] = "bin/\nobj/\n",
            ["Lib/Lib.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <AdditionalFiles Include="AnalyzerReleases.Unshipped.md" />
                  </ItemGroup>
                </Project>
                """,
            ["Lib/Calc.cs"] = """
                namespace Lib;

                public static class Calc
                {
                    public static int Add(int a, int b) => a + b;
                }
                """,
            ["Lib/AnalyzerReleases.Unshipped.md"] = "### New Rules\n",
        });
        FixtureRepo.Run(repo.Root.Path, "dotnet", "restore", "Lib/Lib.csproj", "-nologo", "-v:q");
        await using var engine = await InProcessEngine.StartAsync(repo);
        engine.Repo.Write("Lib/AnalyzerReleases.Unshipped.md", "### New Rules\n\nA rule.\n");
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("Lib/AnalyzerReleases.Unshipped.md", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_restore_output_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        File.Delete(engine.Repo.Full("Lib/obj/project.assets.json"));
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("restore", report.FallbackReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Missing_build_output_falls_back()
    {
        await using var engine = await InProcessEngine.StartAsync();
        Directory.Delete(engine.Repo.Full("Lib/bin"), recursive: true);
        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);
        Assert.False(report.Eligible);
        Assert.Equal("fallback", report.Mode);
        Assert.Contains("missing", report.FallbackReason, StringComparison.OrdinalIgnoreCase);
    }
}
