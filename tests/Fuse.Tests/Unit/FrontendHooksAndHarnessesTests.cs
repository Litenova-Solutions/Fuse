using System.Text.Json.Nodes;
using Fuse.Harnesses.Adapters;
using Fuse.Harnesses.Setup;
using Fuse.Hooks;
using Fuse.Protocol.Transport;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     Wave 4 hook and harness fixes: post-edit hooks accept frontend sources, quoted or commented command text is
///     never rewritten, the frontend check and test commands rewrite to their Fuse answers, per-session hook state is
///     written atomically with bounded retention, a multi-repository edit is grouped by repository, the stop wait is
///     partitioned across the repositories a session touched, a missing restore repeats no more than an error answer,
///     and the Muse bundle, Claude Code grants, Cursor matcher and frontend-only <c>fuse init</c> match what each
///     harness reads.
/// </summary>
public class FrontendHooksAndHarnessesTests
{
    // Quoted, commented and escaped text is argument text, not a command segment: a mention of a rewritten command
    // inside it is left exactly as written, while the same command outside quotes still rewrites.
    [Theory]
    [InlineData("echo \"x; dotnet test\"")]
    [InlineData("echo 'x; dotnet test'")]
    [InlineData("echo \"dotnet test\"")]
    [InlineData("echo hi # dotnet test")]
    [InlineData("echo a\\; dotnet test")]
    [InlineData("git commit -m \"run tsc --noEmit; vitest run\"")]
    public void A_command_mentioned_in_quotes_a_comment_or_an_escape_is_not_rewritten(string command)
    {
        Assert.Null(CommandRewriter.Rewrite(command));
    }

    [Theory]
    [InlineData("echo \"a && dotnet build\" && dotnet build", "echo \"a && dotnet build\" && fuse build --from-rewrite")]
    [InlineData("echo hi; dotnet test", "echo hi; fuse test --from-rewrite")]
    [InlineData("# dotnet test\ndotnet build", "# dotnet test\nfuse build --from-rewrite")]
    [InlineData("echo 'it'\"'\"'s dotnet test'; dotnet build", "echo 'it'\"'\"'s dotnet test'; fuse build --from-rewrite")]
    public void A_command_outside_quotes_still_rewrites_when_quoted_text_mentions_one(string command, string expected)
    {
        Assert.Equal(expected, CommandRewriter.Rewrite(command));
    }

    // The frontend forms Fuse can honor: a bare check with plain paths, and a test run with plain paths. The consumed
    // marker (--noEmit, vitest's run) is dropped; fuse check takes no --from-rewrite, so none is added to a check.
    [Theory]
    [InlineData("svelte-check", "fuse check")]
    [InlineData("svelte-check src/lib", "fuse check src/lib")]
    [InlineData("npx svelte-check", "fuse check")]
    [InlineData("tsc --noEmit", "fuse check")]
    [InlineData("tsc --noEmit src/a.ts", "fuse check src/a.ts")]
    [InlineData("npx tsc --noEmit", "fuse check")]
    [InlineData("pnpm exec tsc --noEmit src/a.ts", "fuse check src/a.ts")]
    [InlineData("vitest run", "fuse test --from-rewrite")]
    [InlineData("vitest run src/a.test.ts", "fuse test --from-rewrite src/a.test.ts")]
    [InlineData("pnpm vitest run", "fuse test --from-rewrite")]
    [InlineData("pnpm exec vitest run src/a.test.ts", "fuse test --from-rewrite src/a.test.ts")]
    [InlineData("yarn vitest run", "fuse test --from-rewrite")]
    [InlineData("npm run build && vitest run", "npm run build && fuse test --from-rewrite")]
    [InlineData("false || tsc --noEmit", "false || fuse check")]
    public void Frontend_check_and_test_commands_rewrite_to_the_fuse_command(string command, string expected)
    {
        Assert.Equal(expected, CommandRewriter.Rewrite(command));
    }

