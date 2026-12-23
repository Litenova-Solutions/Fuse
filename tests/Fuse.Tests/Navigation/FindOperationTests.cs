using Fuse.Engine.Routing;
using Fuse.Failures;
using Fuse.Operations;
using Fuse.Operations.Navigation;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Navigation;

/// <summary>
///     Covers <c>fuse find</c>: argument parsing and its refusals, and the syntax-only search that returns exact,
///     wildcard, derived, project-filtered, capped, and member matches from a working tree that never needs a semantic
///     compilation, including a file that holds syntax errors.
/// </summary>
public class FindOperationTests
{
    private const string ProjectFile = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        """;

    private static IReadOnlyDictionary<string, string> RepoFiles => new Dictionary<string, string>
    {
        [".gitignore"] = "bin/\nobj/\n",
        ["Repo/Repo.csproj"] = ProjectFile,
        ["Repo/Domain.cs"] = """
            namespace Repo;

            public interface IRepository
            {
            }

            public class UserRepository : IRepository
            {
            }

            public class OrderRepository : IRepository
            {
            }
            """,
        ["Repo/ScopeOwner.cs"] = """
            namespace Repo;

            public class ScopeOwner
            {
                public void AddUser()
                {
                }

                public void AddOrder()
                {
                }
            }
            """,
        ["Repo/Broken.cs"] = """
            namespace Repo;

            public class BrokenThing
            {
                public void Oops(
            }
            """,
        ["Other/Other.csproj"] = ProjectFile,
        ["Other/OtherDomain.cs"] = """
            namespace Other;

