namespace Fuse.Cli;

/// <summary>The usage block of every subcommand except the hook, whose usage the hook command prints itself, and the top-level one. <c>--help</c> prints one to standard output and exits 0; a usage failure prints one to standard error and exits 2, except <c>fuse init</c>, <c>fuse uninit</c> and <c>fuse session</c>, which print their own short usage line, and combined <c>fuse test</c> scopes, which print only their refusal.</summary>
internal static class CommandUsage
{
    internal const string Top = """
        fuse - warm .NET and frontend workspace engine for AI coding agents and editors

          fuse init [--instructions]  register Fuse's hooks with the agent harnesses this repository uses
                                    (--instructions: also add a Fuse section to AGENTS.md)
          fuse uninit               remove what fuse init wrote, stop this repository's engine and delete its state
          fuse check [files...] [--max-errors <n>|--all-errors] [--json] [--brief]
                                    errors the working tree has that HEAD does not, across dependent projects
          fuse test [args...] [--clean] [--no-cache] [--max-failures <n>]
                                    run the tests affected by your changes (with args: the tests those dotnet test arguments name)
          fuse test --all           run every test
          fuse test --failed        rerun the tests that failed in the last recorded run
          fuse build [args...] [--max-errors <n>|--all-errors] [--json] [--warnings] [--changed] [--parallel-artifacts] [--msbuild]
                                    dotnet build (or warm Roslyn verification for C#-only worker builds), printing its errors
          fuse fix [paths...] [--session <name>] [--diff] [--apply] [--json]
                                    plan and optionally apply deterministic compiler-verified auto-fixes in memory
          fuse gate [--session <name>] [--brief] [--autofix] [--test] [--max-failures <n>] [--json]
                                    run check (optional auto-fix and affected tests) as one deterministic worker gate
          fuse judge (--combine | --race) <patch-or-worktree...> [--bisect] [--test] [--json]
                                    evaluate candidate patches or worktrees in memory
          fuse brief <paths...> [--budget <bytes>] [--json]
                                    print a token-budgeted, compiler-distilled context pack for a worker slice
          fuse partition [paths...] [--workers <n>] [--emit-sessions <file>] [--emit-guards <file>] [--json]
                                    partition files into conflict-free parallel worker slices and topological waves
          fuse plan compile [<planId>] [scopes...] [--workers <n>] [--scope <path>] [--granularity file|project|folder] [--include-generated] [--json]
                                    compile a multi-agent plan of conflict-free slices in dependency waves
          fuse plan validate|status|next|teardown <planId> [--json]
                                    validate a plan, report its slice states, claim the next ready slice into a
                                    managed worktree slot (with its brief), or tear its pool down
          fuse plan release <planId> <sliceId> [--reason <text>] [--json]
                                    release a claimed slice back to ready and release its slot overlay
          fuse swarm verify <planId> [--wave <n>] [--slice <id>...] [--no-tests] [--json]
                                    judge claimed slices in memory and mark them verified or rework
          fuse swarm land <planId> [--apply] [--no-tests] [--json]
                                    preview or atomically land verified slices into the main working tree
          fuse swarm run <planId> --runner <spec> [--workers <n>] [--brief <file>] [--rework <n>] [--post-hook <cmd>] [--stall-seconds <n>] [--timeout-seconds <n>] [--land] [--apply] [--no-tests] [--json]
                                    run the continuous work-stealing DAG swarm over the plan's ready slices
          fuse worktree list|prune [--plan <planId>] [--force] [--json]
                                    list managed worktree pool slots, or prune the slots a crash left behind
          fuse graph [--json]       print the project DAG, coupling clusters, and test ownership map
          fuse impact (<paths...> | --symbol <name>) [--json]
                                    print projects, files, symbols, and test projects affected by the named paths or symbol
          fuse outline <paths...> [--project <name>] [--types] [--json]
                                    print compact C# symbol outlines with line numbers and XML doc summaries
          fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]
                                    search the syntax and asset indexes for C# declarations and non-C# assets without compiling
          fuse refs (--at <path:line:col> | --symbol <name>) [--implementations] [--callers [--depth <n>] | --kind <kind>] [--max <n>] [--json]
                                    find definitions, implementations, overrides, derived types, and references
          fuse path <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>] [--kinds <list>] [--json]
                                    find shortest multi-hop call and dependency paths between two symbols
          fuse refactor <rename|move|adjust-namespaces|fix-usings|batch> [options] [--diff] [--apply]
                                    plan compiler-verified C# refactorings (preview by default; --apply writes disk)
          fuse slim [--json]        ask the running engine to shed transient caches and compact memory
          fuse batch                process NDJSON EngineRequest lines on stdin over one persistent pipe
          fuse status [--json]      show the engine and the changed files
          fuse session begin <name> --paths <pattern> [<pattern>...]
                                    register an external writer as a session for its path patterns
          fuse session end <name>   end the registration
          fuse session list [--json]
                                    list the live session registrations
          fuse session guard <name> (--freeze <pattern>... | --unfreeze)
                                    freeze or unfreeze declaration changes under contract path patterns
          fuse watch (--session <name> | --all) [--json]
                                    stream check answers and guard violations as the engine produces them
          fuse stop [--all]         stop this repository's engine (--all: every engine); the next command starts one
          fuse mcp                  stdio MCP server (12 tools: 6 read-only, 6 read-write)
          fuse lsp [--stdio]        stdio LSP 3.17 language server backed by the shared warm Fuse.Engine daemon
          fuse hook <harness> <event>   the command registered hooks run
        """;