    [Fact]
    public void A_frontend_test_rewrite_carries_the_session_like_a_dotnet_test()
    {
        Assert.Equal(
            "fuse test --from-rewrite --session claude:a1/agent-2 src/a.test.ts",
            CommandRewriter.Rewrite("vitest run src/a.test.ts", "claude:a1/agent-2"));
        Assert.Equal(
            "fuse test --from-rewrite src/a.test.ts",
            CommandRewriter.Rewrite("vitest run src/a.test.ts", "a b"));
    }

    // Forms Fuse cannot honor verbatim (options fuse check and fuse test refuse, a tsc that emits, a vitest watch)
    // run as written: no rewrite is the safe rewrite.
    [Theory]
    [InlineData("tsc")]
    [InlineData("tsc -p tsconfig.json --noEmit")]
    [InlineData("tsc --noEmit --strict src/a.ts")]
    [InlineData("svelte-check --tsconfig ./tsconfig.json")]
    [InlineData("svelte-check --compiler-warnings error")]
    [InlineData("vitest")]
    [InlineData("vitest watch src/a.test.ts")]
    [InlineData("vitest run --coverage")]
    [InlineData("npm run check")]
    [InlineData("pnpm run build")]
    public void A_frontend_form_fuse_cannot_honor_is_left_as_written(string command)
    {
        Assert.Null(CommandRewriter.Rewrite(command));
        Assert.Null(CommandRewriter.RewriteWhole(command));
    }

    [Theory]
    [InlineData("svelte-check", "fuse check")]
    [InlineData("svelte-check src/lib", "fuse check src/lib")]
    [InlineData("npx tsc --noEmit", "fuse check")]
    [InlineData("vitest run", "fuse test --from-rewrite")]
    [InlineData("pnpm exec vitest run src/a.test.ts", "fuse test --from-rewrite src/a.test.ts")]
    public void A_frontend_command_that_is_one_plain_invocation_rewrites_whole(string command, string expected)
    {
        Assert.Equal(expected, CommandRewriter.RewriteWhole(command));
    }

    [Fact]
    public void A_frontend_command_with_anything_besides_the_invocation_does_not_rewrite_whole()
    {
        Assert.Null(CommandRewriter.RewriteWhole("tsc --noEmit && echo done"));
        Assert.Null(CommandRewriter.RewriteWhole("vitest run src/a.test.ts\n"));
        Assert.Null(CommandRewriter.RewriteWhole("npx tsc --noEmit --strict"));
    }

    // A JSON null where a harness usually sends a path names no file. It is skipped in every spelling, so the files
    // the well-formed fields name are still edited files and no post-edit check is lost to a throw.
    [Fact]
    public void Null_edited_file_fields_are_skipped_not_thrown_on()
    {
        var payload = HookPayload.Parse(
            """{"cwd":"/repo","tool_input":{"file_path":null,"filePath":null,"path":"src/A.ts","notebook_path":null,"patchText":null,"command":null}}""");
        Assert.Equal([Path.GetFullPath(Path.Combine("/repo", "src/A.ts"))], payload.EditedFiles());
        Assert.Empty(HookPayload.Parse("""{"cwd":"/repo","tool_input":{"file_path":null}}""").EditedFiles());
        Assert.Empty(HookPayload.Parse("""{"cwd":"/repo","file_path":null,"tool_input":{}}""").EditedFiles());
    }

    [Fact]
    public void A_tool_input_string_that_is_no_object_is_no_tool_input()
    {
        Assert.Empty(HookPayload.Parse("""{"cwd":"/repo","toolArgs":"null"}""").EditedFiles());
        Assert.Empty(HookPayload.Parse("""{"cwd":"/repo","toolArgs":"[{\"file_path\":\"src/A.cs\"}]"}""").EditedFiles());
        Assert.Equal(
            [Path.GetFullPath(Path.Combine("/repo", "src/A.cs"))],
            HookPayload.Parse("""{"cwd":"/repo","toolArgs":"null","tool_input":{"path":"src/A.cs"}}""").EditedFiles());
    }

