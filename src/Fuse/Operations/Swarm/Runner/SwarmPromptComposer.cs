using System.Text;
using Fuse.Protocol.Swarm;
namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     Builds the markdown prompt one worker reads: the optional user brief, the slice and plan it works, its worktree
///     and session, the files it owns, the compressed patterns it was planned around, Fuse's compiler-distilled brief,
///     and, on a rework attempt, the exact diagnostics and conflict partners that blamed it.
/// </summary>
internal static class SwarmPromptComposer
{
    /// <summary>Composes the prompt for one claimed slice.</summary>
    /// <param name="briefText">The user's brief text, or null when no <c>--brief</c> file was named.</param>
    /// <param name="planId">The plan the slice belongs to.</param>
    /// <param name="claim">The claimed slice, with its worktree, session, owned files, patterns and Fuse brief.</param>
    /// <param name="attempt">The one-based attempt the worker runs; above 1 it is a rework attempt.</param>
    /// <param name="reworkErrors">The diagnostics that blamed the previous attempt.</param>
    /// <param name="conflictPartners">The slice ids sharing a touched file with the blamed attempt.</param>
    /// <returns>The prompt text.</returns>
    internal static string Compose(
        string? briefText,
        string planId,
        PlanReport.ClaimEntry claim,
        int attempt,
        IReadOnlyList<string> reworkErrors,
        IReadOnlyList<string> conflictPartners)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var text = new StringBuilder();
        text.Append($"# Slice {claim.SliceId} of plan {planId}\n\n");
        text.Append("You are one worker of a continuous swarm. Change only the files this slice owns, in the worktree named below, and leave the worktree ready for verification. Fuse verifies the slice as soon as you exit.\n\n");
        if (!string.IsNullOrWhiteSpace(briefText))
        {
            text.Append("## Brief\n\n");
            text.Append(briefText.TrimEnd()).Append("\n\n");
        }

        text.Append("## Worktree\n\n");
        text.Append($"- path: {claim.WorktreePath}\n");
        text.Append($"- session: {claim.SessionName}\n");
        text.Append($"- slice: {claim.SliceId}\n");
        text.Append($"- plan: {planId}\n");
        text.Append($"- attempt: {attempt}\n\n");
        AppendList(text, "## Owned files", claim.OwnedFiles, "This slice owns no file; keep every change inside the worktree.");
        AppendList(text, "## Patterns", claim.CompressedPatterns, null);
        if (claim.Brief is { } brief)
        {
            text.Append("## Fuse brief\n\n");
            text.Append(BriefRenderer.Render(brief, json: false).Text.TrimEnd()).Append("\n\n");
        }

        text.Append("## How to finish\n\n");
        text.Append("Find symbols through Fuse's index before a text search: `fuse find <query>` (add `--all` for non-C# specs, docs, SQL, and frontend), `fuse outline <paths>`, `fuse refs --symbol <name> --callers [--depth <n>]`, `fuse path <from> <to>`, and `fuse impact <paths>` answer without a compile.\n\n");
        text.Append("Make the slice compile with no introduced error and keep the owned files' tests passing.\n\n");
        text.Append("Verify your edits inside the worktree before you answer: prefer `fuse check <changed-files> --brief`, which checks them through the shared Fuse engine. When Fuse cannot bind the project, fall back to `dotnet build <project> -m:1 --disable-build-servers`.\n\n");
        text.Append("- Never run `git reset`, `git checkout -- .`, or discard completed work.\n");
        text.Append("- Never modify files outside the slice's owned files and folders.\n");
        text.Append("- Never write the runner's output or done file yourself; print your concise summary as your final assistant message.\n");
        if (attempt > 1)
        {
            text.Append($"\n## Rework Round {attempt}\n\n");
            text.Append("The previous attempt on this slice was rejected. Fix exactly these diagnostics and leave the rest as it was.\n\n");
            AppendList(text, "### Errors", reworkErrors, "No diagnostics were recorded; the previous attempt was rejected as a whole.");
            AppendList(text, "### Conflict partners", conflictPartners, null);
        }

        return text.ToString();
    }

    /// <summary>Appends one markdown list section, or nothing when the list is empty and no empty-text is given.</summary>
    /// <param name="text">The prompt being built.</param>
    /// <param name="heading">The section heading.</param>
    /// <param name="items">The list items.</param>
    /// <param name="emptyText">The line to print instead when the list is empty, or null to skip the section.</param>
    private static void AppendList(StringBuilder text, string heading, IReadOnlyList<string> items, string? emptyText)
    {
        if (items.Count == 0 && emptyText is null)
            return;
        text.Append(heading).Append("\n\n");
        if (items.Count == 0)
        {
            text.Append("- ").Append(emptyText).Append("\n\n");
            return;
        }

        foreach (var item in items)
            text.Append("- ").Append(item).Append('\n');
        text.Append('\n');
    }
}
