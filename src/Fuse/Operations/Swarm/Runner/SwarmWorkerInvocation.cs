namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     Everything one worker attempt needs: the slice it works, the runner that starts it with its argument list and
///     environment, the prompt it reads, the worktree it edits, the log and done files it writes, and the two timeouts
///     that end it.
/// </summary>
/// <param name="SliceId">The slice identifier the worker works.</param>
/// <param name="RunnerToken">The runner token as named, which the run report prints.</param>
/// <param name="Executable">The executable to start.</param>
/// <param name="Arguments">The arguments passed without shell interpretation.</param>
/// <param name="EnvironmentVariables">The environment variables the worker needs beside the inherited ones.</param>
/// <param name="PromptViaStdin">True when the prompt travels through standard input instead of a file.</param>
/// <param name="PromptText">The composed prompt, written to standard input when <paramref name="PromptViaStdin"/> is true.</param>
/// <param name="PromptPath">The file holding the same prompt, for a runner that reads it.</param>
/// <param name="WorkingDirectory">The worktree the worker runs in.</param>
/// <param name="LogPath">The file the worker's standard output streams into.</param>
/// <param name="DonePath">The file the worker writes its completion record to, when it is asked for one.</param>
/// <param name="StallTimeout">How long the worker may write no output before its tree is killed.</param>
/// <param name="HardTimeout">The wall-clock limit of the attempt.</param>
internal sealed record SwarmWorkerInvocation(
    string SliceId,
    string RunnerToken,
    string Executable,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    bool PromptViaStdin,
    string PromptText,
    string PromptPath,
    string WorkingDirectory,
    string LogPath,
    string DonePath,
    TimeSpan StallTimeout,
    TimeSpan HardTimeout);