    /// <summary>One session's hook state in a temp directory, deleted whole when the test ends.</summary>
    private static void InTempDirectory(Action<string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-hooks-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            test(directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string HexOf(string fileName)
    {
        var name = Path.GetFileName(fileName);
        var open = name.LastIndexOf('-');
        var start = open < 0 ? 0 : open + 1;
        var close = name.IndexOf('.', start);
        return close < 0 ? name[start..] : name[start..close];
    }

    [Fact]
    public void Session_state_files_are_named_by_a_128_bit_hash() =>
        InTempDirectory(directory =>
        {
            var blocked = Directory.GetFiles(directory, "stop-blocked-*.json");
            BlockedStops.Save(directory, "claude:a", BlockedStops.StopFor([], null, DateTimeOffset.UtcNow));
            BlockedStops.NoteWritten(directory, "claude:a", ["Lib/Calc.cs"], DateTimeOffset.UtcNow);
            var roots = SessionRoots.FileFor(directory, "claude:a");
            SessionRoots.Record(directory, "claude:a", "/repos/one");

            Assert.Empty(blocked);
            var blockedFile = Assert.Single(Directory.GetFiles(directory, "stop-blocked-*.json"));
            Assert.All([HexOf(blockedFile), HexOf(Assert.Single(Directory.GetFiles(directory, "stop-written-*.tsv"))), HexOf(roots)],
                hex =>
                {
                    Assert.Equal(32, hex.Length);
                    Assert.All(hex, c => Assert.True(c is >= '0' and <= '9' or >= 'a' and <= 'f'));
                });
            // No temporary file is left beside any of them once the write lands.
            Assert.Empty(Directory.GetFiles(directory, "*.tmp", SearchOption.AllDirectories));
        });

    [Fact]
    public void A_missing_restore_blocks_once_and_lets_the_same_stop_through()
    {
        var blockedAt = new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);
        var restore = "fuse: restore needed: run `dotnet restore Lib/Lib.csproj`";
        var held = BlockedStops.RestoreStopFor(restore, blockedAt);
        var none = new HashSet<string>(StringComparer.Ordinal);

        Assert.True(BlockedStops.IsRestoreRepeat(held, restore, none));
        Assert.False(BlockedStops.IsRestoreRepeat(held, "fuse: restore needed: run `dotnet restore App/App.csproj`", none));
        Assert.False(BlockedStops.IsRestoreRepeat(held, restore, new HashSet<string>(StringComparer.Ordinal) { "Lib/Calc.cs" }));
        Assert.False(BlockedStops.IsRestoreRepeat(null, restore, none));
    }

    [Fact]
    public void The_written_history_is_compacted_to_one_line_per_path_and_bounded() =>
        InTempDirectory(directory =>
        {
            var at = new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);
            BlockedStops.NoteWritten(directory, "claude:a", ["Lib/Calc.cs", "Lib/Other.cs"], at);
            BlockedStops.NoteWritten(directory, "claude:a", ["Lib/Calc.cs"], at.AddMinutes(5));

            var written = Assert.Single(Directory.GetFiles(directory, "stop-written-*.tsv"));
            Assert.Equal(2, File.ReadAllLines(written).Length);
            Assert.Equal(["Lib/Calc.cs", "Lib/Other.cs"], BlockedStops.AllWritten(directory, "claude:a").Order(StringComparer.Ordinal));
            Assert.Equal(["Lib/Calc.cs"], BlockedStops.WrittenSince(directory, "claude:a", at.AddMinutes(1)).Order(StringComparer.Ordinal));

            var many = Enumerable.Range(0, BlockedStops.MaxWrittenPaths + 16).Select(n => $"src/F{n}.cs").ToList();
            BlockedStops.NoteWritten(directory, "claude:long", many, at);
            var longWritten = Directory.GetFiles(directory, "stop-written-*.tsv")
                .Single(f => File.ReadAllText(f).Contains("src/F0.cs", StringComparison.Ordinal)
                             || File.ReadAllText(f).Contains($"src/F{BlockedStops.MaxWrittenPaths + 15}.cs", StringComparison.Ordinal));
            Assert.Equal(BlockedStops.MaxWrittenPaths, File.ReadAllLines(longWritten).Length);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        });