    internal const string Check = """
        fuse check [files...] [--max-errors <n>|--all-errors] [--json] [--brief]
          errors the working tree has that HEAD does not, in the named files, or in every changed file when none
          are named, and in the files of dependent projects that use a changed declaration. A directory or a pattern
          with * or ? checks the changed sources under it and what they reach.
          --max-errors <n>  show at most n errors (default 20)
          --all-errors      show every error
          --json            one JSON object per error on stdout, then the summary line
          --brief           attach compact repair packets (source window, candidate members/overloads, usings, stubs)
        """;

    internal const string Test = """
        fuse test [dotnet test arguments] [--all|--failed] [--clean] [--no-cache] [--max-failures <n>]
          run the tests affected by your changes. With arguments that only say where the tests are, the affected
          tests in that scope; with any other argument, the tests those arguments name.
          --all               run every test in the scope the arguments name (with no scope, every test in the repository)
          --failed            rerun the tests that failed in the last recorded run (cannot be combined with other arguments)
          --clean             bypass cached results; run fresh processes
          --no-cache          bypass cached test results
          --max-failures <n>  stop after n test failures (default: run every selected test)
          Every other argument goes to dotnet test unchanged.
        """;

    internal const string Build = """
        fuse build [dotnet build arguments] [--max-errors <n>|--all-errors] [--json] [--warnings] [--changed] [--parallel-artifacts] [--msbuild]
          dotnet build, printing its errors. Fuse adds -nologo -tl:off -v:q and a file log.
          Fuse options (not passed to dotnet build):
            --max-errors <n>      show at most n errors (default 20)
            --all-errors          show every error
            --json                one JSON object per error on stdout, then the summary line
            --warnings            list the warnings after the errors (default: count only)
            --changed             build only the projects owning files changed since HEAD and their dependents
            --parallel-artifacts  isolate build output under Fuse's state directory so overlapping builds run concurrently
            --msbuild             force real dotnet build instead of warm Roslyn verification
          Every other argument goes to dotnet build unchanged.
        """;

    internal const string Fix = """
        fuse fix [paths...] [--session <name>] [--diff] [--apply] [--json]
          plan deterministic compiler-verified auto-fixes in memory (missing/unused usings, interface stubs,
          unambiguous member typos, and async signatures). Preview is the default; --apply writes verified edits.
          --session <name>  restrict fixes to the named session's files and ownership checks
          --diff            emit a git-style unified diff
          --apply           write the verified fixes to disk (refuses on conflicts or introduced errors)
          --json            print the RefactorPlanReport JSON object
        """;

    internal const string Gate = """
        fuse gate [--session <name>] [--brief] [--autofix] [--test] [--max-failures <n>] [--json]
          run a single deterministic verification pass for a worker: checks introduced errors first, optionally
          auto-fixes unambiguous compiler errors when --autofix is set, and when clean and --test is set, runs
          affected tests with fail-fast --max-failures. Exits 0 green, 1 errors/failures, 2 refusal.
        """;

