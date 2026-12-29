using Fuse.Client;
using Fuse.Paths;
namespace Fuse.Lsp;

/// <summary>Runs <c>fuse lsp</c>: the NativeAOT LSP 3.17 stdio bridge backed by the shared warm <c>Fuse.Engine</c> daemon.</summary>
internal static class LspCommand
{
    internal static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length > 0 && args[0] is "--stdio")
            args = args[1..];

        RepoRoot? initialRoot = null;
        if (args.Length > 0 && !args[0].StartsWith('-'))
            initialRoot = RepoRoot.Find(args[0]);
        initialRoot ??= RepoRoot.Find(Environment.CurrentDirectory);

        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        await using var inputScope = input.ConfigureAwait(false);
        await using var outputScope = output.ConfigureAwait(false);
        var transport = EngineClient.CreatePersistentTransport();
        await using var transportScope = transport.ConfigureAwait(false);

        using var server = new LspStdioServer(input, output, transport, initialRoot);
        return await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