    [Fact]
    public void Session_roots_keep_at_most_max_roots_dropping_the_oldest() =>
        InTempDirectory(directory =>
        {
            for (var n = 0; n < SessionRoots.MaxRoots + 8; n++)
                SessionRoots.Record(directory, "claude:a", $"/repos/r{n}");

            var roots = SessionRoots.Read(directory, "claude:a");
            Assert.Equal(SessionRoots.MaxRoots, roots.Count);
            Assert.Equal("/repos/r8", roots[0]);
            Assert.Equal($"/repos/r{SessionRoots.MaxRoots + 7}", roots[^1]);
            // Recording a held root writes nothing and changes nothing.
            SessionRoots.Record(directory, "claude:a", "/repos/r8");
            Assert.Equal(roots, SessionRoots.Read(directory, "claude:a"));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp", SearchOption.AllDirectories));
        });

    [Fact]
    public void Edited_files_group_by_their_own_repository_in_first_seen_order()
    {
        using var first = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        using var second = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["web/package.json"] = "{ }" });
        var stray = Path.Combine(Path.GetTempPath(), "fuse-hooks-stray-" + Guid.NewGuid().ToString("N"), "A.cs");

        var groups = HookCommand.GroupEditedByRoot([
            first.Full("Lib/A.cs"),
            stray,
            second.Full("src/b.ts"),
            first.Full("Lib/B.cs"),
            "A.cs",
        ]);

        Assert.Equal(2, groups.Count);
        Assert.Equal(first.Root.Path, groups[0].Root.Path);
        Assert.Equal([first.Full("Lib/A.cs"), first.Full("Lib/B.cs")], groups[0].Files);
        Assert.Equal(second.Root.Path, groups[1].Root.Path);
        Assert.Equal([second.Full("src/b.ts")], groups[1].Files);
        Assert.Empty(HookCommand.GroupEditedByRoot([stray, "A.cs"]));
    }

    [Fact]
    public void The_stop_wait_is_partitioned_across_the_repositories_left_to_check()
    {
        var started = 1_000_000;
        // One repository gets the whole wait; two split what is left equally; a spent wait shares nothing.
        Assert.Equal(HookCommand.LongWait, HookCommand.StopShareFor(1, started, started));
        Assert.Equal(HookCommand.LongWait / 2, HookCommand.StopShareFor(2, started, started));
        Assert.Equal(HookCommand.LongWait / 4, HookCommand.StopShareFor(4, started, started));
        Assert.Equal(TimeSpan.Zero, HookCommand.StopShareFor(2, started, started + (long)HookCommand.LongWait.TotalMilliseconds));
        Assert.Equal(TimeSpan.Zero, HookCommand.StopShareFor(0, started, started));
        // A fast first check leaves its unused share behind: after a tenth of the wait, one repository left gets the rest.
        var tenth = (long)(HookCommand.LongWait.TotalMilliseconds / 10);
        Assert.Equal(HookCommand.LongWait - TimeSpan.FromMilliseconds(tenth), HookCommand.StopShareFor(1, started, started + tenth));
    }

    [Fact]
    public void A_settings_write_leaves_no_temporary_beside_the_file()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["App/App.csproj"] = "<Project />" });
        var path = repo.Full(".claude/settings.json");

        var first = SettingsFile.Write(repo.Root, path, new JsonObject());
        var second = SettingsFile.Write(repo.Root, path, new JsonObject());

        Assert.True(first.Changed);
        Assert.False(second.Changed);
        Assert.Empty(Directory.GetFiles(repo.Full(".claude"), "*.tmp"));
    }

    [Fact]
    public void The_muse_bundle_stamps_the_product_version_and_registers_the_mcp_server()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/App.csproj"] = "<Project />",
            [".muse/.keep"] = "",
        });
        new MuseCode().RegisterHooks(repo.Root);

        var manifest = JsonNode.Parse(repo.Read(".muse/plugins/fuse/.muse-plugin/plugin.json"))!.AsObject();
        Assert.Equal(EngineVersion.Product, manifest["version"]!.GetValue<string>());
        var servers = manifest["capabilities"]!["mcpServers"]!.AsArray();
        var server = Assert.Single(servers)!.AsObject();
        Assert.Equal("fuse", server["id"]!.GetValue<string>());
        Assert.Equal("stdio", server["transport"]!.GetValue<string>());
        Assert.Equal(["fuse", "mcp"], server["command"]!.AsArray().Select(a => a!.GetValue<string>()));
    }

    [Theory]
    [InlineData("fuse_check", true)]
    [InlineData("mcp__fuse__fuse_check", true)]
    [InlineData("mcp__plugin_fuse_fuse__fuse_check", true)]
    [InlineData("mcp__plugin_fuse_fuse__fuse_inspect", true)]
    [InlineData("fuse_test", false)]
    [InlineData("fuse_build", false)]
    [InlineData("edit_file", false)]
    public void Only_fuse_mcp_calls_that_write_no_source_fast_path(string? tool, bool readOnly)
    {
        Assert.Equal(readOnly, MuseCode.IsReadOnlyTool(tool));
    }

    [Fact]
    public void Claude_code_grants_the_read_only_commands_and_uninit_removes_them()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/App.csproj"] = "<Project />",
            [".claude/settings.json"] = """{ "permissions": { "allow": [ "Bash(dotnet:*)" ] } }""",
        });
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, InitCommand.Run(repo.Root.Path, output, error));

        var settings = JsonNode.Parse(repo.Read(".claude/settings.json"))!.AsObject();
        var allow = settings["permissions"]!["allow"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();
        Assert.Equal(
            [
                "Bash(dotnet:*)", "Bash(fuse build:*)", "Bash(fuse test:*)", "Bash(fuse outline:*)", "Bash(fuse refs:*)",
                "Bash(fuse check:*)", "Bash(fuse gate:*)", "Bash(fuse brief:*)", "Bash(fuse partition:*)",
                "Bash(fuse plan:*)", "Bash(fuse status:*)",
            ],
            allow);

        Assert.NotNull(new ClaudeCode().RemoveHooks(repo.Root));
        var after = JsonNode.Parse(repo.Read(".claude/settings.json"))!.AsObject();
        var remaining = after["permissions"]!["allow"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();
        Assert.Equal(["Bash(dotnet:*)"], remaining);
    }

    [Fact]
    public void Cursor_post_edit_matches_write_and_str_replace()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/App.csproj"] = "<Project />",
            [".cursor/rules.md"] = "x",
        });
        new Cursor().RegisterHooks(repo.Root);

        var settings = JsonNode.Parse(repo.Read(".cursor/hooks.json"))!.AsObject();
        var post = Assert.Single(settings["hooks"]!["postToolUse"]!.AsArray())!.AsObject();
        Assert.Equal("Write|StrReplace", post["matcher"]!.GetValue<string>());
        Assert.Equal("fuse hook cursor post-edit", post["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_frontend_only_repository_probes_frontend_and_inits()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"web\" }",
            ["src/index.ts"] = "export const answer = 42;",
        });

        var probe = await InitOperation.ProbeAsync(repo.Root, TestContext.Current.CancellationToken);
        Assert.False(probe.HasCSharpProjects);
        Assert.True(probe.HasFrontendProjects);
        Assert.True(probe.HasAnyProjects);
        Assert.IsType<ClaudeCode>(Assert.Single(InitOperation.HarnessesFor(repo.Root)));

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, InitCommand.Run(repo.Root.Path, output, error));
        Assert.True(File.Exists(repo.Full(".claude/settings.json")));
    }

    [Fact]
    public async Task A_mixed_repository_probes_both_project_kinds()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Lib.csproj"] = "<Project />",
            ["web/package.json"] = "{ \"name\": \"web\" }",
        });

        var probe = await InitOperation.ProbeAsync(repo.Root, TestContext.Current.CancellationToken);
        Assert.True(probe.HasCSharpProjects);
        Assert.True(probe.HasFrontendProjects);
        Assert.True(probe.HasAnyProjects);
    }

    [Fact]
    public async Task A_repository_with_neither_project_kind_probes_neither_and_init_refuses_it()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["README.md"] = "notes" });

        var probe = await InitOperation.ProbeAsync(repo.Root, TestContext.Current.CancellationToken);
        Assert.False(probe.HasAnyProjects);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, InitCommand.Run(repo.Root.Path, output, error));
        Assert.Contains("no C# projects", error.ToString(), StringComparison.Ordinal);
    }
}
