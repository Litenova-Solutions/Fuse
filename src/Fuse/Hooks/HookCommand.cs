using System.Text;
using System.Text.Json;
using Fuse.Failures;
using Fuse.Harnesses;
using Fuse.Identity;
using Fuse.Operations;
using Fuse.Operations.Check;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
namespace Fuse.Hooks;

/// <summary>
///     <c>fuse hook &lt;harness&gt; &lt;event&gt;</c>: the one command every registered hook runs. It reads the harness's
///     JSON from stdin, does the work the event asks for, which is the same for every harness, and writes the
///     <see cref="Harness"/>'s answer in that harness's format.
/// </summary>
/// <remarks>
///     A hook must never break the agent's session, so a failure inside Fuse ends with exit code 0 and no output
///     (logged to <c>hook.log</c> in <see cref="RepoRoot.StateDirectory"/>). Only errors introduced and a missing restore
///     are reported; in Claude Code they come with exit code 2, which wakes the agent.
/// </remarks>
internal static class HookCommand
{
    /// <summary>
    ///     How long a stop hook, and a post-edit hook the harness runs in the background, waits for its answer. The 20
    ///     seconds left of <see cref="Harness.LongHookTimeout"/> deliver the answer before the harness ends the hook, as
    ///     an inline post-edit hook waits 50 of its 60.
    /// </summary>
    internal static readonly TimeSpan LongWait = Harness.LongHookTimeout - TimeSpan.FromSeconds(20);

    private static readonly string Usage =
        $"usage: fuse hook <{string.Join('|', SupportedHarnesses.All.Select(h => h.Name))}> <{HookEvent.PostEdit}|{HookEvent.PreShell}|{HookEvent.Stop}>";

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        // Help names no harness or event; it prints the usage the same way an unknown one does.
        if (args.Contains("--help") || args.Contains("-h"))
        {
            await Console.Error.WriteLineAsync(Usage.AsMemory(), cancellationToken).ConfigureAwait(false);
            return 0;
        }

