using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Identity;
using Fuse.Operations.Fix;
using Fuse.Operations.Session;
using Fuse.Operations.Test;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Repo.Tracking;
namespace Fuse.Operations.Check;

/// <summary>
///     <c>fuse gate</c>: single deterministic worker verification command. Runs <c>fuse check</c> (with optional
///     <c>--brief</c> repair packets); with <c>--autofix</c> and introduced errors present, applies one verified
///     auto-fix plan for the session's files and checks again, so the answer carries only the errors that remain.
///     When clean and <c>--test</c> is set, runs affected tests with fail-fast <c>--max-failures</c>. Exits 0 when
///     green, 1 when errors or test failures remain, 2 when refused. The check stage carries frontend type and
///     lint errors the engine finds; the test stage runs .NET tests only, and a repository holding frontend
///     projects says so in a note instead of reading as frontend-green.
/// </summary>
internal static partial class GateOperation
{
    internal const string Usage = "usage: fuse gate [--session <name>] [--brief] [--autofix] [--test] [--max-failures <n>] [--json]";

    /// <summary>How long a gate may run before its text answer names its phase times without <c>--brief</c>.</summary>
    internal const long SlowGateMs = 5000;

    internal sealed record GateArguments(string? Session, bool Brief, bool Autofix, bool RunTests, int MaxFailures, bool Json);

    public static ParseResult<GateArguments> Parse(IReadOnlyList<string> args) => Parse(args, null);

    /// <summary>
    ///     Parses <c>fuse gate</c>'s arguments. <paramref name="environmentSessionRaw"/> is the
    ///     <c>FUSE_SESSION</c> value in the caller's environment, passed in so the parse stays pure: when no
    ///     <c>--session</c> names the session and the environment value names none a session can be recorded
    ///     under, the parse is refused instead of quietly running unattributed, as <c>fuse test</c> refuses it.
    /// </summary>
    /// <param name="args">The words after <c>gate</c>.</param>
    /// <param name="environmentSessionRaw">The raw <c>FUSE_SESSION</c> environment value, or null when unset.</param>
    public static ParseResult<GateArguments> Parse(IReadOnlyList<string> args, string? environmentSessionRaw)
    {
        string? session = null;
        var brief = false;
        var autofix = false;
        var runTests = false;
        var maxFailures = TestOperation.DefaultMaxFailures;
        var json = false;

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token is "--help" or "-h")
                continue;
            if (token == "--brief")
            {
                brief = true;
                continue;
            }

            if (token == "--autofix")
            {
                autofix = true;
                continue;
            }

            if (token == "--test")
            {
                runTests = true;
                continue;
            }

            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--session" || token.StartsWith("--session=", StringComparison.Ordinal))
            {
                var value = token.StartsWith("--session=", StringComparison.Ordinal)
                    ? token["--session=".Length..]
                    : ++i < args.Count ? args[i] : null;
                if (string.IsNullOrWhiteSpace(value))
                    return new ParseResult<GateArguments>.Refused("fuse: --session takes the session's id");
                session = value;
                continue;
            }

            if (token == "--max-failures" || token.StartsWith("--max-failures=", StringComparison.Ordinal))
            {
                var text = token.StartsWith("--max-failures=", StringComparison.Ordinal)
                    ? token["--max-failures=".Length..]
                    : ++i < args.Count ? args[i] : null;
                if (text is null || !int.TryParse(text, CultureInfo.InvariantCulture, out maxFailures) || maxFailures < 1 || maxFailures > CheckArguments.MaxErrorsLimit)
                    return new ParseResult<GateArguments>.Refused($"fuse: --max-failures takes a count of 1 to {CheckArguments.MaxErrorsLimit}, not '{text ?? ""}'");
                continue;
            }

