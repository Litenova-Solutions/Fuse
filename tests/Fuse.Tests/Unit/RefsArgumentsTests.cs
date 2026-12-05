using System.Globalization;
using Fuse.Operations;
using Fuse.Operations.Navigation;
using Fuse.Protocol.Navigation;
namespace Fuse.Tests.Unit;

public class RefsArgumentsTests
{
    private static RefsArguments Parsed(ParseResult<RefsArguments> parsed) =>
        Assert.IsType<ParseResult<RefsArguments>.Parsed>(parsed).Value;

    private static string Refused(ParseResult<RefsArguments> parsed) =>
        Assert.IsType<ParseResult<RefsArguments>.Refused>(parsed).Message;

    [Fact]
    public void A_symbol_target_defaults_to_the_compact_summary_and_100_references()
    {
        var arguments = Parsed(RefsArguments.Parse(["--symbol", "Bank.Account"]));

        var target = Assert.IsType<SymbolTargetSpec.BySymbol>(arguments.Target);
        Assert.Equal("Bank.Account", target.QualifiedName);
        Assert.False(arguments.IncludeImplementations);
        Assert.Equal(100, arguments.MaxReferences);
        Assert.False(arguments.Json);
    }

    [Fact]
    public void A_member_symbol_name_is_kept_as_named()
    {
        var arguments = Parsed(RefsArguments.Parse(["--symbol", "Bank.Account.Deposit"]));

        var target = Assert.IsType<SymbolTargetSpec.BySymbol>(arguments.Target);
        Assert.Equal("Bank.Account.Deposit", target.QualifiedName);
    }

    [Fact]
    public void At_takes_a_repository_path_with_a_1_based_line_and_column()
    {
        var arguments = Parsed(RefsArguments.Parse(["--at", "Lib/Account.cs:42:18"]));

        var target = Assert.IsType<SymbolTargetSpec.AtLocation>(arguments.Target);
        Assert.Equal("Lib/Account.cs", target.Path);
        Assert.Equal(42, target.Line);
        Assert.Equal(18, target.Column);
    }

    [Fact]
    public void At_keeps_a_windows_drive_letter_in_the_path()
    {
        var arguments = Parsed(RefsArguments.Parse(["--at", @"C:\src\Lib\Account.cs:3:9"]));

        var target = Assert.IsType<SymbolTargetSpec.AtLocation>(arguments.Target);
        Assert.Equal(@"C:\src\Lib\Account.cs", target.Path);
        Assert.Equal(3, target.Line);
        Assert.Equal(9, target.Column);
    }

    [Fact]
    public void At_and_max_take_their_values_after_an_equals_sign_too()
    {
        var arguments = Parsed(RefsArguments.Parse(["--at=Lib/Account.cs:1:1", "--max=25"]));

        Assert.IsType<SymbolTargetSpec.AtLocation>(arguments.Target);
        Assert.Equal(25, arguments.MaxReferences);
    }

    [Fact]
    public void Implementations_and_json_are_read()
    {
        var arguments = Parsed(RefsArguments.Parse(["--symbol", "Bank.Account", "--implementations", "--json"]));

        Assert.True(arguments.IncludeImplementations);
        Assert.True(arguments.Json);
    }

    [Fact]
    public void Help_is_dropped_before_parsing()
    {
        var arguments = Parsed(RefsArguments.Parse(["--help", "--symbol", "Bank.Account"]));

        Assert.IsType<SymbolTargetSpec.BySymbol>(arguments.Target);
    }

    [Fact]
    public void No_target_is_refused()
    {
        var message = Refused(RefsArguments.Parse(["--json"]));

        Assert.Equal("fuse: refs takes --at <path:line:col> or --symbol <qualified-name>; give one to name the symbol", message);
    }

    [Fact]
    public void At_and_symbol_together_are_refused()
    {
        var message = Refused(RefsArguments.Parse(["--at", "Lib/Account.cs:1:1", "--symbol", "Bank.Account"]));

        Assert.Equal("fuse: refs takes one target; give --at or --symbol, not both", message);
    }

    [Fact]
    public void A_missing_at_value_is_refused()
    {
        var message = Refused(RefsArguments.Parse(["--at"]));

        Assert.Equal("fuse: --at takes <path:line:col> with a 1-based line and column", message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Lib/Account.cs")]
    [InlineData("Lib/Account.cs:42")]
    [InlineData("Lib/Account.cs:0:18")]
    [InlineData("Lib/Account.cs:42:0")]
    [InlineData("Lib/Account.cs:many:18")]
    [InlineData("Lib/Account.cs:42:many")]
    [InlineData(":42:18")]
    public void An_at_value_without_a_valid_1_based_line_and_column_is_refused(string text)
    {
        var message = Refused(RefsArguments.Parse(["--at", text]));

        Assert.Equal($"fuse: --at takes <path:line:col> with a 1-based line and column, not '{text}'", message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_symbol_name_is_refused(string name)
    {
        var message = Refused(RefsArguments.Parse(["--symbol", name]));

        Assert.Equal("fuse: --symbol takes a qualified type or member name", message);
    }

    [Fact]
    public void A_missing_symbol_value_is_refused()
    {
        var message = Refused(RefsArguments.Parse(["--symbol"]));

        Assert.Equal("fuse: --symbol takes a qualified type or member name", message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10000)]
    public void Max_accepts_the_whole_range(int count)
    {
        var arguments = Parsed(RefsArguments.Parse(["--symbol", "Bank.Account", "--max", count.ToString(CultureInfo.InvariantCulture)]));

        Assert.Equal(count, arguments.MaxReferences);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("10001")]
    [InlineData("many")]
    public void Max_outside_1_to_10000_is_refused(string count)
    {
        var message = Refused(RefsArguments.Parse(["--symbol", "Bank.Account", "--max", count]));

        Assert.Equal($"fuse: --max takes a count of 1 to 10000, not '{count}'", message);
    }

    [Fact]
    public void A_missing_max_value_is_refused()
    {
        var message = Refused(RefsArguments.Parse(["--symbol", "Bank.Account", "--max"]));

        Assert.Equal("fuse: --max takes a count of 1 to 10000", message);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--warnings")]
    public void An_unknown_option_is_refused(string token)
    {
        var message = Refused(RefsArguments.Parse(["--symbol", "Bank.Account", token]));

        Assert.Equal($"fuse: refs takes (--at <path:line:col> | --symbol <qualified-name>) [--implementations] [--max <n>] [--json]; '{token}' is not one", message);
    }

    [Fact]
    public void A_path_without_an_option_is_refused()
    {
        var message = Refused(RefsArguments.Parse(["Lib/Account.cs"]));

        Assert.Equal("fuse: refs takes no paths; 'Lib/Account.cs' is not one", message);
    }
}
