using System.Globalization;
using Fuse.Identity;
namespace Fuse.Operations.Build;

/// <summary>What <c>fuse build</c> was told: the arguments for <c>dotnet build</c> and Fuse's own.</summary>
/// <param name="Passthrough">The arguments for <c>dotnet build</c>, unchanged.</param>
/// <param name="MaxErrors">How many errors to show.</param>
/// <param name="Json">True for one JSON object per diagnostic instead of text.</param>
/// <param name="ListWarnings">True to list the warnings after the errors.</param>
/// <param name="FromRewrite">True when the pre-shell hook rewrote the command, which prints a notice line first.</param>
/// <param name="Changed">True to build only the projects owning files changed since HEAD and their dependents.</param>
/// <param name="ForceMsBuild">True to force a real <c>dotnet build</c> instead of warm Roslyn verification (<c>--msbuild</c>).</param>
internal sealed record BuildArguments(IReadOnlyList<string> Passthrough, ErrorLimit MaxErrors, bool Json, bool ListWarnings, bool FromRewrite, bool Changed, bool ForceMsBuild = false)
{
    /// <summary>The most errors <c>--max-errors</c> takes; past it the count is a typo, and <c>--all-errors</c> shows every error.</summary>
    internal const int MaxErrorsLimit = 100000;

    /// <summary>Fuse's own options: every other token goes to <c>dotnet build</c>, except a near miss of one of these, which is refused. <c>--parallel-artifacts</c> is named here only so its near misses are refused; the token itself stays in the passthrough for <see cref="BuildOperation"/> to strip.</summary>
    private static readonly string[] FuseOptions = ["--max-errors", "--all-errors", "--json", "--warnings", "--changed", "--parallel-artifacts", "--msbuild", "--help"];

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one here
    ///     never reaches a build. After <c>--</c> every token goes to <c>dotnet build</c>, even one that looks like a Fuse
    ///     option.
    /// </summary>
    /// <returns>The arguments, or the usage failure to print when they do not parse.</returns>
    public static ParseResult<BuildArguments> Parse(IReadOnlyList<string> args)
    {
        var passthrough = new List<string>();
        var maxErrors = 0;
        var allErrors = false;
        var json = false;
        var warnings = false;
        var fromRewrite = false;
        var changed = false;
        var forceMsBuild = false;
        var options = true;
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token == "--" && options)
            {
                options = false;
                continue;
            }

            if (!options)
            {
                passthrough.Add(token);
                continue;
            }

            if (token is "--help" or "-h" or "--from-rewrite")
            {
                // The rewrite token is the hook's: it is read here and never forwarded to dotnet.
                fromRewrite |= token == "--from-rewrite";
                continue;
            }

            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--warnings")
            {
                warnings = true;
                continue;
            }

            if (token == "--all-errors")
            {
                allErrors = true;
                continue;
            }

            if (token == "--changed")
            {
                changed = true;
                continue;
            }

            if (token == "--msbuild")
            {
                forceMsBuild = true;
                continue;
            }

            if (token == "--max-errors" || token.StartsWith("--max-errors=", StringComparison.Ordinal))
            {
                var refusal = TakeCount(token, args, ref i, out var count);
                if (refusal is not null)
                    return new ParseResult<BuildArguments>.Refused(refusal);
                maxErrors = count;
                continue;
            }

            if (NearMiss.Suggest(token, FuseOptions) is { } suggestion)
                return new ParseResult<BuildArguments>.Refused($"fuse: '{token}' is not a fuse build option; did you mean '{suggestion}'?");
            passthrough.Add(token);
        }

        if (allErrors && maxErrors > 0)
            return new ParseResult<BuildArguments>.Refused("fuse: --all-errors and --max-errors cannot be combined; choose one");
        ErrorLimit limit = allErrors ? ErrorLimit.All : maxErrors > 0 ? new ErrorLimit.UpTo(maxErrors) : ErrorLimit.Default;
        return new ParseResult<BuildArguments>.Parsed(new BuildArguments(passthrough, limit, json, warnings, fromRewrite, changed, forceMsBuild));
    }

    /// <summary>The options the build runs with: JSON and every error uncap the errors shown, and the invocation flags ride along so <see cref="BuildOperation"/> can route the build without parsing twice.</summary>
    public BuildOptions ToOptions()
    {
        var count = MaxErrors.ToCount();
        return new BuildOptions(Json || count == int.MaxValue ? int.MaxValue : count > 0 ? count : BuildOptions.Default.MaxShown, Json, ListWarnings, ForceMsBuild, FromRewrite);
    }

    /// <summary>The count <c>--max-errors</c> takes, from the token after it or after <c>=</c>, or the refusal to print when it takes none.</summary>
    private static string? TakeCount(string token, IReadOnlyList<string> args, ref int i, out int count)
    {
        count = 0;
        var text = token.StartsWith("--max-errors=", StringComparison.Ordinal) ? token["--max-errors=".Length..] : ++i < args.Count ? args[i] : null;
        if (text is null || text == "0")
            return "fuse: --max-errors takes a count of 1 or more; use --all-errors for every error";
        if (!int.TryParse(text, CultureInfo.InvariantCulture, out count) || count < 1 || count > MaxErrorsLimit)
            return $"fuse: --max-errors takes a count of 1 to {MaxErrorsLimit}, not '{text}'";
        return null;
    }
}
