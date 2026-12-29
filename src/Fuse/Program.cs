using System.Diagnostics;
using Fuse.Cli;
using Fuse.Protocol.Transport;
namespace Fuse;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var command = args.Length > 0 ? args[0] : "help";
        if (command == "engine")
            return await RunEngineAsync(args.Skip(1).ToArray()).ConfigureAwait(false);
        return await CommandDispatcher.DispatchAsync(args).ConfigureAwait(false);
    }

    /// <summary>Runs <c>fuse engine</c> by forwarding to the shared-framework <c>fuse-engine.dll</c> host.</summary>
    private static async Task<int> RunEngineAsync(string[] rest)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        if (CommandDispatcher.HasHelp(rest))
            return CommandDispatcher.PrintCommandUsage(CommandDispatcher.HelpFor("engine"), 0);
        if (rest.Length != 1)
            return CommandDispatcher.PrintCommandUsage(CommandUsage.Engine, 2);

        if (EngineVersion.ManagedDirectory is not { } directory)
        {
            await Console.Error.WriteLineAsync($"fuse: cannot locate {EngineVersion.ManagedAssembly} beside the client").ConfigureAwait(false);
            return 2;
        }

        var assembly = Path.Combine(directory, EngineVersion.ManagedAssembly);
        if (!File.Exists(assembly))
        {
            await Console.Error.WriteLineAsync($"fuse: engine assembly not found at {assembly}").ConfigureAwait(false);
            return 2;
        }

        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
        };
        info.ArgumentList.Add(assembly);
        info.ArgumentList.Add("engine");
        info.ArgumentList.Add(rest[0]);

        using var process = Process.Start(info);
        if (process is null)
            return 1;
        try
        {
            await process.WaitForExitAsync(cancel.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            return 130;
        }
    }
}
