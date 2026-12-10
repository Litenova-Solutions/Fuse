using Fuse.Operations;
using Fuse.Operations.Fix;
using Fuse.Operations.Swarm;
namespace Fuse.Cli;

/// <summary>Swarm orchestration client commands: <c>fuse fix</c>, <c>fuse brief</c>, and <c>fuse partition</c>.</summary>
internal static class SwarmCliCommand
{
    /// <summary>Runs <c>fuse fix</c>: previews or applies compiler-verified deterministic auto-fixes.</summary>
    /// <param name="args">The command line after <c>fix</c>.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The exit code: 0 clean, 1 conflicts or remaining errors, 2 invalid arguments or no answer.</returns>
    internal static async Task<int> FixAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = FixArguments.Parse(args);
        if (parsed is ParseResult<FixArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<FixArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await FixOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }

    /// <summary>Runs <c>fuse brief</c>: prints a token-budgeted context pack for a worker slice.</summary>
    /// <param name="args">The command line after <c>brief</c>.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The exit code: 0 brief printed, 2 invalid arguments or no answer.</returns>
    internal static async Task<int> BriefAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = BriefArguments.Parse(args);
        if (parsed is ParseResult<BriefArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<BriefArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await BriefOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }

    /// <summary>Runs <c>fuse partition</c>: partitions C# files into conflict-free parallel waves and slices.</summary>
    /// <param name="args">The command line after <c>partition</c>.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The exit code: 0 plan printed, 2 invalid arguments or no answer.</returns>
    internal static async Task<int> PartitionAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = PartitionArguments.Parse(args);
        if (parsed is ParseResult<PartitionArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<PartitionArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await PartitionOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }
}
