using Fuse.Dotnet.Processes;
namespace Fuse.Evals;

/// <summary>
///     Mixed .NET and TypeScript reach on a generated fixture: the .NET fixture plus a DTO record, its committed
///     OpenAPI artifact and its generated TypeScript client. The suite inventories source files by language, then
///     probes whether <c>fuse graph</c> holds both stacks together and whether <c>fuse impact</c> crosses from the
///     DTO to the client and the artifact and back. A final probe breaks the DTO without updating the artifact or
///     the client and records whether the check answer names either of them; that probe is reported apart from
///     the gate, so an unreported stale contract is visible in the result without hiding the reach verdicts.
/// </summary>
internal static class CrossStackSuite
{
    private const string Dto = "src/Core/UserDto.cs";
    private const string Client = "web/client.ts";
    private const string Artifact = "web/openapi.json";

    /// <summary>
    ///     The generated cross-stack fixture under <c>evals/.work/cross-stack-fixture</c>: the .NET fixture with the
    ///     DTO, the OpenAPI artifact and the TypeScript client committed on top. An existing fixture that already
    ///     holds the client is left alone.
    /// </summary>
    public static async Task<string> FixtureAsync(string fuseRoot)
    {
        var directory = Path.Combine(fuseRoot, "evals", ".work", "cross-stack-fixture");
        if (File.Exists(Path.Combine(directory, Client)))
            return directory;
        await FixtureGenerator.CreateAsync(directory);

        async Task Run(string file, params string[] args)
        {
            var result = await ProcessRunner.RunAsync(file, args, directory, CancellationToken.None);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"{file} {string.Join(' ', args)} failed:\n{result.Output}");
        }

