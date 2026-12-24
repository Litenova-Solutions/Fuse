using System.Globalization;
namespace Fuse.Operations.Swarm;

/// <summary>What <c>fuse swarm verify</c> or <c>fuse swarm land</c> was told: the mode, the plan, the wave filter, the named slices, and in what form to print.</summary>
/// <param name="Mode">Which swarm operation runs.</param>
/// <param name="PlanId">Plan identifier naming the compiled plan in the plan ledger.</param>
/// <param name="Wave">Wave filter for <c>verify</c> (slices in this wave only), or null for every wave. Always null for <c>land</c>.</param>
/// <param name="Apply">True for <c>land --apply</c>: write the landed files to the main working tree under the apply lock.</param>
/// <param name="Json">True for the JSON report instead of text.</param>
/// <param name="NoTests">True for <c>--no-tests</c>: verify with the compile and analyzer gates only, skipping the shadow tests.</param>
/// <param name="SliceIds">The slice ids named by repeatable <c>--slice</c> for <c>verify</c> (those slices only), or null for every completed slice. Always null for <c>land</c>.</param>
internal sealed record SwarmArguments(SwarmArguments.OperationMode Mode, string PlanId, int? Wave, bool Apply, bool Json, bool NoTests = false, IReadOnlyList<string>? SliceIds = null)
{
    /// <summary>Which swarm operation the arguments name.</summary>
    internal enum OperationMode
    {
        /// <summary><c>fuse swarm verify</c>: judge completed slices and record verified or rework per slice.</summary>
        Verify,

        /// <summary><c>fuse swarm land</c>: land the verified green subset on the integration ref, and to the main tree with <c>--apply</c>.</summary>
        Land,
    }

    /// <summary>The usage line printed when the arguments name neither mode.</summary>
    internal const string Usage = "usage: fuse swarm (verify <planId> [--wave <n>] [--slice <id>...] [--no-tests] [--json] | land <planId> [--apply] [--no-tests] [--json])";

    /// <summary>The usage line printed when <c>verify</c> arguments are refused.</summary>
    internal const string VerifyUsage = "usage: fuse swarm verify <planId> [--wave <n>] [--slice <id>...] [--no-tests] [--json]";

    /// <summary>The usage line printed when <c>land</c> arguments are refused.</summary>
    internal const string LandUsage = "usage: fuse swarm land <planId> [--apply] [--no-tests] [--json]";

    /// <summary>The longest plan identifier a swarm command accepts.</summary>
    internal const int MaxPlanIdLength = 64;

    /// <summary>
    ///     Parses <paramref name="args"/>, whose first token names the mode (<c>verify</c> or <c>land</c>). Help tokens are
    ///     dropped: the command prints help before parsing, so one here never reaches a swarm operation. After <c>--</c>
    ///     every token is the plan identifier. Repeatable <c>--slice</c> names the slices <c>verify</c> judges, and is
    ///     refused on <c>land</c> as <c>--wave</c> is. A plan identifier outside the slug shape every compiled plan carries is
    ///     refused, because it also names the plan's pool folder under local state.
    /// </summary>
    /// <param name="args">The tokens after <c>swarm</c>, starting with the mode.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<SwarmArguments> Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || args[0] is not ("verify" or "land"))
            return Refused($"fuse: name verify or land\n{Usage}");
        var mode = args[0] == "verify" ? OperationMode.Verify : OperationMode.Land;
        var usage = mode == OperationMode.Verify ? VerifyUsage : LandUsage;
        string? planId = null;
        int? wave = null;
        var apply = false;
        var json = false;
        var noTests = false;
        var sliceIds = new List<string>();
        var options = true;
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--" && options)
            {
                options = false;
                continue;
            }

            if (!options)
            {
                if (planId is not null)
                    return Refused($"fuse: name one plan id\n{usage}");
                planId = token;
                continue;
            }

            if (token is "--help" or "-h")
                continue;
            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--no-tests")
            {
                noTests = true;
                continue;
            }

            if (token == "--apply" && mode == OperationMode.Land)
            {
                apply = true;
                continue;
            }

