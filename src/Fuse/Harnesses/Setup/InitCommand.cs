using System.Text.Json.Nodes;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Protocol.Transport;
namespace Fuse.Harnesses.Setup;

/// <summary>
///     <c>fuse init</c>: registers Fuse's hooks with every harness the repository already uses, and the MCP server with
///     VS Code, which runs no hooks, and adds the <c>.fuse</c> folder to <c>.gitignore</c>. Fuse entries in shared settings files are replaced and other entries kept; <c>.github/hooks/fuse.json</c> and <c>.opencode/plugins/fuse.js</c> belong to Fuse and are written whole.
/// </summary>
internal static class InitCommand
{
    /// <param name="args">The arguments after <c>init</c>: none, or <c>--instructions</c>.</param>
    public static int Run(string[] args)
    {
        if (args is not ([] or ["--instructions"]))
        {
            Console.Error.WriteLine("usage: fuse init [--instructions]");
            return 2;
        }

        return Run(Environment.CurrentDirectory, Console.Out, Console.Error, instructions: args.Length == 1);
    }

    /// <summary>Registers hooks for the repository containing <paramref name="startDirectory"/>.</summary>
    /// <param name="instructions">
    ///     True to also write Fuse's section into the instruction files agents read (<see cref="InstructionsFile"/>).
    /// </param>
    internal static int Run(string startDirectory, TextWriter output, TextWriter error, bool instructions = false)
    {
        var root = RepoRoot.Find(startDirectory);
        if (root is null)
        {
            error.WriteLine($"fuse: {ErrorMessages.NotARepository}");
            return 2;
        }

        var probe = InitOperation.ProbeAsync(root, CancellationToken.None).GetAwaiter().GetResult();
        if (!probe.HasAnyProjects)
        {
            error.WriteLine($"fuse: {ErrorMessages.NoProjects}");
            return 2;
        }

        var harnesses = InitOperation.HarnessesFor(root);
        var vsCode = InitOperation.HasVsCode(root);
        var frontendOnly = probe.HasFrontendProjects && !probe.HasCSharpProjects;

        // Each file is named as it is written, so a failure part way leaves a list of what was written before it.
        var registrations = harnesses.Select<Harness, Func<WrittenFile?>>(h => () => h.RegisterHooks(root)).ToList();
        if (vsCode)
            registrations.Add(() => RegisterMcpServer(root));
        registrations.Add(() => GitIgnore.AddFuseFolder(root));
        if (instructions)
            registrations.AddRange(InstructionsFile.FilesFor(root).Select<string, Func<WrittenFile?>>(file => () => InstructionsFile.Write(root, file)));
        foreach (var register in registrations)
        {
            try
            {
                // A second fuse init changes nothing, and says so.
                if (register() is { } written)
                    output.WriteLine($"{(written.Changed ? "wrote" : "unchanged")} {written.Path}");
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or IOException)
            {
                // SettingsFile names the file and what to do in the message.
                error.WriteLine($"fuse: {e.Message}");
                return 2;
            }
        }

        string summary;
        if (harnesses.Count > 0 && frontendOnly)
            summary = $"fuse: hooks registered by Fuse {EngineVersion.Product}; after each edit your agent gets the errors the edit introduced, `fuse check` runs the frontend checks, and `fuse test` runs the affected tests";
        else if (harnesses.Count > 0)
            summary = $"fuse: hooks registered by Fuse {EngineVersion.Product}; after each edit your agent gets the compiler errors the edit introduced, `dotnet test` runs the affected tests, and `dotnet build` prints only its errors";
        else
            summary = $"fuse: MCP server registered in .vscode/mcp.json by Fuse {EngineVersion.Product}; VS Code's agent can call fuse_check, fuse_inspect, fuse_refactor_preview, fuse_status, fuse_judge, fuse_plan, fuse_test, fuse_build, fuse_refactor_apply, fuse_session, fuse_gate and fuse_swarm";
        output.WriteLine(summary);
        foreach (var step in harnesses.Select(h => h.NextStep).OfType<string>())
            output.WriteLine($"fuse: {step}");
        return 0;
    }

    /// <summary>Registers <c>fuse mcp</c> in <c>.vscode/mcp.json</c>, keeping the other servers, and returns that file.</summary>
    private static WrittenFile RegisterMcpServer(RepoRoot root)
    {
        var path = Path.Combine(root.Path, ".vscode", "mcp.json");
        var settings = SettingsFile.Read(root, path);
        var servers = SettingsFile.GetOrAddObject(settings, "servers");
        servers["fuse"] = new JsonObject { ["type"] = "stdio", ["command"] = "fuse", ["args"] = new JsonArray("mcp"), ["cwd"] = "${workspaceFolder}" };
        return SettingsFile.Write(root, path, settings);
    }
}
