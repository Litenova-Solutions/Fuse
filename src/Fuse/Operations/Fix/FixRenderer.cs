using System.Text;
using System.Text.Json;
using Fuse.Protocol.Check;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Fix;

/// <summary>
///     Renders a <see cref="RefactorPlanReport"/> as the text <c>fuse fix</c> prints, as the plan's JSON object, or
///     as the unified diff it planned. The text answer is a compact summary: the planned moves, edits and deletes, the
///     conflicts and introduced errors that block applying, and the non-C# files that mention a changed name.
/// </summary>
internal static class FixRenderer
{
    /// <summary>How many moves, edits, deletes, and mentions the text answer lists before it counts the rest.</summary>
    internal const int MaxListed = 10;

    /// <summary>
    ///     Renders <paramref name="plan"/>. With <paramref name="includeDiff"/> and no apply, the answer is the unified
    ///     diff alone, so it pipes into <c>git apply</c>; an applied plan is summarized and carries the diff after it.
    /// </summary>
    /// <param name="plan">The engine's verified auto-fix plan.</param>
    /// <param name="includeDiff">True when the caller asked for the unified diff.</param>
    /// <param name="applied">True when the plan was written to the working tree.</param>
    /// <returns>The text to print.</returns>
    internal static string Render(RefactorPlanReport plan, bool includeDiff, bool applied)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (includeDiff && !applied && plan.UnifiedDiff is { Length: > 0 } diff)
            return diff;

        var text = new StringBuilder(Header(plan, applied));
        AppendMoves(text, plan.Moves);
        AppendEdits(text, plan.Edits);
        AppendDeletes(text, plan.Deletes);
        AppendConflicts(text, plan.Conflicts);
        AppendErrors(text, plan.IntroducedErrors);
        AppendMentions(text, plan.OtherFileMentions);
        text.Append(plan.IsClean ? "\n  plan: clean" : "\n  plan: not clean");
        if (includeDiff)
            text.Append(plan.UnifiedDiff is { Length: > 0 } planned ? $"\n\n{planned}" : "\n  diff: none");
        return text.ToString();
    }

    /// <summary>The plan as its JSON object, for <c>--json</c>.</summary>
    /// <param name="plan">The engine's verified auto-fix plan.</param>
    /// <returns>One JSON object.</returns>
    internal static string RenderJson(RefactorPlanReport plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return JsonSerializer.Serialize(plan, ProtocolJson.Default.RefactorPlanReport);
    }

    /// <summary>The header line: the engine's summary, or the counts when it summarized nothing.</summary>
    /// <param name="plan">The engine's verified auto-fix plan.</param>
    /// <param name="applied">True when the plan was written to the working tree.</param>
    /// <returns>The first line of the text answer.</returns>
    private static string Header(RefactorPlanReport plan, bool applied)
    {
        var state = applied ? "applied" : "preview";
        if (!string.IsNullOrWhiteSpace(plan.Summary))
            return $"fuse fix ({state}): {plan.Summary}";
        return $"fuse fix ({state}): {plan.Moves.Length} move(s), {plan.Edits.Length} edit(s), {plan.Deletes.Length} delete(s), {plan.Conflicts.Length} conflict(s), {plan.IntroducedErrors.Length} error(s)";
    }

    /// <summary>Appends one line per planned move, up to <see cref="MaxListed"/>, then a count of the rest.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="moves">The planned moves.</param>
    private static void AppendMoves(StringBuilder text, PlannedMove[] moves)
    {
        for (var i = 0; i < moves.Length && i < MaxListed; i++)
            text.Append($"\n  move: {moves[i].SourcePath} -> {moves[i].TargetPath}");
        AppendRest(text, moves.Length, "move");
    }

    /// <summary>Appends one line per edited file with its edit count, up to <see cref="MaxListed"/>, then a count of the rest.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="edits">The planned edits.</param>
    private static void AppendEdits(StringBuilder text, PlannedEdit[] edits)
    {
        for (var i = 0; i < edits.Length && i < MaxListed; i++)
            text.Append($"\n  edit: {edits[i].Path} ({edits[i].Edits.Length} edit(s))");
        AppendRest(text, edits.Length, "edit");
    }

    /// <summary>Appends one line per deleted file, up to <see cref="MaxListed"/>, then a count of the rest.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="deletes">The planned deletes.</param>
    private static void AppendDeletes(StringBuilder text, string[] deletes)
    {
        for (var i = 0; i < deletes.Length && i < MaxListed; i++)
            text.Append($"\n  delete: {deletes[i]}");
        AppendRest(text, deletes.Length, "delete");
    }

    /// <summary>Appends every conflict, since each one blocks applying.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="conflicts">The conflicts the plan holds.</param>
    private static void AppendConflicts(StringBuilder text, ReportedRefactorConflict[] conflicts)
    {
        foreach (var conflict in conflicts)
            text.Append($"\n  conflict: {conflict.Kind} {conflict.Path}: {conflict.Message}");
    }

    /// <summary>Appends every introduced error with its canonical line and the declaration change that caused it.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="errors">The errors the transformed solution introduced.</param>
    private static void AppendErrors(StringBuilder text, ReportedError[] errors)
    {
        foreach (var reported in errors)
        {
            text.Append($"\n  error: {reported.Error}");
            if (reported.Cause is { } cause)
                text.Append($"\n    {(cause.Kind == CauseKind.Removed ? "removed" : "changed")}: {cause.Declaration}");
        }
    }

    /// <summary>Appends the non-C# files that mention a changed name, which are advisory and never edited.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="mentions">The repository-relative paths that mention an old name.</param>
    private static void AppendMentions(StringBuilder text, string[] mentions)
    {
        for (var i = 0; i < mentions.Length && i < MaxListed; i++)
            text.Append($"\n  mention: {mentions[i]}");
        AppendRest(text, mentions.Length, "mention");
        if (mentions.Length > 0)
            text.Append("\n  mentions name changed names in non-C# files; they are advisory and not edited");
    }

    /// <summary>Appends how many entries a capped list left out, when it left any.</summary>
    /// <param name="text">The text built so far.</param>
    /// <param name="total">How many entries the list holds.</param>
    /// <param name="kind">What the entries are, such as <c>move</c>.</param>
    private static void AppendRest(StringBuilder text, int total, string kind)
    {
        if (total > MaxListed)
            text.Append($"\n  ... {total - MaxListed} more {kind}(s)");
    }
}
