using System.Text;
using Fuse.Paths;
namespace Fuse.Harnesses.Setup;

/// <summary>
///     The Fuse section <c>fuse init --instructions</c> writes into the instruction files agents read: <c>AGENTS.md</c>,
///     created when missing, and <c>CLAUDE.md</c> and <c>GEMINI.md</c> when they exist. The section sits between
///     <see cref="Begin"/> and <see cref="End"/>; a later run replaces only what is between them and leaves the rest of
///     the file as it is.
/// </summary>
/// <remarks>
///     Claude Code reads <c>CLAUDE.md</c>, and reads <c>AGENTS.md</c> only when there is no <c>CLAUDE.md</c>, so a
///     <c>CLAUDE.md</c> that imports <c>@AGENTS.md</c> already has the section and gets no second copy. Gemini CLI reads
///     <c>GEMINI.md</c> by default.
/// </remarks>
internal static class InstructionsFile
{
    /// <summary>The line that opens Fuse's section.</summary>
    public const string Begin = "<!-- fuse:begin -->";

    /// <summary>The line that closes Fuse's section.</summary>
    public const string End = "<!-- fuse:end -->";

    /// <summary>What the section tells an agent, between the markers.</summary>
    internal const string Section = """
        ## Fuse

        This repository uses [Fuse](https://fuse.codes) to check .NET changes. Its hooks run on their own; these commands are for when you need them.

        Day to day

        - After each edit, the post-edit hook reports the compiler errors that edit introduced. Fix them before you move on.
        - `fuse check` reports the errors the working tree has that HEAD does not, across the files a changed declaration reaches.
        - `fuse check <paths>` checks only the changed files under the named files, directories or patterns and what they reach. `--brief` adds a repair packet to each error.
        - `fuse check` names the changed non-C# files, which the repository's other gates cover.
        - `fuse test` runs the tests your changes affect. `dotnet test` is rewritten to it, and `fuse test --all` runs every test.
        - `fuse test --all --project <path>` and `fuse test --all --solution <path>` run every test in one project or solution.
        - `fuse test` leaves out the test projects that need a container runtime when none answers. Start Docker or Podman to run them.
        - `fuse build` replaces `dotnet build`: it prints only the errors, and waits for another agent's build instead of colliding with it.
        - `fuse build <same arguments> --all-errors` replays every error from the finished build. `fuse build --changed` builds only the projects that own changed files and their dependents.
        - After editing a `.csproj` file or `Directory.Packages.props`, run `dotnet restore` (or `fuse build`). Fuse never restores, and reloads once `obj/project.assets.json` updates.

        Navigate and refactor

        - `fuse find <query> [--types] [--derived <base>]` searches Fuse's syntax index for declarations without compiling; add `--all` (or `--docs`, `--specs`, `--sql`, `--frontend`) to search TypeScript/Svelte, YAML specs, Markdown docs, and SQL migrations together. `fuse outline <paths...>` prints the declarations in files, directories or patterns; `--types` prints one line per type, and `--project <name>` outlines one project.
        - `fuse refs --at <path:line:col>` (or `--symbol <name>`) prints where a symbol is defined, implemented and referenced. `--callers` keeps only call sites (add `--depth <n>` for transitive callers across interfaces), and `--kind <kind>` one reference kind.
        - `fuse path <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>]` traces shortest multi-hop call and dependency paths across projects and interface boundaries.
        - `fuse graph` prints the project dependency graph, its coupling clusters and its test ownership. `fuse impact <paths...>` (or `--symbol <name>`) prints affected projects, files, symbols, test projects, and cross-asset references.
        - Search with `fuse find` before you fall back to a raw text grep for a C# symbol: the index answers without a compile.
        - `fuse refactor` previews `rename`, `move`, `adjust-namespaces`, `fix-usings` and `batch` without editing anything. Add `--apply` to write the previewed changes.
        - `fuse fix [paths...]` previews deterministic auto-fixes for introduced compiler errors (missing or unused usings, interface stubs, unambiguous member typos, `async` signatures). Add `--apply` to write the verified fixes. `fuse gate --autofix` runs the same fixes for a session, then rechecks.
        - `fuse brief <paths...>` prints a byte-budgeted context pack for a worker slice: owned files and projects, referenced type outlines, test fixtures, and active frozen guards.
        - `fuse partition [paths...]` splits files into conflict-free parallel worker slices and execution waves, and can emit session and guard files.
        - `fuse judge --combine <patch-or-worktree...>` evaluates candidates together in memory. Add `--bisect` to isolate the clean subset when the combination has errors, and `--test` to run affected tests on a clean combination before writing anything.

        Several agents

        - Subagents with hooks are isolated automatically: each is told only the errors its own edits cause.
        - A worker without hooks registers with `fuse session begin <name> --paths <paths...> --pid <pid>`, which the launcher runs for it.
        - Check a worker with `fuse gate --session <name>`, list sessions with `fuse session list`, and end a worker with `fuse session end <name>`.
        - A worker without hooks sets `FUSE_SESSION=<name>` before `fuse check`, `fuse test` or `fuse mcp`, so it is told only its own errors. A check that names files credits them to it.
        - An orchestrator sets `FUSE_SESSION=judge` for its checks after workers finish.
        - Parallel workers verify with `fuse gate --session <name>` (add `--autofix` for unambiguous fixes and `--test` for affected tests) or `fuse check <paths>`, and use coalesced `fuse build` when a build is needed. Do not loop raw `dotnet build` commands; they collide with other workers and lose Fuse's introduced-error reporting.

        Keeping it fast

        - Read https://fuse.codes/docs/best-practices for keeping checks fast.
        - Commit finished work so uncommitted files stay well under 500. Past 500 a check skips its kept answer.
        - In tests, find the repository root with `[CallerFilePath]`, not by walking up from `AppContext.BaseDirectory`.
        - Keep template and fixture projects out of the tree with `.fuseignore` or `.template.config`.
        - `fuse status` shows the tree size, the sessions and memory.
        - Run `fuse slim` before a heavy external build. Run `fuse stop` when the engine stops answering.
        """;