            if (token == "--apply")
                return Refused($"fuse: --apply applies to land, not verify\n{usage}");
            if ((token == "--wave" || token.StartsWith("--wave=", StringComparison.Ordinal)) && mode == OperationMode.Verify)
            {
                var refusal = TakeWave(token, args, ref i, usage, out wave);
                if (refusal is not null)
                    return Refused(refusal);
                continue;
            }

            if (token == "--wave" || token.StartsWith("--wave=", StringComparison.Ordinal))
                return Refused($"fuse: --wave applies to verify, not land\n{usage}");
            if ((token == "--slice" || token.StartsWith("--slice=", StringComparison.Ordinal)) && mode == OperationMode.Verify)
            {
                var refusal = TakeSlice(token, args, ref i, usage, out var sliceId);
                if (refusal is not null)
                    return Refused(refusal);
                sliceIds.Add(sliceId!);
                continue;
            }

            if (token == "--slice" || token.StartsWith("--slice=", StringComparison.Ordinal))
                return Refused($"fuse: --slice applies to verify, not land\n{usage}");
            if (token.StartsWith("--", StringComparison.Ordinal))
                return Refused($"fuse: '{token}' is not a fuse swarm {args[0]} option\n{usage}");
            // A single dash starts the plan identifier position, never an option.
            if (planId is not null)
                return Refused($"fuse: name one plan id\n{usage}");
            planId = token;
        }

        if (planId is null)
            return Refused(usage);
        if (!IsValidPlanId(planId))
            return Refused($"fuse: '{planId}' is not a plan id; name the lowercase plan identifier from fuse plan compile\n{usage}");
        return new ParseResult<SwarmArguments>.Parsed(
            new SwarmArguments(mode, planId, wave, apply, json, noTests, sliceIds.Count == 0 ? null : [.. sliceIds]));
    }

    /// <summary>True when <paramref name="planId"/> is a plan slug: lowercase letters, digits, and hyphens, starting with a letter or digit.</summary>
    /// <param name="planId">The identifier as named.</param>
    /// <returns>True when the identifier names a plan folder safely.</returns>
    internal static bool IsValidPlanId(string planId) =>
        planId.Length is > 0 and <= MaxPlanIdLength
        && planId.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
        && planId[0] is not '-';

    /// <summary>The refusal for <paramref name="message"/>.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>The refused parse.</returns>
    private static ParseResult<SwarmArguments> Refused(string message) => new ParseResult<SwarmArguments>.Refused(message);

    /// <summary>The wave <c>--wave</c> takes, from the token after it or after <c>=</c>, or the refusal when it takes none.</summary>
    /// <param name="token">The option token as named.</param>
    /// <param name="args">The tokens being parsed.</param>
    /// <param name="i">The index of <paramref name="token"/>, advanced past a separate value token.</param>
    /// <param name="usage">The usage line the refusal prints.</param>
    /// <param name="wave">The parsed wave when the refusal is null.</param>
    /// <returns>The refusal to print, or null when the wave parses.</returns>
    private static string? TakeWave(string token, string[] args, ref int i, string usage, out int? wave)
    {
        wave = null;
        var text = token.StartsWith("--wave=", StringComparison.Ordinal) ? token["--wave=".Length..] : ++i < args.Length ? args[i] : null;
        if (text is null)
            return $"fuse: --wave takes a wave number\n{usage}";
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
            return $"fuse: --wave takes a wave number of 0 or more, not '{text}'\n{usage}";
        wave = value;
        return null;
    }

    /// <summary>The slice id <c>--slice</c> takes, from the token after it or after <c>=</c>, or the refusal when it takes none.</summary>
    /// <param name="token">The option token as named.</param>
    /// <param name="args">The tokens being parsed.</param>
    /// <param name="i">The index of <paramref name="token"/>, advanced past a separate value token.</param>
    /// <param name="usage">The usage line the refusal prints.</param>
    /// <param name="sliceId">The parsed slice id when the refusal is null.</param>
    /// <returns>The refusal to print, or null when the slice id parses.</returns>
    private static string? TakeSlice(string token, string[] args, ref int i, string usage, out string? sliceId)
    {
        sliceId = null;
        var text = token.StartsWith("--slice=", StringComparison.Ordinal) ? token["--slice=".Length..] : ++i < args.Length ? args[i] : null;
        if (text is null || text.Length == 0)
            return $"fuse: --slice takes a slice id\n{usage}";
        sliceId = text;
        return null;
    }
}
