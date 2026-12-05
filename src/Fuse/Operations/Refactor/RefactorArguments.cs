using System.Diagnostics;
using System.Globalization;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
namespace Fuse.Operations.Refactor;

/// <summary>
///     What <c>fuse refactor</c> was told: the operation to plan, and the flags every operation shares. A batch names
///     a manifest file, or reads one from standard input when it names none.
/// </summary>
/// <param name="Operation">The operation the command line named, with its targets and its own options.</param>
/// <param name="Diff">True to ask the engine for a unified diff of the plan.</param>
/// <param name="Apply">True to write the plan to the working tree instead of previewing it.</param>
/// <param name="AllowErrors">True to apply a plan that introduced compiler errors, when it holds no conflicts.</param>
/// <param name="Json">True for the plan's JSON object instead of text.</param>
internal sealed record RefactorArguments(RefactorArguments.Command Operation, bool Diff, bool Apply, bool AllowErrors, bool Json)
{
    /// <summary>The most operations one batch runs; a larger manifest is refused before the engine reads it.</summary>
    internal const int MaxBatchOperations = 250;

    private const string RenameUsage = "fuse refactor rename (--at <path:line:col> | --symbol <name> | --file <path>) --to <new-name> [--keep-file-name] [--overloads] [--in-comments] [--diff] [--apply] [--allow-errors] [--json]";

    private const string MoveUsage = "fuse refactor move <source-path...> --to <dest-path> [--no-namespace] [--diff] [--apply] [--allow-errors] [--json]";

    private const string AdjustNamespacesUsage = "fuse refactor adjust-namespaces <path...> [--diff] [--apply] [--allow-errors] [--json]";

    private const string FixUsingsUsage = "fuse refactor fix-usings <path...> [--diff] [--apply] [--allow-errors] [--json]";

    private const string BatchUsage = "fuse refactor batch [--file <manifest.json>] [--diff] [--apply] [--allow-errors] [--json]";

    /// <summary>The usage block printed when the command line does not parse.</summary>
    internal const string Usage = $"usage: {RenameUsage}\n       {MoveUsage}\n       {AdjustNamespacesUsage}\n       {FixUsingsUsage}\n       {BatchUsage}";

    /// <summary>One refactor operation as the command line names it, with its own targets and options.</summary>
    internal abstract record Command
    {
        private Command()
        {
        }

        /// <summary>Renames a symbol, and the file declaring it unless <paramref name="KeepFileName"/> is set.</summary>
        /// <param name="Target">The symbol addressed by location, qualified name, or declaring file.</param>
        /// <param name="NewName">The new name, which the engine checks is a valid identifier that differs from the old name.</param>
        /// <param name="KeepFileName">True to keep the declaring file's name when it matches the old type name.</param>
        /// <param name="RenameOverloads">True to rename every overload of the symbol.</param>
        /// <param name="RenameInComments">True to rename the name in comments too.</param>
        public sealed record Rename(SymbolTargetSpec Target, string NewName, bool KeepFileName = false, bool RenameOverloads = false, bool RenameInComments = false) : Command;

        /// <summary>Moves files or folders and updates the namespaces and references that name them.</summary>
        /// <param name="Sources">The files or folders to move, as named.</param>
        /// <param name="Destination">The destination file or directory, as named.</param>
        /// <param name="UpdateNamespace">True to rewrite the moved files' namespaces to the destination's, false for <c>--no-namespace</c>.</param>
        public sealed record Move(IReadOnlyList<string> Sources, string Destination, bool UpdateNamespace = true) : Command;

        /// <summary>Reconciles namespace declarations and references under the named paths.</summary>
        /// <param name="Paths">The files, directories, or glob patterns to adjust.</param>
        public sealed record AdjustNamespaces(IReadOnlyList<string> Paths) : Command;

        /// <summary>Adds missing usings and removes unused ones under the named paths.</summary>
        /// <param name="Paths">The files, directories, or glob patterns to fix.</param>
        public sealed record FixUsings(IReadOnlyList<string> Paths) : Command;

        /// <summary>Runs an ordered manifest of operations as one transaction.</summary>
        /// <param name="ManifestFile">The manifest to read, or null to read standard input.</param>
        public sealed record Batch(string? ManifestFile) : Command;
    }

    /// <summary>
    ///     Parses <paramref name="args"/>, the tokens after <c>fuse refactor</c>. Help tokens are dropped: the command
    ///     prints help before parsing, so one here never reaches an operation. After <c>--</c> every token is a path.
    /// </summary>
    /// <param name="args">The command line after <c>fuse refactor</c>.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<RefactorArguments> Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var first = 0;
        while (first < args.Length && IsHelp(args[first]))
            first++;
        if (first >= args.Length)
            return Refused(Usage);
        var name = args[first];
        if (!IsCommand(name))
            return Refused($"fuse: refactor takes rename, move, adjust-namespaces, fix-usings or batch, not '{name}'\n{Usage}");