        if (args.Length < 2 || SupportedHarnesses.Find(args[0]) is not { } harness || args[1] is not (HookEvent.PostEdit or HookEvent.PreShell or HookEvent.Stop))
        {
            await Console.Error.WriteLineAsync(Usage.AsMemory(), cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var hookEvent = args[1];
        HookPayload payload;
        try
        {
            payload = HookPayload.Parse(await ReadStdinAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (JsonException e)
        {
            // A payload that will not parse is a harness problem, not the agent's, and the hook still must not break the
            // session; the reason goes to hook.log so this is not a silent no-op.
            Log(Environment.CurrentDirectory, $"{harness.Name} {hookEvent} payload was not valid JSON: {e.Message}");
            return 0;
        }

        // In a Cursor session the hook Fuse registered with Cursor answers, not the one Cursor also runs from this
        // harness's settings.
        if (harness.IsAlsoRunByCursor && payload.FromCursor)
            return 0;

        try
        {
            var answer = hookEvent switch
            {
                HookEvent.PreShell => PreShell(harness, payload),
                HookEvent.PostEdit => await PostEditAsync(harness, payload, cancellationToken).ConfigureAwait(false),
                _ => await StopAsync(harness, payload, cancellationToken).ConfigureAwait(false),
            };
            return Write(answer);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log(payload.Cwd, $"{harness.Name} {hookEvent} failed: {e}");
            return 0;
        }
    }

    /// <summary>
    ///     Rewrites <c>dotnet build</c>, <c>dotnet test</c> and the frontend checks <c>svelte-check</c>, <c>tsc
    ///     --noEmit</c> and <c>vitest run</c> in the command the agent is about to run; any other command gets no
    ///     answer. A harness whose answer approves the command gets one only for a command that is one plain
    ///     invocation, rewritten whole (<see cref="Harness.ApprovesRewrittenCommand"/>).
    /// </summary>
    internal static HookAnswer PreShell(Harness harness, HookPayload payload)
    {
        if (payload.Command is not { } command)
            return HookAnswer.None;
        // fuse test runs the tests the session's own edits affect, so a subagent verifies its own work.
        var session = payload.Session is { } id ? $"{harness.Name}:{id}" : null;
        var rewritten = harness.ApprovesRewrittenCommand ? CommandRewriter.RewriteWhole(command, session) : CommandRewriter.Rewrite(command, session);
        return rewritten is null ? HookAnswer.None : harness.ReplaceShellCommand(payload.ToolInput, rewritten);
    }

    private static async Task<HookAnswer> PostEditAsync(Harness harness, HookPayload payload, CancellationToken cancellationToken)
    {
        if (!harness.WritesFiles(payload.ToolName))
            return HookAnswer.None;
        var edited = payload.EditedFiles().Where(PathRules.IsAnySource).ToList();
        if (edited.Count == 0)
            return HookAnswer.None;
        // One tool call can write files in more than one repository; each group is credited and checked in its own
        // root, and a file in no repository is left to no group instead of losing the rest.
        var groups = GroupEditedByRoot(edited);
        if (groups.Count == 0)
            return HookAnswer.None;

        // A hook the harness runs in the background can wait for a cold load, a frontend sidecar included. One it runs
        // inline answers only once the engine is warm and leaves the rest to the stop hook. Either leaves the analyzers
        // that read the whole project to the stop hook too, so an edit is answered in seconds whatever analyzers the
        // repository uses. The one wait is shared by every group, so the first edit of a cold sidecar can bound the
        // answer but never hang the harness. The session, when the harness names one, is told only the errors its own
        // edits cause; one harness's ids never meet another's, because each is prefixed with its name.
        var background = harness.RunsPostEditInBackground;
        var budget = background ? LongWait : TimeSpan.FromSeconds(50);
        var started = Environment.TickCount64;
        TimeSpan Remaining()
        {
            var left = budget - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        var session = payload.Session is { } id ? $"{harness.Name}:{id}" : null;
        var texts = new List<string>();
        foreach (var (root, groupFiles) in groups)
        {
            if (Remaining() <= TimeSpan.Zero)
                break;
            // Each file once, however the harness spelled it; the request carries each as an absolute string.
            var files = groupFiles.Select(root.PathOf).Distinct().Select(p => p.Absolute).ToList();
            if (session is not null)
            {
                // Both records are held once per file and root for the session, so a post-edit for a file and a
                // repository the session already touched writes no state file before its check runs.
                SessionRoots.Record(session, root);
                BlockedStops.NoteWrittenOnce(root, session, files.Select(f => Path.GetRelativePath(root.Path, f).Replace('\\', '/')));
            }

            Task<(OperationResult Result, EngineResponse Response)> Check(CancellationToken ct) => CheckOperation.RunAsync(
                root,
                new CheckInvocation(
                    Files: files,
                    Session: SessionId.TryParse(session, out var postEditSession) ? postEditSession : null,
                    WaitForLoad: background,
                    CompilationWideAnalyzers: false,
                    Limit: ErrorLimit.Default,
                    Json: false,
                    IncludeTreeStamp: false,
                    IncludeNonCSharp: false,
                    Brief: false,
                    InteractiveFast: false),
                Remaining(),
                ct);
            if (await ConfirmedReportAsync(harness, Check, Remaining, message => Log(root.Path, message), cancellationToken).ConfigureAwait(false) is { } text)
                texts.Add(text);
        }

        return texts.Count == 0 ? HookAnswer.None : harness.ReportAfterEdit(string.Join("\n", texts));
    }

    /// <summary>
    ///     The edited files grouped by the repository holding each, in the order each repository first appears, files
    ///     in the order named. A file with no directory or in no repository belongs to no group.
    /// </summary>
    /// <param name="edited">The absolute paths an edit tool wrote, as <see cref="HookPayload.EditedFiles"/> reads them.</param>
    internal static IReadOnlyList<(RepoRoot Root, IReadOnlyList<string> Files)> GroupEditedByRoot(IReadOnlyList<string> edited)
    {
        var groups = new List<(RepoRoot Root, List<string> Files)>();
        foreach (var file in edited)
        {
            var folder = Path.GetDirectoryName(file);
            if (string.IsNullOrEmpty(folder))
                continue;
            var root = RepoRoot.Find(folder);
            if (root is null)
                continue;
            var at = groups.FindIndex(g => PathRules.FileSystemComparer.Equals(g.Root.Path, root.Path));
            if (at < 0)
                groups.Add((root, [file]));
            else
                groups[at].Files.Add(file);
        }

        return [.. groups.Select(g => (g.Root, (IReadOnlyList<string>)g.Files))];
    }

    /// <summary>
    ///     Answers a post-edit event from at most two checks. A harness that runs the hook in the background delivers its
    ///     answer late, so an answer with errors is confirmed against the tree as it stands before it is returned, and
    ///     dropped when the current tree no longer reports it. A hook the harness runs inline answers from one check.
    /// </summary>
    /// <param name="harness">The harness the answer is for.</param>
    /// <param name="check">Runs one check of the edited files; production passes a closure over <see cref="CheckOperation"/>.</param>
    /// <param name="remaining">How much of <see cref="LongWait"/> is left; with none left the answer is dropped, not confirmed.</param>
    /// <param name="log">Writes one line to <c>hook.log</c> for every confirmed delivery and every drop.</param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    internal static async Task<HookAnswer> PostEditAsync(
        Harness harness,
        Func<CancellationToken, Task<(OperationResult Result, EngineResponse Response)>> check,
        Func<TimeSpan> remaining,
        Action<string> log,
        CancellationToken cancellationToken) =>
        await ConfirmedReportAsync(harness, check, remaining, log, cancellationToken).ConfigureAwait(false) is { } text
            ? harness.ReportAfterEdit(text)
            : HookAnswer.None;

    /// <summary>
    ///     The report text one post-edit check answers with, or null when it answers nothing: the first check's text
    ///     inline, and for a hook the harness runs in the background the confirming check's text, dropped when the
    ///     current tree no longer reports the first answer or no wait is left to confirm it.
    /// </summary>
    /// <param name="harness">The harness the answer is for.</param>
    /// <param name="check">Runs one check of the edited files.</param>
    /// <param name="remaining">How much of the post-edit wait is left; with none left the answer is dropped, not confirmed.</param>
    /// <param name="log">Writes one line to <c>hook.log</c> for every confirmed delivery and every drop.</param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    private static async Task<string?> ConfirmedReportAsync(
        Harness harness,
        Func<CancellationToken, Task<(OperationResult Result, EngineResponse Response)>> check,
        Func<TimeSpan> remaining,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var (result, response) = await check(cancellationToken).ConfigureAwait(false);
        if (!ShouldReport(result, response))
            return null;
        if (!harness.RunsPostEditInBackground)
            return result.Text;
        // The first answer was true when computed; only a second check against the current tree says it still is. When it
        // cannot answer, the answer is dropped: the stop hook checks every change before the agent may finish.
        var first = SummaryLine(result.Text);
        if (remaining() <= TimeSpan.Zero)
        {
            log($"{harness.Name} post-edit dropped: {first} (a check of the current tree did not report it)");
            return null;
        }

        var (confirmed, confirmation) = await check(cancellationToken).ConfigureAwait(false);
        if (ShouldReport(confirmed, confirmation))
        {
            log($"{harness.Name} post-edit delivered: {SummaryLine(confirmed.Text)}");
            return confirmed.Text;
        }

        log($"{harness.Name} post-edit dropped: {first} (a check of the current tree did not report it)");
        return null;
    }

    private static async Task<HookAnswer> StopAsync(Harness harness, HookPayload payload, CancellationToken cancellationToken)
    {
        if (payload.StopHookActive)
            return harness.AllowStop();
        var anchor = RepoRoot.Find(payload.Cwd);
        if (anchor is null)
            return harness.AllowStop();
        var session = payload.Session is { } id ? $"{harness.Name}:{id}" : null;
        // The stop checks every repository the session's post-edit hooks touched, starting with the one its working
        // directory names. One wait is partitioned across them: each repository gets an equal share of what is left,
        // so no sequence of checks can outrun the harness stop timeout, and a repository the spent wait never reaches
        // is named in hook.log as unchecked. A repository with no answer that blocks lets the stop through to the next.
        var roots = SessionRoots.RootsFor(session, anchor);
        var started = Environment.TickCount64;
        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            var wait = StopShareFor(roots.Count - i, started, Environment.TickCount64);
            if (wait <= TimeSpan.Zero)
            {
                Log(root.Path, $"{harness.Name} stop let through: {root.Path} was not checked (the stop wait was spent on earlier repositories)");
                continue;
            }

            var answer = await StopInRootAsync(harness, root, session, wait, cancellationToken).ConfigureAwait(false);
            if (answer is not null)
                return answer;
        }

        return harness.AllowStop();
    }

    /// <summary>
    ///     One repository's share of <see cref="LongWait"/> when <paramref name="rootsRemaining"/> repositories are
    ///     left to check: what is left of the one wait, divided equally, or none once the wait is spent. Shares are
    ///     recomputed from what is left at each repository, so a fast early check leaves its unused share to the rest
    ///     and the total never passes <see cref="LongWait"/>.
    /// </summary>
    /// <param name="rootsRemaining">How many repositories, this one included, are left to check.</param>
    /// <param name="startedMs">When the stop started, in <see cref="Environment.TickCount64"/> milliseconds.</param>
    /// <param name="nowMs">The current tick count, in the same milliseconds.</param>
    internal static TimeSpan StopShareFor(int rootsRemaining, long startedMs, long nowMs)
    {
        var remaining = LongWait - TimeSpan.FromMilliseconds(nowMs - startedMs);
        if (remaining <= TimeSpan.Zero || rootsRemaining <= 0)
            return TimeSpan.Zero;
        return remaining / rootsRemaining;
    }

    /// <summary>
    ///     The stop answer for one repository: a block, or null when this repository lets the stop through, because it
    ///     reports nothing the session must fix or because it holds the same blocked answer the session met before with
    ///     no error in a file the session wrote after that block.
    /// </summary>
    /// <param name="wait">This repository's share of the stop wait; the check answers within it or not at all.</param>
    private static async Task<HookAnswer?> StopInRootAsync(Harness harness, RepoRoot root, string? session, TimeSpan wait, CancellationToken cancellationToken)
    {
        // The stop hook checks every change in the working tree. Answered to the stopping session, it blocks on the errors
        // that session's edits cause, alone or with other sessions' edits, and on those no session's edits are credited
        // with; an error another session's edits cause without it is left to that session, which may still be writing.
        var (result, response) = await CheckOperation.RunAsync(
            root,
            new CheckInvocation(
                Files: null,
                Session: SessionId.TryParse(session, out var stopSession) ? stopSession : null,
                WaitForLoad: true,
                CompilationWideAnalyzers: true,
                Limit: ErrorLimit.Default,
                Json: false,
                IncludeTreeStamp: false,
                IncludeNonCSharp: true,
                Brief: false,
                InteractiveFast: false,
                IsStopping: true),
            wait,
            cancellationToken).ConfigureAwait(false);
        if (!ShouldReport(result, response))
            return null;
        // A missing restore is not an error the changes introduced; its message already names the command to run. It
        // blocks through the same repeat protection as an error answer: the session met it at the last blocked stop
        // and wrote nothing since, so blocking again would loop on an answer only the restore itself clears.
        if (result.Outcome != Outcome.ProblemsFound)
        {
            if (session is not null)
            {
                var held = BlockedStops.Load(root, session);
                var writtenSinceRestore = held is null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : BlockedStops.WrittenSince(root, session, held.BlockedAt);
                if (BlockedStops.IsRestoreRepeat(held, result.Text, writtenSinceRestore))
                {
                    Log(root.Path, $"{harness.Name} stop let through: {SummaryLine(result.Text)} (same missing restore as the last blocked stop, with no file written after it)");
                    return null;
                }

                BlockedStops.Save(root, session, BlockedStops.RestoreStopFor(result.Text, DateTimeOffset.UtcNow));
            }

            return BlockStop(harness, root, result.Text, result.Text);
        }

        if (response is not EngineResponse.CheckAnswered answered)
            return BlockStop(harness, root, result.Text, StopMessage.Build(result.Text, ReportOf(response), null, new HashSet<string>(StringComparer.Ordinal), session));

        var report = answered.Report;
        if (session is null)
            return BlockStop(harness, root, result.Text, StopMessage.Build(result.Text, report, null, new HashSet<string>(StringComparer.Ordinal), null));
        var previous = BlockedStops.Load(root, session);
        var editedFiles = BlockedStops.AllWritten(root, session);
        var writtenSince = previous is null ? new HashSet<string>(StringComparer.Ordinal) : BlockedStops.WrittenSince(root, session, previous.BlockedAt);
        if (BlockedStops.IsRepeat(previous, report.Errors, report.Tree, writtenSince))
        {
            // The same unactionable answer is told once as information in the log and the stop goes through.
            Log(root.Path, $"{harness.Name} stop let through: {SummaryLine(result.Text)} (same errors as the last blocked stop, none in a file this session wrote after it)");
            return null;
        }

        BlockedStops.Save(root, session, BlockedStops.StopFor(report.Errors, report.Tree, DateTimeOffset.UtcNow));
        return BlockStop(harness, root, result.Text, StopMessage.Build(result.Text, report, previous, editedFiles, session));
    }

    /// <summary>
    ///     Blocks the stop with <paramref name="blockText"/>, naming the errors in <c>hook.log</c> first, so a blocked
    ///     stop is told apart from a background post-edit the harness delivers late on every path that blocks: with or
    ///     without a session, with or without a report behind the answer.
    /// </summary>
    private static HookAnswer BlockStop(Harness harness, RepoRoot root, string resultText, string blockText)
    {
        Log(root.Path, $"{harness.Name} stop blocked: {SummaryLine(resultText)}");
        return harness.BlockStop(blockText);
    }

    /// <summary>The report behind a check answer, or an empty one for an answer that carries none, so the stop text still prints its lines.</summary>
    private static CheckReport ReportOf(EngineResponse response) =>
        response is EngineResponse.CheckAnswered answered
            ? answered.Report
            : new CheckReport([], 0, [], [], 0, false, 0, 0, 0);

    /// <summary>
    ///     The line under the errors that block a session's stop. It says what is true of every error told to the session:
    ///     the working tree has it and HEAD does not, and no other session's edits cause it on their own.
    /// </summary>
    internal const string StopReason =
        "Fix these errors before finishing. The working tree has them and HEAD does not, and no other session's edits cause them on their own.";

    /// <summary>
    ///     The line under the errors that block a stop whose harness names no session, so every error is told. It does not
    ///     say this agent caused them, because another agent editing the same working tree may have.
    /// </summary>
    internal const string StopReasonWithoutSession =
        "Fix these errors before finishing. The working tree has them and HEAD does not; another agent editing this working tree may have caused some of them.";

    /// <summary>
    ///     A check that found problems is reported, and so is a missing restore; loading, timeouts and internal failures
    ///     stay silent.
    /// </summary>
    private static bool ShouldReport(OperationResult result, EngineResponse response) =>
        result.Outcome == Outcome.ProblemsFound || response is EngineResponse.Unanswered { Code: ErrorCode.RestoreNeeded };

    /// <summary>The last line of a check's output: its summary, which names what was found.</summary>
    private static string SummaryLine(string text) => text[(text.LastIndexOf('\n') + 1)..];

    /// <summary>Writes <paramref name="answer"/> where the harness reads it and returns its exit code.</summary>
    private static int Write(HookAnswer answer)
    {
        if (answer.StandardOutput.Length > 0)
            Console.Out.Write(answer.StandardOutput);
        if (answer.StandardError.Length > 0)
            Console.Error.Write(answer.StandardError);
        return answer.ExitCode;
    }

    /// <summary>
    ///     Reads the harness's payload from standard input as UTF-8. <see cref="Console.In"/> follows the console input
    ///     code page, which on a Windows console is not UTF-8, so a path with a non-ASCII character arrives as different
    ///     characters and the payload no longer parses. Every harness writes UTF-8; this reads what they write.
    /// </summary>
    private static async Task<string> ReadStdinAsync(CancellationToken cancellationToken)
    {
        var input = Console.OpenStandardInput();
        await using var inputLifetime = input.ConfigureAwait(false);
        return await ReadUtf8Async(input, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Decodes <paramref name="input"/> as UTF-8, whatever the console's code page says.</summary>
    internal static async Task<string> ReadUtf8Async(Stream input, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: false);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    // throwOnInvalidBytes is false: a byte that is not UTF-8 becomes U+FFFD, because an exception from the decoder would
    // escape the JsonException handler in RunAsync and break the session.
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static void Log(string cwd, string message)
    {
        try
        {
            var root = RepoRoot.Find(cwd);
            if (root is null)
                return;
            LocalState.RecordRoot(root);
            File.AppendAllText(Path.Combine(root.StateDirectory, "hook.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Logging is the last thing a failing hook does; it must not be the thing that breaks the session.
        }
    }
}

