using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Fuse.Client;
using Fuse.Operations;
using Fuse.Operations.Inspection;
using Fuse.Operations.Navigation;
using Fuse.Operations.Navigation.SymbolPaths;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
namespace Fuse.Mcp;

/// <summary>
///     <c>fuse_inspect</c>: the MCP tool that answers <c>fuse outline</c>, <c>fuse refs</c>, <c>fuse graph</c>,
///     <c>fuse impact</c>, <c>fuse brief</c> or <c>fuse partition</c> from one call, chosen by its <c>mode</c>. It reads
///     the tool's JSON arguments as the command line reads its tokens, so the text and the refusals are the command's.
/// </summary>
internal static class McpInspectHandler
{
    /// <summary>The <c>mode</c> that outlines files, directories, and glob patterns.</summary>
    private const string OutlineMode = "outline";

    /// <summary>The <c>mode</c> that discovers symbols and subtypes from the syntax index.</summary>
    private const string FindMode = "find";

    /// <summary>The <c>mode</c> that finds a symbol's definitions, implementations, and references.</summary>
    private const string RefsMode = "refs";

    /// <summary>The <c>mode</c> that finds shortest multi-hop call and dependency paths between two symbols.</summary>
    private const string PathMode = "path";

    /// <summary>The <c>mode</c> that reports the project graph, its coupling clusters, and test ownership.</summary>
    private const string GraphMode = "graph";

    /// <summary>The <c>mode</c> that reports the projects, files, and test projects the named paths reach.</summary>
    private const string ImpactMode = "impact";

    /// <summary>The <c>mode</c> that builds a context brief for a worker slice.</summary>
    private const string BriefMode = "brief";

    /// <summary>The <c>mode</c> that partitions files into conflict-free parallel worker slices.</summary>
    private const string PartitionMode = "partition";

    /// <summary>The smallest byte budget a brief takes, as <c>fuse brief --budget</c> takes it.</summary>
    private const int MinBudgetBytes = 2048;

    /// <summary>The largest byte budget a brief takes, as <c>fuse brief --budget</c> takes it.</summary>
    private const int MaxBudgetBytes = 131072;

    /// <summary>The byte budget a brief takes when the call names none.</summary>
    private const int DefaultBudgetBytes = 16384;

    /// <summary>The largest worker count a partition takes, as <c>fuse partition --workers</c> takes it.</summary>
    private const int MaxWorkers = 64;

    /// <summary>The worker count a partition takes when the call names none.</summary>
    private const int DefaultWorkers = 8;

