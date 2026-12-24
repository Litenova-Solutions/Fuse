using Fuse.Operations;
using Fuse.Operations.Navigation;
using Fuse.Operations.Navigation.SymbolPaths;
namespace Fuse.Cli;

/// <summary>The navigation commands: a syntax-only outline of C# files, and the definitions and references of one symbol.</summary>
internal static class NavigationCliCommand
{
    /// <summary>
    ///     Runs <c>fuse outline</c>: the compact syntax-only surface of the named C# files, read from parsed syntax
    ///     trees without a semantic compilation. A refusal prints to standard error and exits 2.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>0 on success, 2 on refusal or unanswered engine error.</returns>
    internal static async Task<int> OutlineAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var parsed = OutlineArguments.Parse(args);
        if (parsed is ParseResult<OutlineArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<OutlineArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await OutlineOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }

    /// <summary>
    ///     Runs <c>fuse refs</c>: the definitions, implementations, overrides, derived types, and semantic references
    ///     of the symbol the target names. A refusal prints to standard error and exits 2.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>0 on found symbol (even with no references), 2 on refusal or unanswered engine error.</returns>
    internal static async Task<int> RefsAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var parsed = RefsArguments.Parse(args);
        if (parsed is ParseResult<RefsArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<RefsArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await RefsOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }

    /// <summary>
    ///     Runs <c>fuse find</c>: instant syntax-only symbol discovery across the repository's declared types, base
    ///     types, and members, without loading a semantic compilation. A refusal prints to standard error and exits 2.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>0 on success (even with no matches), 2 on refusal or unanswered engine error.</returns>
    internal static async Task<int> FindAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var parsed = FindArguments.Parse(args);
        if (parsed is ParseResult<FindArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<FindArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await FindOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }

    /// <summary>
    ///     Runs <c>fuse path</c>: shortest directed call and dependency paths between two symbols across the
    ///     incremental symbol edge index. A refusal prints to standard error and exits 2.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>0 on success (even when no path exists), 2 on refusal or unanswered engine error.</returns>
    internal static async Task<int> PathAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var parsed = PathArguments.Parse(args);
        if (parsed is ParseResult<PathArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<PathArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await PathOperation.RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return CommandDispatcher.Print(result);
    }
}