    internal const string Judge = """
        fuse judge (--combine | --race) <patch-or-worktree...> [--bisect] [--test] [--json]
          evaluate unified diff patches or git worktrees in memory before modifying disk or git.
          --combine           apply all patches onto one combined overlay (with AST 3-way merge) and check it
          --race              evaluate each candidate independently and return a ranked scorecard
          --bisect            isolate the maximal green candidate subset and failing candidates when combine fails
          --test              shadow-test a clean combined fork in memory before writing the working tree
          --json              print the JudgeReport JSON object
        """;

    internal const string Brief = """
        fuse brief <paths...> [--budget <bytes>] [--json]
          print a token-budgeted, compiler-distilled context pack for a worker slice: referenced external type
          outlines, owning test fixtures, project references, and active frozen contract guards.
          --budget <bytes>  maximum output size in bytes (2048 to 131072; default 16384)
          --json            print the BriefReport JSON object
        """;

    internal const string Partition = """
        fuse partition [paths...] [--workers <n>] [--emit-sessions <file>] [--emit-guards <file>] [--json]
          partition C# files into conflict-free parallel worker slices and topological execution waves.
          --workers <n>           maximum parallel worker slices per wave (1 to 64; default 8)
          --emit-sessions <file>  write name<TAB>pattern lines for fuse session begin --from
          --emit-guards <file>    write guard<TAB>pattern lines for shared contract files
          --json                  print the PartitionReport JSON object
        """;

    internal const string Plan = """
        fuse plan compile [<planId>] [scopes...] [--workers <n>] [--scope <path>] [--granularity file|project|folder] [--include-generated] [--json]
        fuse plan validate <planId> [--json]
        fuse plan status <planId> [--rework <sliceId>] [--json]
        fuse plan next <planId> [--budget <bytes>] [--json]
        fuse plan release <planId> <sliceId> [--reason <text>] [--json]
        fuse plan teardown <planId> [--reason <text>] [--json]
          manage a multi-agent plan: compile scoped files into conflict-free slices in dependency waves, validate
          the compiled plan, report each slice state, claim the next ready slice into a managed worktree slot, or
          release or tear it down. next prints the slice id, worktree path, session name, owned files and a brief
          derived from the slot overlay.
          --workers <n>           maximum parallel worker slices per wave, compile only (1 to 256; default 4)
          --scope <path>          a path scope to partition, compile only (repeatable; empty: the whole repository)
          --granularity <grain>   how slices group files, compile only: file, project or folder (default: file)
          --include-generated     keep generated files in scope, compile only (default: skip them)
          --rework <id>           status only: the slice whose rework errors and conflict partners to report
          --budget <bytes>        next only: maximum brief size in bytes (2048 to 131072; default 16384)
          --reason <text>         release and teardown only: recorded with the ledger event
          --json                  print the PlanReport JSON object (next: the claim object)
        """;

    internal const string Swarm = """
        fuse swarm verify <planId> [--wave <n>] [--slice <id>...] [--no-tests] [--json]
        fuse swarm land <planId> [--apply] [--no-tests] [--json]
        fuse swarm run <planId> --runner <spec> [--workers <n>] [--brief <file>] [--rework <n>] [--post-hook <cmd>] [--stall-seconds <n>] [--timeout-seconds <n>] [--land] [--apply] [--no-tests] [--json]
          verify, land, or continuously run multi-agent swarm slices from a compiled plan.
          verify judges the claimed slices of the wave, or of the named --slice ids, in memory against the
          integration worktree, marks clean slices verified, and marks blamed slices for rework. land previews
          (default) or atomically writes (--apply) a verified slice's merged diff into the main working tree,
          checking HEAD and clean-tree preconditions. run claims every ready slice the plan allows, runs one
          worker per claim through a runner preset, verifies each as it finishes, and optionally lands it at
          once with --land.
          --wave <n>               verify only: wave number (default: every wave)
          --slice <id>             verify only: a slice id to verify on its own (repeatable; default: every
                                   completed slice the wave names)
          --apply                  land only: write the landed files to the main working tree (preview by default).
                                   run only: write each landed slice to main, and needs --land
          --no-tests               verify with the compile and analyzer gates only, skipping the shadow tests
          --runner <spec>          run only: workers tried in order, a preset (agentastic, muse, opencode) or
                                   cmd:<executable>, comma-separated (repeatable)
          --workers <n>            run only: maximum parallel workers (default: the plan's compiled worker count)
          --brief <file>           run only: markdown brief prepended to every slice's prompt
          --rework <n>             run only: automatic rework attempts per blamed slice (0 to 5; default 2)
          --post-hook <cmd>        run only: command run in each slice worktree after the worker exits, before verify
          --stall-seconds <n>      run only: inactivity timeout of one worker attempt (30 to 3600; default 300)
          --timeout-seconds <n>    run only: hard timeout of one worker attempt (60 to 7200; default 1200)
          --land                   run only: land each verified slice on the integration ref as soon as it passes
          --json                   print the structured verification, landing or run JSON report
        """;

