using Fuse.Engine.Server;
namespace Fuse.Engine;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        var root = args.Length switch
        {
            2 when string.Equals(args[0], "engine", StringComparison.Ordinal) => args[1],
            1 when !string.Equals(args[0], "engine", StringComparison.Ordinal) => args[0],
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(root))
        {
            await Console.Error.WriteLineAsync("usage: fuse-engine engine <repository-root>").ConfigureAwait(false);
            return 2;
        }

        try
        {
            return await EngineServer.RunAsync(root).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return 130;
        }
    }
}