            public class OtherRepository : Repo.IRepository
            {
            }
            """,
    };

    [Fact]
    public void Parse_accepts_a_query_alone_with_defaults()
    {
        var arguments = Parsed(FindArguments.Parse(["ScopeOwner"]));

        Assert.Equal("ScopeOwner", arguments.Query);
        Assert.Null(arguments.Derived);
        Assert.Null(arguments.Project);
        Assert.False(arguments.TypesOnly);
        Assert.Equal(FindArguments.DefaultMax, arguments.Max);
        Assert.False(arguments.Json);
    }

    [Fact]
    public void Parse_accepts_a_derived_base_type_alone()
    {
        var arguments = Parsed(FindArguments.Parse(["--derived", "IRepository"]));

        Assert.Null(arguments.Query);
        Assert.Equal("IRepository", arguments.Derived);
    }

    [Fact]
    public void Parse_accepts_a_query_with_a_derived_base_type_and_every_option()
    {
        var arguments = Parsed(FindArguments.Parse(["Order", "--derived=IRepository", "--project", "Repo", "--types", "--max", "5", "--json"]));

        Assert.Equal("Order", arguments.Query);
        Assert.Equal("IRepository", arguments.Derived);
        Assert.Equal("Repo", arguments.Project);
        Assert.True(arguments.TypesOnly);
        Assert.Equal(5, arguments.Max);
        Assert.True(arguments.Json);
    }

    [Fact]
    public void Parse_refuses_a_request_with_neither_a_query_nor_a_derived_base_type()
    {
        var refused = Assert.IsType<ParseResult<FindArguments>.Refused>(FindArguments.Parse([]));

        Assert.Equal(FindArguments.Usage, refused.Message);
    }

    [Fact]
    public void Parse_refuses_a_max_outside_its_bounds_and_a_missing_option_value()
    {
        Assert.IsType<ParseResult<FindArguments>.Refused>(FindArguments.Parse(["Order", "--max", "0"]));
        Assert.IsType<ParseResult<FindArguments>.Refused>(FindArguments.Parse(["Order", "--max", "501"]));
        Assert.IsType<ParseResult<FindArguments>.Refused>(FindArguments.Parse(["Order", "--max", "abc"]));
        Assert.IsType<ParseResult<FindArguments>.Refused>(FindArguments.Parse(["Order", "--derived"]));
        Assert.IsType<ParseResult<FindArguments>.Refused>(FindArguments.Parse(["--project"]));
    }

    [Fact]
    public async Task Exact_type_name_returns_its_declaration_with_its_line_and_project()
    {
        await using var engine = await StartAsync();

        var report = await FindAsync(engine, "ScopeOwner");

        var match = Assert.Single(report.Matches);
        Assert.Equal("ScopeOwner", match.Symbol);
        Assert.Equal("type", match.Kind);
        Assert.Equal("Repo/ScopeOwner.cs", match.Path);
        Assert.Equal(LineOf(engine.Repo, "Repo/ScopeOwner.cs", "public class ScopeOwner"), match.Line);
        Assert.Equal("Repo", match.Project);
        Assert.Empty(match.BaseTypes);
    }

    [Fact]
    public async Task Wildcard_matches_every_type_name_that_ends_with_the_pattern()
    {
        await using var engine = await StartAsync();

        var report = await FindAsync(engine, "*Repository");

        var symbols = report.Matches.Select(match => match.Symbol).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("UserRepository", symbols);
        Assert.Contains("OrderRepository", symbols);
        Assert.Contains("OtherRepository", symbols);
        Assert.All(report.Matches, match => Assert.Equal("type", match.Kind));
        Assert.All(report.Matches, match => Assert.EndsWith("Repository", match.Symbol, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Derived_base_type_returns_the_declared_subtypes()
    {
        await using var engine = await StartAsync();

        var report = await FindAsync(engine, query: null, derived: "IRepository");

        var symbols = report.Matches.Select(match => match.Symbol).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("UserRepository", symbols);
        Assert.Contains("OrderRepository", symbols);
        Assert.Contains("OtherRepository", symbols);
        Assert.DoesNotContain("IRepository", symbols);
        Assert.All(report.Matches, match => Assert.Equal("derived", match.Kind));
        Assert.All(report.Matches, match => Assert.Contains("IRepository", match.BaseTypes));
    }

    [Fact]
    public async Task Project_filter_restricts_matches_to_the_named_project()
    {
        await using var engine = await StartAsync();

        var report = await FindAsync(engine, query: null, derived: "IRepository", project: "Repo");

        Assert.DoesNotContain(report.Matches, match => match.Symbol == "OtherRepository");
        Assert.All(report.Matches, match => Assert.Equal("Repo", match.Project));
    }

    [Fact]
    public async Task Max_caps_the_shown_matches_but_total_counts_every_match()
    {
        await using var engine = await StartAsync();

        var report = await FindAsync(engine, "Add", max: 1);

        Assert.Single(report.Matches);
        Assert.StartsWith("Add", report.Matches[0].Symbol, StringComparison.Ordinal);
        Assert.True(report.TotalCount > 1, "there are more than one member matching Add");
    }

    [Fact]
    public async Task Member_occurrence_matches_unless_types_only_is_set()
    {
        await using var engine = await StartAsync();

        var tokens = await FindAsync(engine, "AddUser");
        var member = Assert.Single(tokens.Matches);
        Assert.Equal("AddUser", member.Symbol);
        Assert.Equal("token", member.Kind);

        var types = await FindAsync(engine, "AddUser", typesOnly: true);
        Assert.Empty(types.Matches);
        Assert.Equal(0, types.TotalCount);
    }

    [Fact]
    public async Task Find_answers_from_a_file_with_syntax_errors_without_a_compilation()
    {
        await using var engine = await StartAsync();

        var report = await FindAsync(engine, "BrokenThing");

        var match = Assert.Single(report.Matches);
        Assert.Equal("BrokenThing", match.Symbol);
        Assert.Equal("Repo/Broken.cs", match.Path);
    }

    [Fact]
    public async Task A_request_with_neither_a_query_nor_a_derived_base_type_is_refused_by_the_engine()
    {
        await using var engine = await StartAsync();
        var route = new NavigationRoute(engine.Workspace, engine.Checker.TokenIndex);

        var response = await route.FindAsync(
            new EngineRequest.Find(new FindRequest()),
            PhaseTimes.None,
            TestContext.Current.CancellationToken);

        var unanswered = Assert.IsType<EngineResponse.Unanswered>(response);
        Assert.Equal(ErrorCode.InvalidPath, unanswered.Code);
    }

    [Fact]
    public void Renderer_prints_the_count_header_and_one_scannable_line_per_match()
    {
        var report = new FindReport(
            TotalCount: 2,
            Matches:
            [
                new FindReport.FindMatch("UserRepository", "derived", "Repo/Domain.cs", 7, "Repo", ["IRepository"]),
                new FindReport.FindMatch("ScopeOwner", "type", "Repo/ScopeOwner.cs", 3, "Repo", []),
            ],
            ElapsedMs: 4);

        var result = FindRenderer.Render(report, json: false);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Equal(
            "find: 2 of 2 matches (4ms)\nRepo/Domain.cs:7 [derived] UserRepository (IRepository)\nRepo/ScopeOwner.cs:3 [type] ScopeOwner",
            result.Text);
    }

    /// <summary>The parsed arguments, or a failed assertion naming the refusal.</summary>
    /// <param name="parsed">The parse result.</param>
    /// <returns>The parsed arguments.</returns>
    private static FindArguments Parsed(ParseResult<FindArguments> parsed) =>
        Assert.IsType<ParseResult<FindArguments>.Parsed>(parsed).Value;

    /// <summary>Starts an in-process engine over the focused find repository.</summary>
    /// <returns>The started engine.</returns>
    private static Task<InProcessEngine> StartAsync() => InProcessEngine.StartAsync(FixtureRepo.CreateEmpty(RepoFiles));

    /// <summary>Runs a find request through the navigation route and returns its report.</summary>
    /// <param name="engine">The engine to search.</param>
    /// <param name="query">The query, or null.</param>
    /// <param name="derived">The derived base type, or null.</param>
    /// <param name="project">The project filter, or null.</param>
    /// <param name="typesOnly">True to skip member matches.</param>
    /// <param name="max">The match cap.</param>
    /// <returns>The answered report.</returns>
    private static async Task<FindReport> FindAsync(InProcessEngine engine, string? query, string? derived = null, string? project = null, bool typesOnly = false, int max = 50)
    {
        var route = new NavigationRoute(engine.Workspace, engine.Checker.TokenIndex);
        var response = await route.FindAsync(
            new EngineRequest.Find(new FindRequest(query, derived, project, typesOnly, max)),
            PhaseTimes.None,
            TestContext.Current.CancellationToken);
        return Assert.IsType<EngineResponse.FindAnswered>(response).Report;
    }

    /// <summary>The 1-based line number of the first line holding <paramref name="fragment"/> in <paramref name="relative"/>.</summary>
    /// <param name="repo">The repository holding the file.</param>
    /// <param name="relative">The repository-relative file path.</param>
    /// <param name="fragment">The text the first matching line holds.</param>
    /// <returns>The 1-based line number.</returns>
    private static int LineOf(FixtureRepo repo, string relative, string fragment)
    {
        var lines = repo.Read(relative).Split('\n');
        return Array.FindIndex(lines, line => line.Contains(fragment, StringComparison.Ordinal)) + 1;
    }
}