    /// <summary>How long a brief or a partition waits for the engine before the call reports it did not answer.</summary>
    private static readonly TimeSpan SwarmTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Answers one <c>fuse_inspect</c> call for the repository at <paramref name="root"/>.</summary>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <param name="root">The repository the call reads.</param>
    /// <param name="cancellationToken">Cancels the outline or the lookup.</param>
    /// <returns>The command's own text and outcome, or the refusal that names the arguments it cannot read.</returns>
    internal static async Task<OperationResult> CallAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(root);
        var mode = StringArgument(arguments, "mode")?.Trim();
        return mode switch
        {
            OutlineMode => await OutlineAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            FindMode => await FindAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            RefsMode => await RefsAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            PathMode => await PathAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            GraphMode => await GraphOperation.RunGraphAsync(root, [], cancellationToken).ConfigureAwait(false),
            ImpactMode => await ImpactAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            BriefMode => await BriefAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            PartitionMode => await PartitionAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            null => Refused("fuse: mode takes \"outline\", \"find\", \"refs\", \"path\", \"graph\", \"impact\", \"brief\" or \"partition\"; give one to choose what fuse_inspect reads"),
            _ => Refused($"fuse: mode takes \"outline\", \"find\", \"refs\", \"path\", \"graph\", \"impact\", \"brief\" or \"partition\", not \"{mode}\""),
        };
    }

    /// <summary>
    ///     Maps a find call to <c>fuse find</c>: the optional query, derived-from base type, project filter,
    ///     types-only flag, and result cap become the command's arguments.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the search runs over.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <returns>The find text, or the refusal the command would print.</returns>
    private static async Task<OperationResult> FindAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        if (arguments.TryGetValue("query", out var query) && query.ValueKind != JsonValueKind.Null)
        {
            if (query.ValueKind != JsonValueKind.String)
                return Refused("fuse: query takes a symbol substring or wildcard");
            var text = query.GetString() ?? "";
            if (!string.IsNullOrWhiteSpace(text))
                tokens.Add(text);
        }

        if (arguments.TryGetValue("derived", out var derived) && derived.ValueKind != JsonValueKind.Null)
        {
            if (derived.ValueKind != JsonValueKind.String)
                return Refused("fuse: derived takes a base type or interface name");
            tokens.Add("--derived");
            tokens.Add(derived.GetString() ?? "");
        }

        if (arguments.TryGetValue("project", out var project) && project.ValueKind != JsonValueKind.Null)
        {
            if (project.ValueKind != JsonValueKind.String)
                return Refused("fuse: project takes a project name or .csproj path");
            tokens.Add("--project");
            tokens.Add(project.GetString() ?? "");
        }

        if (IsTrue(arguments, "types_only"))
            tokens.Add("--types");
        if (IsTrue(arguments, "all"))
            tokens.Add("--all");
        if (arguments.TryGetValue("assets", out var assets) && assets.ValueKind != JsonValueKind.Null)
        {
            if (assets.ValueKind != JsonValueKind.Array)
                return Refused("fuse: assets takes an array of asset kinds such as ts, svelte, frontend, yaml, markdown, or sql");
            var list = assets.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            if (list.Length > 0)
            {
                tokens.Add("--assets");
                tokens.Add(string.Join(",", list));
            }
        }

        if (arguments.TryGetValue("max_results", out var max) && max.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--max");
            tokens.Add(RawText(max));
        }

        return FindArguments.Parse([.. tokens]) switch
        {
            ParseResult<FindArguments>.Parsed find => await FindOperation.RunAsync(root, find.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<FindArguments>.Refused refused => Refused(refused.Message),
            _ => throw new UnreachableException("a find parse result is parsed or refused"),
        };
    }

    /// <summary>
    ///     Maps an outline call to <c>fuse outline</c>: the paths, the project filter, and types-only become the
    ///     command's arguments, and each path is read from the repository root, as the command reads a relative one.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the paths are read from.</param>
    /// <param name="cancellationToken">Cancels the outline.</param>
    /// <returns>The outline text, or the refusal the command would print.</returns>
    private static async Task<OperationResult> OutlineAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        if (arguments.TryGetValue("project", out var project) && project.ValueKind != JsonValueKind.Null)
        {
            if (project.ValueKind != JsonValueKind.String)
                return Refused("fuse: project takes a project name or .csproj path");
            tokens.Add("--project");
            tokens.Add(project.GetString() ?? "");
        }

        if (IsTrue(arguments, "types_only"))
            tokens.Add("--types");
        // Everything after -- is a path, even a token that looks like an option.
        tokens.Add("--");
        if (arguments.TryGetValue("paths", out var paths) && paths.ValueKind != JsonValueKind.Null)
        {
            if (paths.ValueKind != JsonValueKind.Array)
                return Refused("fuse: paths takes an array of files, directories, or glob patterns");
            foreach (var path in paths.EnumerateArray())
                tokens.Add(path.ValueKind == JsonValueKind.String ? FromRoot(path.GetString() ?? "", root) : "");
        }

        return OutlineArguments.Parse([.. tokens]) switch
        {
            ParseResult<OutlineArguments>.Parsed outline => await OutlineOperation.RunAsync(root, outline.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<OutlineArguments>.Refused refused => Refused(refused.Message),
            _ => throw new UnreachableException("an outline parse result is parsed or refused"),
        };
    }

    /// <summary>
    ///     Maps a refs call to <c>fuse refs</c>: the location or symbol, the implementation and caller flags, the one
    ///     reference kind, and the reference cap become the command's arguments.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The references text, or the refusal the command would print.</returns>
    private static async Task<OperationResult> RefsAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        if (arguments.TryGetValue("at", out var at) && at.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--at");
            tokens.Add(RawText(at));
        }

        if (arguments.TryGetValue("symbol", out var symbol) && symbol.ValueKind != JsonValueKind.Null)
        {
            if (symbol.ValueKind != JsonValueKind.String)
                return Refused("fuse: symbol takes a qualified type or member name");
            tokens.Add("--symbol");
            tokens.Add(symbol.GetString() ?? "");
        }

        if (IsTrue(arguments, "implementations"))
            tokens.Add("--implementations");
        if (IsTrue(arguments, "callers"))
            tokens.Add("--callers");
        if (arguments.TryGetValue("depth", out var depth) && depth.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--depth");
            tokens.Add(RawText(depth));
        }

        if (arguments.TryGetValue("kind", out var kind) && kind.ValueKind != JsonValueKind.Null)
        {
            if (kind.ValueKind != JsonValueKind.String)
                return Refused("fuse: kind takes a reference kind such as call, read, write, type, base, attribute, using, or cref");
            tokens.Add("--kind");
            tokens.Add(kind.GetString() ?? "");
        }

        if (arguments.TryGetValue("max_refs", out var maxRefs) && maxRefs.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--max");
            tokens.Add(RawText(maxRefs));
        }

        return RefsArguments.Parse([.. tokens]) switch
        {
            ParseResult<RefsArguments>.Parsed refs => await RefsOperation.RunAsync(root, refs.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<RefsArguments>.Refused refused => Refused(refused.Message),
            _ => throw new UnreachableException("a refs parse result is parsed or refused"),
        };
    }

    /// <summary>Maps a path call to <c>fuse path</c>: from/to symbols, max_depth, max_paths, and kinds.</summary>
    private static async Task<OperationResult> PathAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        if (arguments.TryGetValue("from", out var from) && from.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(from.GetString()))
            tokens.Add(from.GetString()!);
        if (arguments.TryGetValue("to", out var to) && to.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(to.GetString()))
            tokens.Add(to.GetString()!);
        if (arguments.TryGetValue("max_depth", out var maxDepth) && maxDepth.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--max-depth");
            tokens.Add(RawText(maxDepth));
        }

        if (arguments.TryGetValue("max_paths", out var maxPaths) && maxPaths.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--max-paths");
            tokens.Add(RawText(maxPaths));
        }

        if (arguments.TryGetValue("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array)
        {
            var list = kinds.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            if (list.Length > 0)
            {
                tokens.Add("--kinds");
                tokens.Add(string.Join(",", list));
            }
        }

        return PathArguments.Parse([.. tokens]) switch
        {
            ParseResult<PathArguments>.Parsed path => await PathOperation.RunAsync(root, path.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<PathArguments>.Refused refused => Refused(refused.Message),
            _ => throw new UnreachableException("a path parse result is parsed or refused"),
        };
    }

    /// <summary>
    ///     Maps an impact call to <c>fuse impact</c>: the paths become the command's arguments, and each path is read
    ///     from the repository root, as the outline tool reads a relative one.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="cancellationToken">Cancels the impact report.</param>
    /// <returns>The impact text, or the refusal the command would print.</returns>
    private static async Task<OperationResult> ImpactAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        if (arguments.TryGetValue("symbol", out var symbol) && symbol.ValueKind != JsonValueKind.Null)
        {
            if (symbol.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(symbol.GetString()))
                return Refused("fuse: symbol takes a qualified type or member name");
            return await ImpactOperation.RunImpactAsync(root, ["--symbol", symbol.GetString()!], cancellationToken).ConfigureAwait(false);
        }

        switch (PathsArgument(arguments, root, ImpactMode))
        {
            case ParseResult<List<string>>.Refused refused:
                return Refused(refused.Message);
            case ParseResult<List<string>>.Parsed paths when paths.Value.Count == 0:
                return Refused("fuse: impact takes paths, an array of the files, directories, or glob patterns to report the impact of");
            case ParseResult<List<string>>.Parsed paths:
                return await ImpactOperation.RunImpactAsync(root, [.. paths.Value], cancellationToken).ConfigureAwait(false);
            default:
                throw new UnreachableException("a paths parse result is parsed or refused");
        }
    }

    /// <summary>
    ///     Maps a brief call to <c>fuse brief</c>: the paths and the optional byte budget become the command's
    ///     request, and each path is read from the repository root, as the outline tool reads a relative one.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="cancellationToken">Cancels the brief.</param>
    /// <returns>The brief text, or the refusal that names the arguments Fuse cannot read.</returns>
    private static async Task<OperationResult> BriefAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        switch (PathsArgument(arguments, root, BriefMode))
        {
            case ParseResult<List<string>>.Refused refused:
                return Refused(refused.Message);
            case ParseResult<List<string>>.Parsed paths when paths.Value.Count == 0:
                return Refused("fuse: brief takes paths, an array of the files, directories, or glob patterns the worker slice owns");
            case ParseResult<List<string>>.Parsed paths:
                switch (CountArgument(arguments, "budget", DefaultBudgetBytes))
                {
                    case ParseResult<int>.Refused refused:
                        return Refused(refused.Message);
                    case ParseResult<int>.Parsed budget when budget.Value < MinBudgetBytes || budget.Value > MaxBudgetBytes:
                        return Refused($"fuse: budget takes a byte count of {MinBudgetBytes} to {MaxBudgetBytes}");
                    case ParseResult<int>.Parsed budget:
                        var request = new EngineRequest.ContextBrief(new BriefRequest([.. paths.Value], budget.Value));
                        var response = await EngineClient.SendAsync(root, request, SwarmTimeout, cancellationToken).ConfigureAwait(false);
                        return response is EngineResponse.BriefAnswered answered
                            ? new OperationResult(Outcome.Clean, RenderBrief(answered.Report))
                            : OperationResult.Unanswered(response, "brief report");
                    default:
                        throw new UnreachableException("a budget parse result is parsed or refused");
                }
            default:
                throw new UnreachableException("a paths parse result is parsed or refused");
        }
    }

    /// <summary>
    ///     Maps a partition call to <c>fuse partition</c>: the optional paths and worker count become the command's
    ///     request, and each path is read from the repository root, as the outline tool reads a relative one.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="cancellationToken">Cancels the partition.</param>
    /// <returns>The partition text, or the refusal that names the arguments Fuse cannot read.</returns>
    private static async Task<OperationResult> PartitionAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        switch (PathsArgument(arguments, root, PartitionMode))
        {
            case ParseResult<List<string>>.Refused refused:
                return Refused(refused.Message);
            case ParseResult<List<string>>.Parsed paths:
                switch (CountArgument(arguments, "workers", DefaultWorkers))
                {
                    case ParseResult<int>.Refused refused:
                        return Refused(refused.Message);
                    case ParseResult<int>.Parsed workers when workers.Value < 1 || workers.Value > MaxWorkers:
                        return Refused($"fuse: workers takes a count of 1 to {MaxWorkers}");
                    case ParseResult<int>.Parsed workers:
                        var request = new EngineRequest.Partition(new PartitionRequest([.. paths.Value], workers.Value));
                        var response = await EngineClient.SendAsync(root, request, SwarmTimeout, cancellationToken).ConfigureAwait(false);
                        return response is EngineResponse.PartitionAnswered answered
                            ? new OperationResult(Outcome.Clean, RenderPartition(answered.Report))
                            : OperationResult.Unanswered(response, "partition report");
                    default:
                        throw new UnreachableException("a workers parse result is parsed or refused");
                }
            default:
                throw new UnreachableException("a paths parse result is parsed or refused");
        }
    }

    /// <summary>Renders a <see cref="BriefReport"/> as the text a worker reads: its budget, its files and projects, its guards, its referenced symbols, and its test fixtures.</summary>
    /// <param name="report">The brief the engine answered with.</param>
    /// <returns>The brief text, without a trailing newline.</returns>
    private static string RenderBrief(BriefReport report)
    {
        var text = new StringBuilder();
        text.Append("brief: ").Append(report.UsedBytes).Append(" of ").Append(report.BudgetBytes).Append(" bytes");
        if (report.Truncated)
            text.Append(" (truncated)");
        AppendList(text, "owned files", report.OwnedFiles);
        AppendList(text, "owning projects", report.OwningProjects);
        AppendList(text, "project references", report.ProjectReferences);
        AppendList(text, "active guards", report.ActiveGuards);
        if (report.ReferencedSymbols.Length > 0)
        {
            text.Append('\n').Append("referenced symbols:");
            foreach (var symbol in report.ReferencedSymbols)
            {
                text.Append('\n').Append("- ").Append(symbol.Symbol);
                if (symbol.Project.Length > 0)
                    text.Append(" (").Append(symbol.Project).Append(')');
                text.Append(", ").Append(symbol.ReferenceCount).Append(" references");
                foreach (var member in symbol.Members)
                    text.Append('\n').Append("  ").Append(member);
            }
        }

        if (report.TestFixtures.Length > 0)
        {
            text.Append('\n').Append("test fixtures:");
            foreach (var fixture in report.TestFixtures)
            {
                text.Append('\n').Append("- ").Append(fixture.TypeName);
                if (fixture.Project.Length > 0)
                    text.Append(" (").Append(fixture.Project).Append(')');
                if (fixture.File.Length > 0)
                    text.Append(", ").Append(fixture.File);
                foreach (var member in fixture.Members)
                    text.Append('\n').Append("  ").Append(member);
            }
        }

        return text.ToString();
    }

    /// <summary>Renders a <see cref="PartitionReport"/> as the text an orchestrator reads: its summary, its shared contracts, its waves and slices, and its session and guard lines.</summary>
    /// <param name="report">The partition the engine answered with.</param>
    /// <returns>The partition text, without a trailing newline.</returns>
    private static string RenderPartition(PartitionReport report)
    {
        var text = new StringBuilder();
        if (report.Summary.Length > 0)
            text.Append(report.Summary).Append('\n');
        var slices = report.Waves.Sum(wave => wave.Slices.Length);
        text.Append("partition: ").Append(report.TotalFiles).Append(" files, ").Append(report.Waves.Length)
            .Append(" waves, ").Append(slices).Append(" slices, ").Append(report.SharedContracts.Length).Append(" shared contracts");
        AppendList(text, "shared contracts", report.SharedContracts);
        foreach (var wave in report.Waves)
        {
            text.Append('\n').Append("wave ").Append(wave.Wave);
            if (wave.Role.Length > 0)
                text.Append(" (").Append(wave.Role).Append(')');
            text.Append(':');
            foreach (var slice in wave.Slices)
            {
                text.Append('\n').Append("- ").Append(slice.Name);
                if (slice.Projects.Length > 0)
                    text.Append(" (").Append(string.Join(", ", slice.Projects)).Append(')');
                if (slice.Files.Length > 0)
                    text.Append(": ").Append(string.Join(", ", slice.Files));
                else if (slice.Patterns.Length > 0)
                    text.Append(": ").Append(string.Join(", ", slice.Patterns));
            }
        }

        AppendList(text, "sessions", report.SessionsTsv);
        AppendList(text, "guards", report.GuardsTsv);
        return text.ToString();
    }

    /// <summary>Appends one named list section to <paramref name="text"/> when <paramref name="items"/> has entries.</summary>
    /// <param name="text">The text being built.</param>
    /// <param name="heading">The section heading.</param>
    /// <param name="items">The entries to list under it.</param>
    private static void AppendList(StringBuilder text, string heading, string[] items)
    {
        if (items.Length == 0)
            return;
        text.Append('\n').Append(heading).Append(':');
        foreach (var item in items)
            text.Append('\n').Append("- ").Append(item);
    }

    /// <summary>
    ///     The <c>paths</c> argument as absolute paths under <paramref name="root"/>, or the refusal that names the
    ///     element Fuse cannot read. An absent or null <c>paths</c> reads as no paths.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the paths are relative to.</param>
    /// <param name="mode">The mode the paths belong to, named in the refusal for an empty path.</param>
    /// <returns>The absolute paths, or the refusal to print.</returns>
    private static ParseResult<List<string>> PathsArgument(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        string mode)
    {
        if (!arguments.TryGetValue("paths", out var paths) || paths.ValueKind == JsonValueKind.Null)
            return new ParseResult<List<string>>.Parsed([]);
        if (paths.ValueKind != JsonValueKind.Array)
            return new ParseResult<List<string>>.Refused("fuse: paths takes an array of files, directories, or glob patterns");
        var resolved = new List<string>();
        foreach (var path in paths.EnumerateArray())
        {
            var text = path.ValueKind == JsonValueKind.String ? path.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(text))
                return new ParseResult<List<string>>.Refused($"fuse: a path named in the {mode} is empty; name each path by its path");
            resolved.Add(FromRoot(text, root));
        }

        return new ParseResult<List<string>>.Parsed(resolved);
    }

    /// <summary>
    ///     The integer argument <paramref name="name"/>, or <paramref name="defaultValue"/> when it is absent or
    ///     null. A value that is no integer is refused with the message that names the argument.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <param name="defaultValue">The value when the call names none.</param>
    /// <returns>The count, or the refusal to print.</returns>
    private static ParseResult<int> CountArgument(
        IReadOnlyDictionary<string, JsonElement> arguments,
        string name,
        int defaultValue)
    {
        if (!arguments.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return new ParseResult<int>.Parsed(defaultValue);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count)
            ? new ParseResult<int>.Parsed(count)
            : new ParseResult<int>.Refused($"fuse: {name} takes an integer count");
    }

    /// <summary>
    ///     <paramref name="path"/> as an absolute path under <paramref name="root"/>, which is what the tool means by a
    ///     relative path, since the MCP host may start the server in a folder below the root. A path that is empty or
    ///     cannot be made absolute is returned unchanged, so the command refuses it with its own message.
    /// </summary>
    /// <param name="path">The path as the tool call named it.</param>
    /// <param name="root">The repository the path is relative to.</param>
    /// <returns>The absolute path, or <paramref name="path"/> unchanged when it names none.</returns>
    private static string FromRoot(string path, RepoRoot root)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            return path;
        try
        {
            return root.PathOf(path).Absolute;
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>The string value of the argument <paramref name="name"/>, or null when it is absent or not a string.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The string, or null.</returns>
    private static string? StringArgument(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Whether the argument <paramref name="name"/> is the JSON boolean true; any other value, or none, is false.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>True only for the JSON boolean true.</returns>
    private static bool IsTrue(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    ///     The argument's text: a string's value, or the JSON text of a number or other value, which the command then
    ///     refuses when it is not what it takes.
    /// </summary>
    /// <param name="value">The JSON value.</param>
    /// <returns>The text the command reads.</returns>
    private static string RawText(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();

    /// <summary>The result for arguments Fuse cannot read: the message, marked as an error by its Unanswered outcome.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>An unanswered result carrying <paramref name="message"/>.</returns>
    private static OperationResult Refused(string message) => new(Outcome.Unanswered, message);
}