        SymbolTargetSpec? target = null;
        string? to = null;
        string? manifestFile = null;
        var paths = new List<string>();
        var keepFileName = false;
        var renameOverloads = false;
        var renameInComments = false;
        var updateNamespace = true;
        var diff = false;
        var apply = false;
        var allowErrors = false;
        var json = false;
        var options = true;

        for (var i = first + 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--" && options)
            {
                options = false;
                continue;
            }

            if (!options)
            {
                if (name is "rename" or "batch")
                    return Refused(NoPaths(name, token));
                paths.Add(token);
                continue;
            }

            if (IsHelp(token))
                continue;
            if (token == "--diff")
            {
                diff = true;
                continue;
            }

            if (token == "--apply")
            {
                apply = true;
                continue;
            }

            if (token == "--allow-errors")
            {
                allowErrors = true;
                continue;
            }

            if (token == "--json")
            {
                json = true;
                continue;
            }

            if ((name is "rename" or "move") && IsOption(token, "--to"))
            {
                var value = TakeValue(token, "--to", args, ref i);
                if (string.IsNullOrWhiteSpace(value))
                    return Refused($"fuse: --to takes the new name or destination\n{Line(name)}");
                if (to is not null)
                    return Refused("fuse: --to is given more than once; name it once");
                to = value;
                continue;
            }

            if (name == "rename")
            {
                if (token == "--keep-file-name")
                {
                    keepFileName = true;
                    continue;
                }

                if (token == "--overloads")
                {
                    renameOverloads = true;
                    continue;
                }

                if (token == "--in-comments")
                {
                    renameInComments = true;
                    continue;
                }

                if (IsOption(token, "--at"))
                {
                    var value = TakeValue(token, "--at", args, ref i);
                    if (value is null)
                        return Refused($"fuse: --at takes <path:line:col> with a 1-based line and column\n{RenameUsage}");
                    var refusal = ReadAt(value, out var location);
                    if (refusal is not null)
                        return Refused(refusal);
                    if (target is not null)
                        return Refused("fuse: rename takes one target; give --at, --symbol or --file once");
                    target = location;
                    continue;
                }

                if (IsOption(token, "--symbol"))
                {
                    var value = TakeValue(token, "--symbol", args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                        return Refused($"fuse: --symbol takes a qualified type or member name\n{RenameUsage}");
                    if (target is not null)
                        return Refused("fuse: rename takes one target; give --at, --symbol or --file once");
                    target = new SymbolTargetSpec.BySymbol(value);
                    continue;
                }

                if (IsOption(token, "--file"))
                {
                    var value = TakeValue(token, "--file", args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                        return Refused($"fuse: --file takes the path of a file declaring one type\n{RenameUsage}");
                    if (target is not null)
                        return Refused("fuse: rename takes one target; give --at, --symbol or --file once");
                    target = new SymbolTargetSpec.ByFile(value);
                    continue;
                }
            }

            if (name == "move" && token == "--no-namespace")
            {
                updateNamespace = false;
                continue;
            }

            if (name == "batch" && IsOption(token, "--file"))
            {
                var value = TakeValue(token, "--file", args, ref i);
                if (string.IsNullOrWhiteSpace(value))
                    return Refused($"fuse: --file takes the path of a batch manifest\n{BatchUsage}");
                if (manifestFile is not null)
                    return Refused("fuse: batch takes one manifest; give --file once");
                manifestFile = value;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return Refused($"fuse: '{token}' is not a fuse refactor {name} option\n{Line(name)}");
            if (name is "rename" or "batch")
                return Refused(NoPaths(name, token));
            // A single dash that is not help starts a path, such as -Notes.cs.
            paths.Add(token);
        }

        if (name == "rename")
        {
            if (target is null)
                return Refused($"fuse: rename takes a target: --at <path:line:col>, --symbol <name> or --file <path>\n{RenameUsage}");
            if (to is null)
                return Refused($"fuse: rename takes --to <new-name>\n{RenameUsage}");
            return Parsed(new Command.Rename(target, to, keepFileName, renameOverloads, renameInComments), diff, apply, allowErrors, json);
        }

        if (name == "move")
        {
            if (paths.Count == 0)
                return Refused($"fuse: move takes at least one source path\n{MoveUsage}");
            if (to is null)
                return Refused($"fuse: move takes --to <dest-path>\n{MoveUsage}");
            return Parsed(new Command.Move([.. paths], to, updateNamespace), diff, apply, allowErrors, json);
        }

        if (name == "adjust-namespaces")
        {
            if (paths.Count == 0)
                return Refused($"fuse: adjust-namespaces takes at least one path\n{AdjustNamespacesUsage}");
            return Parsed(new Command.AdjustNamespaces([.. paths]), diff, apply, allowErrors, json);
        }

        if (name == "fix-usings")
        {
            if (paths.Count == 0)
                return Refused($"fuse: fix-usings takes at least one path\n{FixUsingsUsage}");
            return Parsed(new Command.FixUsings([.. paths]), diff, apply, allowErrors, json);
        }

        return Parsed(new Command.Batch(manifestFile), diff, apply, allowErrors, json);
    }

    /// <summary>The operation to send to the engine.</summary>
    /// <param name="batchOperations">The operations a batch manifest parsed to; every other operation ignores it.</param>
    /// <returns>The wire operation the arguments describe.</returns>
    internal RefactorOpSpec ToSpec(IReadOnlyList<RefactorOpSpec> batchOperations)
    {
        ArgumentNullException.ThrowIfNull(batchOperations);
        return Operation switch
        {
            Command.Rename rename => new RefactorOpSpec.Rename(rename.Target, rename.NewName, rename.KeepFileName, rename.RenameOverloads, rename.RenameInComments),
            Command.Move move => new RefactorOpSpec.Move([.. move.Sources], move.Destination, move.UpdateNamespace),
            Command.AdjustNamespaces adjust => new RefactorOpSpec.AdjustNamespaces([.. adjust.Paths]),
            Command.FixUsings fix => new RefactorOpSpec.FixUsings([.. fix.Paths]),
            Command.Batch => new RefactorOpSpec.Batch([.. batchOperations]),
            _ => throw new UnreachableException($"a refactor command is one of the five, not {Operation.GetType().Name}"),
        };
    }

    /// <summary>Whether <paramref name="token"/> asks for help, which the command answers before parsing.</summary>
    private static bool IsHelp(string token) => token is "--help" or "-h";

    /// <summary>Whether <paramref name="name"/> is one of the five operations.</summary>
    private static bool IsCommand(string name) => name is "rename" or "move" or "adjust-namespaces" or "fix-usings" or "batch";

    /// <summary>Whether <paramref name="token"/> is <paramref name="option"/> alone or with <c>=</c> and its value.</summary>
    private static bool IsOption(string token, string option) =>
        token == option || token.StartsWith($"{option}=", StringComparison.Ordinal);

    /// <summary>The value after <paramref name="option"/>, from its <c>=</c> form or the token after it, or null when it takes none.</summary>
    private static string? TakeValue(string token, string option, string[] args, ref int index) =>
        token.Length > option.Length ? token[(option.Length + 1)..] : ++index < args.Length ? args[index] : null;

    /// <summary>The usage line of <paramref name="name"/>, for a refusal.</summary>
    private static string Line(string name) => name switch
    {
        "rename" => RenameUsage,
        "move" => MoveUsage,
        "adjust-namespaces" => AdjustNamespacesUsage,
        "fix-usings" => FixUsingsUsage,
        _ => BatchUsage,
    };

    /// <summary>The refusal of a path <paramref name="name"/> takes none of.</summary>
    private static string NoPaths(string name, string token) =>
        name == "rename" ? $"fuse: rename takes no paths; '{token}' is not one\n{RenameUsage}"
            : $"fuse: batch reads its operations from --file or stdin; '{token}' is not one\n{BatchUsage}";

    /// <summary>
    ///     Reads <paramref name="text"/> as <c>path:line:column</c>, splitting the two trailing colons so a Windows drive
    ///     letter stays part of the path.
    /// </summary>
    /// <param name="text">The location as written.</param>
    /// <param name="location">The location read, when the text is one.</param>
    /// <returns>The refusal to print, or null when <paramref name="location"/> is set.</returns>
    private static string? ReadAt(string text, out SymbolTargetSpec.AtLocation? location)
    {
        location = null;
        var columnColon = text.LastIndexOf(':');
        var lineColon = columnColon > 0 ? text.LastIndexOf(':', columnColon - 1) : -1;
        if (lineColon <= 0)
            return $"fuse: --at takes <path:line:col> with a 1-based line and column, not '{text}'";
        var path = text[..lineColon];
        if (string.IsNullOrWhiteSpace(path)
            || !int.TryParse(text[(lineColon + 1)..columnColon], NumberStyles.None, CultureInfo.InvariantCulture, out var line)
            || !int.TryParse(text[(columnColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var column)
            || line < 1
            || column < 1)
            return $"fuse: --at takes <path:line:col> with a 1-based line and column, not '{text}'";
        location = new SymbolTargetSpec.AtLocation(path, line, column);
        return null;
    }

    /// <summary>The refusal that ends parsing.</summary>
    private static ParseResult<RefactorArguments> Refused(string message) => new ParseResult<RefactorArguments>.Refused(message);

    /// <summary>The arguments parsed, with the flags every operation shares.</summary>
    private static ParseResult<RefactorArguments> Parsed(Command operation, bool diff, bool apply, bool allowErrors, bool json) =>
        new ParseResult<RefactorArguments>.Parsed(new RefactorArguments(operation, diff, apply, allowErrors, json));
}
