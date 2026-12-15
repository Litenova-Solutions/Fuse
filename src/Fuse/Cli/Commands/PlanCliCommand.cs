using Fuse.Operations;
using Fuse.Operations.Plan;
using Fuse.Operations.Worktrees;
namespace Fuse.Cli;

/// <summary>Planning client commands: <c>fuse plan</c> and <c>fuse worktree</c>.</summary>
internal static class PlanCliCommand
{
    /// <summary>Runs <c>fuse plan</c>: compiles, validates, reports, claims, releases or tears down a multi-agent plan.</summary>
    /// <param name="args">The command line after <c>plan</c>.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The exit code: 0 clean, 1 a validation failed, 2 invalid arguments or no answer.</returns>
    internal static async Task<int> PlanAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = PlanArguments.Parse(args);
        if (parsed is ParseResult<PlanArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<PlanArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await PlanOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }

    /// <summary>Runs <c>fuse worktree</c>: lists managed pool slots or prunes the ones a crash left behind.</summary>
    /// <param name="args">The command line after <c>worktree</c>.</param>
    /// <param name="cancellationToken">Cancels the git processes.</param>
    /// <returns>The exit code: 0 listed or pruned, 2 invalid arguments or a removal failed.</returns>
    internal static async Task<int> WorktreeAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = WorktreeOperation.Parse(args);
        if (parsed is ParseResult<WorktreeOperation.WorktreeArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await WorktreeOperation.RunAsync(root, args, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }
}
