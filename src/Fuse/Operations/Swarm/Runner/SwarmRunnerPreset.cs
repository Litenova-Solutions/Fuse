using System.Globalization;
using System.Text;
namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     One resolved worker runner: the executable to start, the argument list it takes (never a shell string), the
///     environment it needs, and whether the prompt travels through standard input. The presets are the coding agents
///     Fuse knows by name; <c>cmd:&lt;executable&gt;</c> runs any other executable with the prompt, the worktree, the
///     slice id and the done path as its four arguments.
/// </summary>
internal sealed class SwarmRunnerPreset
{
    private SwarmRunnerPreset(
        string token,
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environmentVariables,
        bool promptViaStdin)
    {
        Token = token;
        Executable = executable;
        Arguments = arguments;
        EnvironmentVariables = environmentVariables;
        PromptViaStdin = promptViaStdin;
    }

    /// <summary>The runner token as named, which the run report prints.</summary>
    internal string Token { get; }

    /// <summary>The executable to start.</summary>
    internal string Executable { get; }

    /// <summary>The arguments passed without shell interpretation.</summary>
    internal IReadOnlyList<string> Arguments { get; }

    /// <summary>The environment variables the worker needs beside the inherited ones.</summary>
    internal IReadOnlyDictionary<string, string> EnvironmentVariables { get; }

    /// <summary>True when the prompt travels through the worker's standard input instead of a file it reads.</summary>
    internal bool PromptViaStdin { get; }

    /// <summary>
    ///     Resolves <paramref name="token"/> into the executable, arguments and environment of one worker attempt.
    /// </summary>
    /// <param name="token">A preset runner name or <c>cmd:&lt;executable&gt;</c>.</param>
    /// <param name="worktreePath">The slice worktree the worker edits.</param>
    /// <param name="sessionName">The session the engine registers for the slice.</param>
    /// <param name="promptPath">The file holding the composed prompt.</param>
    /// <param name="donePath">The file the worker writes its completion record to, when it is asked for one.</param>
    /// <param name="sliceId">The slice identifier.</param>
    /// <param name="concurrentWorkers">How many workers the swarm runs at once, which caps each worker's build threads.</param>
    /// <returns>The resolved runner.</returns>
    /// <exception cref="ArgumentException"><paramref name="token"/> names no runner this class resolves.</exception>
    internal static SwarmRunnerPreset Resolve(
        string token,
        string worktreePath,
        string sessionName,
        string promptPath,
        string donePath,
        string sliceId,
        int concurrentWorkers = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FUSE_SESSION"] = sessionName,
            ["DOTNET_PROCESSOR_COUNT"] = WorkerProcessorCount(concurrentWorkers, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture),
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };
        return token switch
        {
            "agentastic" => new SwarmRunnerPreset(
                token,
                "agentastic",
                [
                    "exec",
                    "-m", "agentastic:code-free",
                    "--effort", "high",
                    "-C", worktreePath,
                    "-s", "danger-full-access",
                    "-c", "approval_policy=\"never\"",
                    "--ephemeral",
                    "--no-subagents",
                    "--no-read-memories",
                    "--json",
                    "-o", donePath,
                    "-",
                ],
                environment,
                promptViaStdin: true),
            "muse" => new SwarmRunnerPreset(
                token,
                "muse",
                ["exec", "--yolo", "--model", "muse-ember-1.1", "--effort", "max", "--prompt-file", promptPath],
                environment,
                promptViaStdin: false),
            "opencode" => new SwarmRunnerPreset(
                token,
                "opencode",
                ["run", "--dir", worktreePath],
                environment,
                promptViaStdin: true),
            _ when token.StartsWith(SwarmRunArguments.CommandRunnerPrefix, StringComparison.Ordinal) => new SwarmRunnerPreset(
                token,
                token[SwarmRunArguments.CommandRunnerPrefix.Length..],
                [promptPath, worktreePath, sliceId, donePath],
                environment,
                promptViaStdin: true),
            _ => throw new ArgumentException($"'{token}' is not a runner", nameof(token)),
        };
    }

    /// <summary>
    ///     How many processors one worker's dotnet build may use, so a wide swarm does not start hundreds of competing
    ///     Roslyn analyzer threads. A lone worker keeps up to eight; a swarm of two or more divides the host's
    ///     processors between the workers, keeping at least one and at most four.
    /// </summary>
    /// <param name="concurrentWorkers">How many workers the swarm runs at once.</param>
    /// <param name="hostProcessors">How many processors the host reports.</param>
    /// <returns>The processor count the worker's build is capped to.</returns>
    internal static int WorkerProcessorCount(int concurrentWorkers, int hostProcessors) =>
        concurrentWorkers >= 2
            ? Math.Clamp(hostProcessors / Math.Max(1, concurrentWorkers), 1, 4)
            : Math.Clamp(hostProcessors, 1, 8);

    /// <summary>
    ///     Splits <paramref name="command"/> into a file name and an argument list without a shell, honouring single and
    ///     double quotes, and expands the <c>{worktree}</c>, <c>{slice}</c>, <c>{project}</c> and <c>{module}</c>
    ///     placeholders in every token.
    /// </summary>
    /// <param name="command">The command as <c>--post-hook</c> named it.</param>
    /// <param name="worktree">The slice worktree path the hook runs in.</param>
    /// <param name="sliceId">The slice identifier.</param>
    /// <param name="project">The slice's first owning project, or the empty string when it names none.</param>
    /// <param name="module">The project name without its extension, or the empty string when it names none.</param>
    /// <returns>The executable and its arguments, both with placeholders expanded.</returns>
    /// <exception cref="ArgumentException"><paramref name="command"/> holds no token.</exception>
    internal static (string FileName, IReadOnlyList<string> Arguments) SplitHookCommand(
        string command,
        string worktree,
        string sliceId,
        string project,
        string module)
    {
        ArgumentNullException.ThrowIfNull(command);
        var tokens = Tokenize(command);
        if (tokens.Count == 0)
            throw new ArgumentException("the post-hook command holds no token", nameof(command));
        var expanded = new List<string>(tokens.Count);
        foreach (var token in tokens)
            expanded.Add(Expand(token, worktree, sliceId, project, module));
        return (expanded[0], expanded.GetRange(1, expanded.Count - 1));
    }

    /// <summary>Splits a command line into tokens, keeping quoted runs together and dropping the quotes.</summary>
    /// <param name="command">The command line to split.</param>
    /// <returns>The tokens in order.</returns>
    private static List<string> Tokenize(string command)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        var quote = '\0';
        foreach (var character in command)
        {
            if (quote != '\0')
            {
                if (character == quote)
                    quote = '\0';
                else
                    current.Append(character);
                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                inToken = true;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }

                continue;
            }

            current.Append(character);
            inToken = true;
        }

        if (inToken)
            tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>Expands the <c>{worktree}</c>, <c>{slice}</c>, <c>{project}</c> and <c>{module}</c> placeholders in one token.</summary>
    /// <param name="token">The token to expand.</param>
    /// <param name="worktree">The slice worktree path.</param>
    /// <param name="sliceId">The slice identifier.</param>
    /// <param name="project">The slice's first owning project.</param>
    /// <param name="module">The project name without its extension.</param>
    /// <returns>The expanded token.</returns>
    private static string Expand(string token, string worktree, string sliceId, string project, string module) =>
        token
            .Replace("{worktree}", worktree, StringComparison.Ordinal)
            .Replace("{slice}", sliceId, StringComparison.Ordinal)
            .Replace("{project}", project, StringComparison.Ordinal)
            .Replace("{module}", module, StringComparison.Ordinal);
}
