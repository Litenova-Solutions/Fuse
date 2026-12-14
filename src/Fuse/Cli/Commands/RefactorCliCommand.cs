using Fuse.Operations;
using Fuse.Operations.Refactor;
namespace Fuse.Cli;

/// <summary>The refactor command, which previews or applies a semantic C# refactoring the engine plans.</summary>
internal static class RefactorCliCommand
{
    /// <summary>
    ///     Runs <c>fuse refactor</c>: parses the operation and its flags, then previews the engine's verified plan or
    ///     applies it to the working tree.
    /// </summary>
    /// <param name="args">The command line after <c>refactor</c>.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The exit code: 0 clean, 1 conflicts or introduced errors, 2 invalid arguments or no answer.</returns>
    internal static async Task<int> RefactorAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = RefactorArguments.Parse(args);
        if (parsed is ParseResult<RefactorArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<RefactorArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await RefactorOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }
}