    internal const string Worktree = """
        fuse worktree list|prune [--plan <planId>] [--force] [--json]
          list the managed worktree pool slots of a plan (or of every plan), reconciled against git worktree list,
          or prune the slots a crash left behind. Pool worktrees live under Fuse local state, never in the main
          working tree; a claimed slot is reset at its next claim, and prune removes a registered slot only with
          --force. Every removal releases the slot engine overlay first.
          --plan <planId>  the plan whose pool to name (default: every plan pool)
          --force          prune only: also remove registered slots
          --json           print the slot list or prune result as one JSON object
        """;

    internal const string Graph = """
        fuse graph [--json]
          query the engine for the project DAG, coupling clusters, and test ownership map.
          --json  print the GraphReport JSON object
        """;

    internal const string Impact = """
        fuse impact (<paths...> | --symbol <name>) [--json]
          query the engine for owning projects, transitive dependents, candidate files, affected symbols, and affected test projects.
          --symbol <name>  compute transitive blast radius for one C# symbol
          --json           print the ImpactReport JSON object
        """;

    internal const string Outline = """
        fuse outline <paths...> [--project <name>] [--types] [--json]
          print compact C# symbol outlines (namespaces, attributes, XML doc summaries, signatures, 1-based line numbers)
          without reading method bodies. Paths may be files, directories, or globs.
          --project <name>  outline every C# source file of the named project
          --types           list only top-level types and line numbers (up to 1000 files)
          --json            print the OutlineReport JSON object
        """;

    internal const string Find = """
        fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]
          search Fuse's syntax index for C# declarations whose name contains <query>, without compiling.
          --types               list only top-level types, one line each
          --derived <baseType>  list the types derived from <baseType>
          --project <name>      search only the named project
          --all                 search C# and non-C# assets (ts/svelte, yaml, markdown, sql) grouped by kind
          --assets <kind>       search specific non-C# asset kinds (ts, svelte, frontend, yaml, specs, markdown, docs, sql)
          --docs                shorthand for --assets markdown
          --specs               shorthand for --assets yaml
          --sql                 shorthand for --assets sql
          --frontend            shorthand for --assets frontend
          --max <n>             show at most n matches
          --json                print the matches as one JSON object
        """;

    internal const string Refs = """
        fuse refs (--at <path:line:col> | --symbol <qualified-name>) [--implementations] [--callers [--depth <n>] | --kind <kind>] [--max <n>] [--json]
          find semantic definitions, implementations, overrides, derived types, and references of one C# symbol.
          --at <path:line:col>       address a symbol by 1-based line and column
          --symbol <qualified-name>  address a symbol by qualified type or member name
          --implementations          expand all interface implementations, overrides, and derived classes
          --callers                  show only call references, one line each
          --depth <n>                transitive caller depth with --callers (1 to 8; default 1)
          --kind <kind>              show one reference kind: call, read, write, type, base, attribute, using, or cref
          --max <n>                  show at most n references (1 to 10000; default 100)
          --json                     print the SymbolRefsReport JSON object
        """;

    internal const string Path = """
        fuse path <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>] [--kinds <list>] [--json]
          find shortest cycle-free call and dependency paths between two symbols across projects and interfaces.
          --max-depth <n>  maximum edges per path (1 to 16; default 6)
          --max-paths <n>  maximum paths to return (1 to 25; default 5)
          --kinds <list>   comma-separated edge kinds: call, implementation, override, type, read, write, attribute
          --json           print the SymbolPathReport JSON object
        """;

