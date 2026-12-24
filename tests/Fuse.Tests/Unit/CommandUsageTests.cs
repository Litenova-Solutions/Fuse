using Fuse.Cli;
namespace Fuse.Tests.Unit;

/// <summary>
///     The usage text an agent reads: the top-level block lists every command line, and the detailed blocks for
///     <c>find</c> and <c>refs</c> name the options those commands parse.
/// </summary>
public class CommandUsageTests
{
    [Fact]
    public void The_top_level_usage_lists_find_with_its_options()
    {
        Assert.Contains(
            "fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]",
            CommandUsage.Top,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_top_level_refs_line_advertises_callers_and_kind()
    {
        Assert.Contains("fuse refs (--at <path:line:col> | --symbol <name>) [--implementations] [--callers [--depth <n>] | --kind <kind>]", CommandUsage.Top, StringComparison.Ordinal);
        Assert.Contains("fuse path <from-symbol> <to-symbol>", CommandUsage.Top, StringComparison.Ordinal);
    }

    [Fact]
    public void The_find_help_names_the_syntax_index_and_its_options()
    {
        Assert.StartsWith("fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]", CommandUsage.Find, StringComparison.Ordinal);
        foreach (var option in new[] { "--types", "--derived <baseType>", "--project <name>", "--all", "--assets <kind>", "--docs", "--specs", "--sql", "--frontend", "--max <n>", "--json" })
            Assert.Contains(option, CommandUsage.Find, StringComparison.Ordinal);
        Assert.Contains("without compiling", CommandUsage.Find, StringComparison.Ordinal);
    }

    [Fact]
    public void The_refs_help_names_callers_and_kind_as_options()
    {
        Assert.Contains("--callers", CommandUsage.Refs, StringComparison.Ordinal);
        Assert.Contains("--depth <n>", CommandUsage.Refs, StringComparison.Ordinal);
        Assert.Contains("--kind <kind>", CommandUsage.Refs, StringComparison.Ordinal);
        Assert.Contains("--max-depth <n>", CommandUsage.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void The_top_level_usage_lists_the_mcp_server()
    {
        Assert.Contains("fuse mcp", CommandUsage.Top, StringComparison.Ordinal);
        Assert.Contains("fuse_inspect", CommandUsage.Mcp, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_detailed_help_opens_with_a_command_line()
    {
        var helps = new[]
        {
            CommandUsage.Check, CommandUsage.Test, CommandUsage.Build, CommandUsage.Fix, CommandUsage.Gate,
            CommandUsage.Judge, CommandUsage.Brief, CommandUsage.Partition, CommandUsage.Plan, CommandUsage.Swarm,
            CommandUsage.Worktree, CommandUsage.Graph, CommandUsage.Impact, CommandUsage.Outline, CommandUsage.Find,
            CommandUsage.Refs, CommandUsage.Path, CommandUsage.Refactor, CommandUsage.Slim, CommandUsage.Batch, CommandUsage.Stop,
            CommandUsage.Status, CommandUsage.Session, CommandUsage.Init, CommandUsage.Uninit, CommandUsage.Mcp,
            CommandUsage.Engine, CommandUsage.Version,
        };

        foreach (var help in helps)
            Assert.StartsWith("fuse ", help.Split('\n')[0].TrimEnd('\r'), StringComparison.Ordinal);
    }
}
