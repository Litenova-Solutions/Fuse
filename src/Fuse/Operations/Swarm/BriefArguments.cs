using System.Globalization;
namespace Fuse.Operations.Swarm;

/// <summary>What <c>fuse brief</c> was told: which paths name the slice, the byte budget of the pack, and in what form to print it.</summary>
/// <param name="Paths">The files, directories, glob patterns, or <c>.csproj</c> projects as named.</param>
/// <param name="BudgetBytes">Maximum output size in bytes, from <see cref="MinBudgetBytes"/> to <see cref="MaxBudgetBytes"/>.</param>
/// <param name="Json">True for the JSON report instead of text.</param>
internal sealed record BriefArguments(IReadOnlyList<string> Paths, int BudgetBytes, bool Json)
{
    /// <summary>The usage line printed when the arguments are refused.</summary>
    internal const string Usage = "usage: fuse brief <paths...> [--budget <bytes>] [--json]";

    /// <summary>The default byte budget when <c>--budget</c> is not named.</summary>
    internal const int DefaultBudgetBytes = 16384;

    /// <summary>The smallest byte budget <c>--budget</c> accepts.</summary>
    internal const int MinBudgetBytes = 2048;

    /// <summary>The largest byte budget <c>--budget</c> accepts.</summary>
    internal const int MaxBudgetBytes = 131072;

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one
    ///     here never reaches a brief. After <c>--</c> every token is a path, even one that looks like an option.
    ///     A <c>--budget</c> outside its range, or one that is not a number, is refused before anything is sent.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<BriefArguments> Parse(string[] args)
    {
        var paths = new List<string>();
        var budget = DefaultBudgetBytes;
        var json = false;
        var options = true;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--" && options)
            {
                options = false;
                continue;
            }

            if (!options)
            {
                paths.Add(token);
                continue;
            }

            if (token is "--help" or "-h")
                continue;
            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--budget" || token.StartsWith("--budget=", StringComparison.Ordinal))
            {
                var value = token.StartsWith("--budget=", StringComparison.Ordinal)
                    ? token["--budget=".Length..]
                    : ++i < args.Length ? args[i] : null;
                if (string.IsNullOrWhiteSpace(value)
                    || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out budget))
                {
                    return new ParseResult<BriefArguments>.Refused(
                        $"fuse: --budget takes a byte count from {MinBudgetBytes} to {MaxBudgetBytes} (default {DefaultBudgetBytes})\n{Usage}");
                }

                if (budget is < MinBudgetBytes or > MaxBudgetBytes)
                {
                    return new ParseResult<BriefArguments>.Refused(
                        $"fuse: --budget {budget} is outside the range {MinBudgetBytes} to {MaxBudgetBytes} bytes\n{Usage}");
                }

                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return new ParseResult<BriefArguments>.Refused($"fuse: '{token}' is not a fuse brief option\n{Usage}");
            // A single dash that is not help starts a path, such as -Notes.cs.
            paths.Add(token);
        }

        if (paths.Count == 0)
            return new ParseResult<BriefArguments>.Refused(Usage);
        return new ParseResult<BriefArguments>.Parsed(new BriefArguments(paths, budget, json));
    }
}