    internal const string Refactor = """
        fuse refactor rename (--at <path:line:col> | --symbol <name> | --file <path>) --to <new-name>
                             [--keep-file-name] [--overloads] [--in-comments] [--diff] [--apply] [--allow-errors] [--json]
        fuse refactor move <source-path...> --to <dest-path> [--no-namespace] [--diff] [--apply] [--allow-errors] [--json]
        fuse refactor adjust-namespaces <path...> [--diff] [--apply] [--allow-errors] [--json]
        fuse refactor fix-usings <path...> [--diff] [--apply] [--allow-errors] [--json]
        fuse refactor batch [--file <manifest.json>] [--diff] [--apply] [--allow-errors] [--json]
          plan compiler-verified C# refactorings in memory (preview by default; --apply writes files on the client).
          --diff          emit a git-style unified diff (including rename headers)
          --apply         write the verified edits and moves to disk (refuses on conflicts or errors)
          --allow-errors  allow --apply when compiler errors remain (never bypasses conflicts)
          --json          print the RefactorPlanReport JSON object
        """;

    internal const string Slim = """
        fuse slim [--json]
          ask the running engine to release transient caches and run a compacting Gen2 GC without starting one.
          --json  print one JSON object with reclaimed and working-set memory
        """;

    internal const string Batch = """
        fuse batch
          read NDJSON EngineRequest lines on stdin and stream NDJSON EngineResponse lines on stdout over one
          persistent engine pipe connection.
        """;

    internal const string Stop = """
        fuse stop [--all]
          stop this repository's engine (--all: every engine); the next command starts one.
        """;

    internal const string Status = """
        fuse status [--json]
          show the engine, its memory, the changed files and the tree they make, and the limits past which checks
          slow down.
          --json  one JSON object with the engine, the tree and the limits
        """;

    internal const string Session = """
        fuse session begin <name> [--pid <pid>] --paths <pattern> [<pattern>...]
        fuse session begin --from <file>
        fuse session end <name>
        fuse session list [--json]
        fuse session guard <name> --freeze <pattern> [<pattern>...]
        fuse session guard <name> --unfreeze
          register an external writer as a session for its path patterns, so a judge's stop leaves that writer's
          half-written errors to it; end the registration when the writer stops, or freeze contract patterns.
          --pid       end the registration on its own when that process exits
          --from      register every session a file names, one "<name><TAB><pattern>" per line
          --freeze    mark declaration surfaces under matching patterns as frozen for watch alerts
          --unfreeze  remove frozen contract patterns for the named guard
          list        print each live registration: name, process, path patterns and time left (--json: an array)
          A writer that runs fuse itself can set FUSE_SESSION=<name> instead: fuse check, fuse test and fuse mcp
          then answer as that session, and a check that names files credits them to it.
        """;

    internal const string Init = """
        fuse init [--instructions]
          register Fuse's hooks with the agent harnesses this repository uses
          (--instructions: also add a Fuse section to AGENTS.md)
        """;

    internal const string Uninit = """
        fuse uninit
          remove what fuse init wrote, stop this repository's engine and delete its state.
        """;

    internal const string Mcp = """
        fuse mcp
          stdio MCP server (12 tools: fuse_check, fuse_inspect, fuse_refactor_preview, fuse_status, fuse_judge,
          fuse_plan, fuse_test, fuse_build, fuse_refactor_apply, fuse_session, fuse_gate, fuse_swarm) for MCP hosts.
        """;

    internal const string Lsp = """
        fuse lsp [--stdio]
          stdio LSP 3.17 language server for Zed and other editors, sharing the repository's warm Fuse.Engine daemon.
          Supports semantic tokens, inlay hints, Code Lens, hover, definition (including ILSpy metadata-as-source
          decompilation), declaration, typeDefinition, implementation, cross-stack references, document/workspace
          symbols, call hierarchy, diagnostics with [introduced] HEAD-delta tags, rename, and code actions.
        """;

    internal const string Engine = """
        fuse engine <root>
          run the engine for the repository at <root>. The client starts it; you do not run this yourself.
        """;

    internal const string Version = """
        fuse --version
          print the version.
        """;
}