    /// <summary>The instruction files, relative to the root, that get the section.</summary>
    public static List<string> FilesFor(RepoRoot root)
    {
        var files = new List<string> { "AGENTS.md" };
        var claude = Path.Combine(root.Path, "CLAUDE.md");
        if (File.Exists(claude) && !File.ReadAllText(claude).Contains("@AGENTS.md", StringComparison.Ordinal))
            files.Add("CLAUDE.md");
        if (File.Exists(Path.Combine(root.Path, "GEMINI.md")))
            files.Add("GEMINI.md");
        return files;
    }

    /// <summary>
    ///     Puts the section in <paramref name="relative"/>: between the markers when the file has them, at its end when it
    ///     has none, or as the whole file when it does not exist. The file's own line endings are kept.
    /// </summary>
    internal static WrittenFile Write(RepoRoot root, string relative)
    {
        var path = Path.Combine(root.Path, relative);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var newline = existing is not null && existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        // The section's own line endings follow the checkout of this source file, so they are normalized first.
        var block = string.Join(newline, [Begin, .. Section.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'), End]);
        string content;
        if (existing is null)
        {
            content = block + newline;
        }
        else
        {
            var start = existing.IndexOf(Begin, StringComparison.Ordinal);
            var end = start < 0 ? -1 : existing.IndexOf(End, start, StringComparison.Ordinal);
            if (start >= 0 && end >= 0)
            {
                content = existing[..start] + block + existing[(end + End.Length)..];
            }
            else
            {
                var text = new StringBuilder(existing.TrimEnd('\r', '\n'));
                if (text.Length > 0)
                    text.Append(newline).Append(newline);
                content = text.Append(block).Append(newline).ToString();
            }
        }

        return SettingsFile.WriteText(root, path, content);
    }

    /// <summary>The instruction files, relative to the root, that <c>fuse uninit</c> looks for the section in.</summary>
    public static readonly IReadOnlyList<string> AllFiles = ["AGENTS.md", "CLAUDE.md", "GEMINI.md"];

    /// <summary>
    ///     Takes the section, markers included, out of <paramref name="relative"/>, with the blank lines <see cref="Write"/>
    ///     put before it, and keeps the rest of the file. A file left with nothing but whitespace is deleted, as the one
    ///     <see cref="Write"/> created. Returns the file, or null when it has no section.
    /// </summary>
    internal static WrittenFile? Remove(RepoRoot root, string relative)
    {
        var path = Path.Combine(root.Path, relative);
        if (!File.Exists(path))
            return null;
        var existing = File.ReadAllText(path);
        var start = existing.IndexOf(Begin, StringComparison.Ordinal);
        var end = start < 0 ? -1 : existing.IndexOf(End, start, StringComparison.Ordinal);
        if (start < 0 || end < 0)
            return null;

        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var before = existing[..start].TrimEnd('\r', '\n');
        var after = existing[(end + End.Length)..].TrimStart('\r', '\n');
        var content = before.Length == 0 ? after : after.Length == 0 ? before + newline : before + newline + newline + after;
        return string.IsNullOrWhiteSpace(content) ? SettingsFile.Delete(root, path) : SettingsFile.WriteText(root, path, content);
    }
}