        Directory.CreateDirectory(Path.Combine(directory, "web"));
        await File.WriteAllTextAsync(Path.Combine(directory, Dto), """
            namespace Core;

            /// <summary>One user as the API returns it and the generated client reads it.</summary>
            public sealed record UserDto(string DisplayName, string Email);

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "src", "Core", "UsersController.cs"), """
            namespace Core;

            [AttributeUsage(AttributeTargets.Class)]
            internal sealed class ApiControllerAttribute : Attribute;

            [AttributeUsage(AttributeTargets.Class)]
            internal sealed class RouteAttribute(string template) : Attribute
            {
                public string Template { get; } = template;
            }

            [AttributeUsage(AttributeTargets.Method)]
            internal sealed class HttpGetAttribute(string template) : Attribute
            {
                public string Template { get; } = template;
            }

            [ApiController]
            [Route("api/users")]
            public sealed class UsersController
            {
                [HttpGet("{id}")]
                public UserDto GetUser(string id) => new(id, $"{id}@example.com");
            }

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, Client), """
            // @generated from web/openapi.json - do not edit by hand
            export interface UserDto {
                displayName: string;
                email: string;
            }

            export async function fetchUser(id: string): Promise<UserDto> {
                const response = await fetch(`/api/users/${id}`);
                return (await response.json()) as UserDto;
            }

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, Artifact), """
            {
              "openapi": "3.0.0",
              "info": { "title": "Fixture API", "version": "1.0.0" },
              "paths": {
                "/api/users/{id}": {
                  "get": {
                    "operationId": "getUser",
                    "responses": {
                      "200": {
                        "description": "The user",
                        "content": {
                          "application/json": {
                            "schema": { "$ref": "#/components/schemas/UserDto" }
                          }
                        }
                      }
                    }
                  }
                }
              },
              "components": {
                "schemas": {
                  "UserDto": {
                    "type": "object",
                    "required": ["displayName", "email"],
                    "properties": {
                      "displayName": { "type": "string" },
                      "email": { "type": "string" }
                    }
                  }
                }
              }
            }

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "web", "package.json"), """
            {
              "name": "cross-stack-web",
              "private": true,
              "type": "module",
              "devDependencies": { "typescript": "^5.5.0" }
            }

            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "web", "tsconfig.json"), """
            {
              "compilerOptions": {
                "target": "ES2022",
                "module": "ESNext",
                "moduleResolution": "bundler",
                "strict": true,
                "skipLibCheck": true,
                "noEmit": true,
                "types": []
              },
              "include": ["*.ts"]
            }

            """);
        await Run("git", "add", "-A");
        await Run("git", "-c", "user.email=evals@fuse.local", "-c", "user.name=fuse evals", "commit", "-qm", "cross-stack fixture");
        return directory;
    }

    /// <summary>Measures the inventory and reach probes on <paramref name="repo"/> and returns the result file's content.</summary>
    public static async Task<object> RunAsync(EvalRepo repo)
    {
        var inventory = Inventory(repo.Root);
        var probes = new List<CrossStackProbe>();

        var graph = await repo.FuseTimedAsync("graph", "--json");
        probes.Add(new CrossStackProbe(
            "graph-holds-both-stacks",
            graph.Output.Contains("UserDto.cs", StringComparison.OrdinalIgnoreCase)
                && graph.Output.Contains("client.ts", StringComparison.OrdinalIgnoreCase),
            graph.Milliseconds));
        probes.Add(await ImpactProbeAsync(repo, "impact-dto-to-client", Dto, "client.ts"));
        probes.Add(await ImpactProbeAsync(repo, "impact-client-to-dto", Client, "UserDto.cs"));
        probes.Add(await ImpactProbeAsync(repo, "impact-artifact-to-dto", Artifact, "UserDto.cs"));

        var dtoPath = Path.Combine(repo.Root, Dto);
        var dtoBytes = await File.ReadAllBytesAsync(dtoPath);
        bool staleReported;
        double staleMs;
        try
        {
            var dtoText = await File.ReadAllTextAsync(dtoPath);
            await File.WriteAllTextAsync(dtoPath, dtoText.Replace("DisplayName", "FullName", StringComparison.Ordinal));
            var check = await repo.FuseTimedAsync("check", Dto);
            staleMs = check.Milliseconds;
            staleReported = check.Output.Contains("client.ts", StringComparison.OrdinalIgnoreCase)
                || check.Output.Contains("openapi", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await File.WriteAllBytesAsync(dtoPath, dtoBytes);
            await repo.FuseAsync("check", Dto);
        }

        probes.Add(new CrossStackProbe("dto-break-names-client-or-artifact", staleReported, staleMs));
        var treeClean = await repo.IsCleanAsync();
        var failures = new List<string>();
        foreach (var extension in new[] { ".cs", ".ts", ".json" })
        {
            if (inventory[extension] == 0)
                failures.Add($"inventory holds no {extension} file");
        }

        foreach (var probe in probes.Where(p => p.Name != "dto-break-names-client-or-artifact" && !p.Found))
            failures.Add($"{probe.Name}: the named file was not in the answer");
        if (!treeClean)
            failures.Add("the tree is not clean after the suite");
        Console.WriteLine($"[cross-stack] inventory {string.Join(", ", inventory.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key} {p.Value}"))}: " +
            string.Join("; ", probes.Select(p => $"{p.Name} {(p.Found ? "found" : "missed")} ({p.Milliseconds:0} ms)")) +
            $"; gate {(failures.Count == 0 ? "passed" : "failed: " + string.Join("; ", failures))}");
        return new CrossStackResult(
            "cross-stack", repo.Name, await repo.HeadAsync(), await repo.VersionAsync(), inventory, probes,
            treeClean, failures.Count == 0, failures);
    }

    /// <summary>One reach probe: what it asked, whether the answer named the file it looked for, and its wall time.</summary>
    internal sealed record CrossStackProbe(string Name, bool Found, double Milliseconds);

    /// <summary>The cross-stack result file's content: the file inventory by extension, every probe, and the gate verdict.</summary>
    internal sealed record CrossStackResult(
        string Suite, string Repo, string Commit, string FuseBuild, IReadOnlyDictionary<string, int> Inventory,
        IReadOnlyList<CrossStackProbe> Probes, bool TreeCleanAfter, bool GatePassed, IReadOnlyList<string> GateFailures);

    /// <summary>One <c>fuse impact --json</c> probe: whether the answer for <paramref name="from"/> names <paramref name="want"/>.</summary>
    private static async Task<CrossStackProbe> ImpactProbeAsync(EvalRepo repo, string name, string from, string want)
    {
        var run = await repo.FuseTimedAsync("impact", from, "--json");
        return new CrossStackProbe(name, run.Output.Contains(want, StringComparison.OrdinalIgnoreCase), run.Milliseconds);
    }

    /// <summary>Source files under <paramref name="root"/> counted by extension, excluding build output, dependencies and the git folder.</summary>
    private static Dictionary<string, int> Inventory(string root)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [".cs"] = 0,
            [".ts"] = 0,
            [".svelte"] = 0,
            [".json"] = 0,
        };
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var segments = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar);
            if (segments.Any(s => s is "bin" or "obj" or "node_modules" or ".git"))
                continue;
            var extension = Path.GetExtension(file);
            if (counts.TryGetValue(extension, out var count))
                counts[extension] = count + 1;
        }

        return counts;
    }
}