            return new ParseResult<GateArguments>.Refused($"fuse: '{token}' is not a fuse gate option\n{Usage}");
        }

        // With no --session, FUSE_SESSION in the environment names the session. A value this build cannot record
        // a session under is refused on the command line, where the caller can fix it; hooks keep failing open.
        if (session is null && environmentSessionRaw is { Length: > 0 })
        {
            if (SessionOperation.SessionFromValue(environmentSessionRaw) is null)
                return new ParseResult<GateArguments>.Refused("fuse: FUSE_SESSION names no session this build can record; unset FUSE_SESSION or set it to the session's name");
            session = environmentSessionRaw;
        }

        return new ParseResult<GateArguments>.Parsed(new GateArguments(session, brief, autofix, runTests, maxFailures, json));
    }

    public static async Task<OperationResult> RunAsync(
        RepoRoot root,
        string workingDirectory,
        IReadOnlyList<string> args,
        TextWriter? live,
        CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var parsed = Parse(args, Environment.GetEnvironmentVariable(SessionOperation.SessionVariable));
        if (parsed is ParseResult<GateArguments>.Refused refused)
            return new OperationResult(Outcome.Unanswered, refused.Message);
        var arguments = ((ParseResult<GateArguments>.Parsed)parsed).Value;

        var session = arguments.Session ?? SessionOperation.EnvironmentSession;
        var (checkResult, checkResponse, checkMs) = await RunGateCheckAsync(root, session, arguments.Brief, arguments.Json, cancellationToken).ConfigureAwait(false);

        var checkReport = (checkResponse as EngineResponse.CheckAnswered)?.Report;
        // The check answer already prints its own note; the gate keeps at most one note over its stages.
        var checkText = Advisories.WithoutNotes(checkResult.Text);

        if (checkResult.Outcome != Outcome.Clean && arguments.Autofix)
        {
            // One verified auto-fix plan for the session's files, then a fresh check: the answer carries only the
            // errors that remain, never the ones the apply already removed.
            var fixResult = await FixOperation.ApplyAutoFixAsync(root, session, cancellationToken).ConfigureAwait(false);
            var fixText = Advisories.WithoutNotes(fixResult.Text);
            var fixNotes = new List<string>(Advisories.NoteLines(fixResult.Text));
            if (fixResult.Outcome == Outcome.Unanswered)
                return GateAnswer(arguments, watch, fixResult, null, fixText, null, null, fixNotes, checkMs);

            var (recheckResult, recheckResponse, recheckMs) = await RunGateCheckAsync(root, session, arguments.Brief, arguments.Json, cancellationToken).ConfigureAwait(false);
            var recheckReport = (recheckResponse as EngineResponse.CheckAnswered)?.Report;
            var recheckText = Advisories.WithoutNotes(recheckResult.Text);
            fixNotes.AddRange(Advisories.NoteLines(recheckResult.Text));
            if (recheckResult.Outcome != Outcome.Clean || !arguments.RunTests)
                return GateAnswer(arguments, watch, recheckResult, recheckReport, recheckText, null, fixText, fixNotes, recheckMs);

            var retestResult = await TestOperation.RunAsync(new TestInvocation(root, workingDirectory, [], false, session, arguments.Json ? null : live, false, false, false, ErrorLimit.FromCount(arguments.MaxFailures)), cancellationToken).ConfigureAwait(false);
            fixNotes.AddRange(Advisories.NoteLines(retestResult.Text));
            return GateAnswer(arguments, watch, retestResult, recheckReport, recheckText, Advisories.WithoutNotes(retestResult.Text), fixText, fixNotes, recheckMs, await FrontendTestNoteAsync(root, cancellationToken).ConfigureAwait(false));
        }

        var notes = new List<string>(Advisories.NoteLines(checkResult.Text));
        if (checkResult.Outcome != Outcome.Clean)
            return GateAnswer(arguments, watch, checkResult, checkReport, checkText, null, null, notes, checkMs);
        if (!arguments.RunTests)
            return GateAnswer(arguments, watch, checkResult, checkReport, checkText, null, null, notes, checkMs);

        var testResult = await TestOperation.RunAsync(new TestInvocation(root, workingDirectory, [], false, session, arguments.Json ? null : live, false, false, false, ErrorLimit.FromCount(arguments.MaxFailures)), cancellationToken).ConfigureAwait(false);
        notes.AddRange(Advisories.NoteLines(testResult.Text));
        return GateAnswer(arguments, watch, testResult, checkReport, checkText, Advisories.WithoutNotes(testResult.Text), null, notes, checkMs, await FrontendTestNoteAsync(root, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>What a <c>--test</c> gate says when the repository holds frontend projects its .NET test stage cannot run.</summary>
    internal const string FrontendTestNoteText = "fuse: note: this repository holds frontend projects; fuse gate --test runs .NET tests only, so its frontend tests did not run";

    /// <summary>The frontend test note for <paramref name="root"/>, or null when the repository holds no frontend project.</summary>
    /// <param name="root">The repository the gate ran in.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>The note text, or null.</returns>
    private static async Task<string?> FrontendTestNoteAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        try
        {
            return await RepoProbe.HasFrontendProjectsAsync(root, cancellationToken).ConfigureAwait(false)
                ? FrontendTestNoteText
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>One gate check over every changed file, stamped for the command line.</summary>
    /// <param name="root">The repository the engine checks.</param>
    /// <param name="session">The session the check answers for, or null for every error.</param>
    /// <param name="brief">True to attach repair packets to the errors.</param>
    /// <param name="json">True when the gate answers as JSON, which asks the engine for every error.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The rendered check, the engine response it came from, and how long the check call took.</returns>
    private static async Task<(OperationResult Result, EngineResponse Response, long CheckMs)> RunGateCheckAsync(
        RepoRoot root,
        string? session,
        bool brief,
        bool json,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var (result, response) = await CheckOperation.RunAsync(
            root,
            new CheckInvocation(
                Files: null,
                Session: SessionId.TryParse(session, out var checkSession) ? checkSession : null,
                WaitForLoad: true,
                CompilationWideAnalyzers: true,
                Limit: json ? ErrorLimit.All : ErrorLimit.Default,
                Json: false,
                IncludeTreeStamp: true,
                IncludeNonCSharp: true,
                Brief: brief,
                InteractiveFast: false,
                OnBusy: BusyNotice.For()),
            TimeSpan.FromMinutes(10),
            cancellationToken).ConfigureAwait(false);
        return (result, response, timer.ElapsedMilliseconds);
    }

    /// <summary>
    ///     The gate answer over its stages with at most one note: the highest priority note any stage printed,
    ///     in the text and in the JSON answer. Exit codes stay as the stages answered them. When the auto-fix stage
    ///     ran, <paramref name="autoFixText"/> leads the text and the JSON answer; <paramref name="checkText"/> is then
    ///     the re-check after it, so only the errors that remain are printed.
    /// </summary>
    private static OperationResult GateAnswer(
        GateArguments arguments,
        Stopwatch watch,
        OperationResult result,
        CheckReport? checkReport,
        string checkText,
        string? testText,
        string? autoFixText,
        List<string> notes,
        long checkMs,
        string? frontendNote = null)
    {
        var note = Advisories.TopNote(notes);
        string[] advisories = note is null
            ? frontendNote is null ? [] : [frontendNote]
            : frontendNote is null ? [note] : [note, frontendNote];
        var failedCheck = testText is null && result.Outcome != Outcome.Clean;
        // The engine's queue, sync and analyzer times ride on the check report; bind is what measured check
        // time leaves for them, or the whole check time when the report carries no phase times.
        var queueMs = checkReport?.QueueMs ?? 0;
        var syncMs = checkReport?.SyncMs ?? 0;
        var analyzerMs = checkReport?.AnalyzerMs ?? 0;
        var bindMs = queueMs + syncMs + analyzerMs == 0
            ? checkMs
            : Math.Max(0, checkMs - queueMs - syncMs - analyzerMs);
        var elapsedMs = watch.ElapsedMilliseconds;
        if (arguments.Json)
        {
            var payload = new GateJsonReport(
                Passed: result.Outcome == Outcome.Clean,
                ExitCode: result.ExitCode,
                Stage: testText is null ? "check" : "test",
                ErrorCount: failedCheck ? (checkReport?.ErrorCount ?? 0) : 0,
                Errors: failedCheck ? (checkReport?.Errors ?? []) : [],
                CheckOutput: checkText,
                TestOutput: testText,
                ElapsedMs: elapsedMs)
            {
                Advisories = advisories,
                AutoFixOutput = autoFixText,
                QueueMs = queueMs,
                SyncMs = syncMs,
                BindMs = bindMs,
                AnalyzerMs = analyzerMs,
            };
            return new OperationResult(result.Outcome, JsonSerializer.Serialize(payload, GateJson.Default.GateJsonReport));
        }

        var text = testText is null ? checkText : checkText + "\n" + testText;
        if (autoFixText is not null)
            text = autoFixText + "\n" + text;
        if (arguments.Brief || elapsedMs >= SlowGateMs)
            text += $"\ngate phases: queue {queueMs} ms, sync {syncMs} ms, bind {bindMs} ms, analyzers {analyzerMs} ms, total {elapsedMs} ms";
        if (note is not null)
            text += "\n" + note;
        if (frontendNote is not null)
            text += "\n" + frontendNote;
        return result with { Text = text };
    }

    private sealed record GateJsonReport(
        bool Passed,
        int ExitCode,
        string Stage,
        int ErrorCount,
        ReportedError[] Errors,
        string CheckOutput,
        string? TestOutput,
        long ElapsedMs)
    {
        /// <summary>The notes the gate kept: at most one by priority, plus the frontend test note when it applies. A line without it reads as none.</summary>
        public string[] Advisories { get; init; } = [];

        /// <summary>The auto-fix stage output, present only when <c>--autofix</c> ran it.</summary>
        public string? AutoFixOutput { get; init; }

        /// <summary>How long the check waited for the engine, in milliseconds.</summary>
        public long QueueMs { get; init; }

        /// <summary>How long folding the changed files into the views took, in milliseconds.</summary>
        public long SyncMs { get; init; }

        /// <summary>How long the check call bound targets and candidates, in milliseconds.</summary>
        public long BindMs { get; init; }

        /// <summary>How long the analyzers ran for the check, in milliseconds.</summary>
        public long AnalyzerMs { get; init; }
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(GateJsonReport))]
    private sealed partial class GateJson : JsonSerializerContext;
}
