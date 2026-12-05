using System.Text;
using Fuse.Paths;
using Fuse.Refactor.Model;
namespace Fuse.Refactor.Planning;

/// <summary>
/// Renders planned file moves and before/after texts as a git-style unified diff. The planner returns it only
/// when the request sets <c>IncludeDiff</c>, keeping preview and apply pipe messages compact. The output parses
/// with the judge diff reader and applies with <c>git apply</c>, with <c>rename from</c> and <c>rename to</c>
/// headers for moves.
/// </summary>
internal static class PlanDiffBuilder
{
    /// <summary>Context lines around each change, matching the git default.</summary>
    private const int ContextLines = 3;

    /// <summary>
    /// Builds a git-style unified diff of the planned moves and file changes, in move order then by ascending
    /// repository-relative path. Files whose before and after texts match contribute no hunks; a pure rename
    /// contributes only its headers. Changes keyed by a move endpoint render inside that move's rename entry, so
    /// the planner keys a moved and edited file by its destination path.
    /// </summary>
    /// <param name="root">The repository root the relative paths resolve against.</param>
    /// <param name="moves">The planned file moves, in planner order.</param>
    /// <param name="fileChanges">Before and after texts by repository path; a null before adds the file and a null after deletes it.</param>
    public static string BuildUnifiedDiff(RepoRoot root, IReadOnlyList<PlannedFileMove> moves, IReadOnlyDictionary<RepoPath, (string? Before, string? After)> fileChanges)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(moves);
        ArgumentNullException.ThrowIfNull(fileChanges);
        var output = new StringBuilder();
        var consumed = new HashSet<RepoPath>();
        foreach (var move in moves)
        {
            string? before = null;
            string? after = null;
            var hasEntry = false;
            if (fileChanges.TryGetValue(move.Target, out var targetChange))
            {
                before = targetChange.Before;
                after = targetChange.After;
                hasEntry = true;
                consumed.Add(move.Target);
            }
            else if (fileChanges.TryGetValue(move.Source, out var sourceChange))
            {
                before = sourceChange.Before;
                after = sourceChange.After;
                hasEntry = true;
                consumed.Add(move.Source);
            }

            AppendRename(output, move.Source.Relative, move.Target.Relative, before, after, hasEntry);
        }

        foreach (var path in fileChanges.Keys.Where(p => !consumed.Contains(p)).OrderBy(p => p.Relative, StringComparer.Ordinal))
        {
            var (before, after) = fileChanges[path];
            AppendFileDiff(output, path.Relative, before, after);
        }

        return output.ToString();
    }

    /// <summary>Renders one rename entry: git headers, rename markers, and content hunks when the texts differ.</summary>
    private static void AppendRename(StringBuilder output, string oldRelative, string newRelative, string? before, string? after, bool hasEntry)
    {
        output.Append("diff --git ").Append(Quoted("a/" + oldRelative)).Append(' ').Append(Quoted("b/" + newRelative)).Append('\n');
        if (!hasEntry || string.Equals(before, after, StringComparison.Ordinal))
        {
            output.Append("similarity index 100%\n");
            output.Append("rename from ").Append(Quoted(oldRelative)).Append('\n');
            output.Append("rename to ").Append(Quoted(newRelative)).Append('\n');
            return;
        }

        output.Append("similarity index ").Append(Similarity(before ?? "", after ?? "")).Append("%\n");
        output.Append("rename from ").Append(Quoted(oldRelative)).Append('\n');
        output.Append("rename to ").Append(Quoted(newRelative)).Append('\n');
        AppendHunks(output, "a/" + oldRelative, "b/" + newRelative, before ?? "", after ?? "");
    }

    /// <summary>Renders one added, deleted, or modified file entry, or nothing when the texts match.</summary>
    private static void AppendFileDiff(StringBuilder output, string relative, string? before, string? after)
    {
        if (before is not null && string.Equals(before, after, StringComparison.Ordinal))
            return;
        if (before is null && after is null)
            return;
        output.Append("diff --git ").Append(Quoted("a/" + relative)).Append(' ').Append(Quoted("b/" + relative)).Append('\n');
        if (before is null)
        {
            output.Append("new file mode 100644\n");
            output.Append("--- /dev/null\n");
            output.Append("+++ ").Append(Quoted("b/" + relative)).Append('\n');
            AppendHunks(output, null, null, "", after ?? "");
            return;
        }

        if (after is null)
        {
            output.Append("deleted file mode 100644\n");
            output.Append("--- ").Append(Quoted("a/" + relative)).Append('\n');
            output.Append("+++ /dev/null\n");
            AppendHunks(output, null, null, before, "");
            return;
        }

        output.Append("--- ").Append(Quoted("a/" + relative)).Append('\n');
        output.Append("+++ ").Append(Quoted("b/" + relative)).Append('\n');
        AppendHunks(output, null, null, before, after);
    }

    /// <summary>Renders the hunks turning <paramref name="before"/> into <paramref name="after"/> with context lines.</summary>
    /// <param name="oldLabel">The <c>---</c> label when the caller has not written one, or null to skip labels.</param>
    /// <param name="newLabel">The <c>+++</c> label when the caller has not written one, or null to skip labels.</param>
    private static void AppendHunks(StringBuilder output, string? oldLabel, string? newLabel, string before, string after)
    {
        var oldLines = TextChangeBuilder.SplitRealLines(before, out var oldEndsWithNewline);
        var newLines = TextChangeBuilder.SplitRealLines(after, out var newEndsWithNewline);
        var operations = new List<TextChangeBuilder.LineOperation>(TextChangeBuilder.DiffLines(oldLines, newLines));
        if (operations.All(o => o.Kind == TextChangeBuilder.LineKind.Equal) && oldEndsWithNewline != newEndsWithNewline
            && oldLines.Length > 0 && newLines.Length > 0)
        {
            // Only the trailing newline differs: show the last line as changed so each side keeps its own marker.
            var rewritten = new List<TextChangeBuilder.LineOperation>(operations.Count + 1);
            for (var i = 0; i < operations.Count - 1; i++)
                rewritten.Add(operations[i]);
            rewritten.Add(new TextChangeBuilder.LineOperation(TextChangeBuilder.LineKind.Delete, oldLines.Length - 1, -1));
            rewritten.Add(new TextChangeBuilder.LineOperation(TextChangeBuilder.LineKind.Insert, -1, newLines.Length - 1));
            operations = rewritten;
        }

        var hunks = GroupHunks(operations);
        if (hunks.Count == 0)
            return;
        if (oldLabel is not null)
            output.Append("--- ").Append(Quoted(oldLabel)).Append('\n');
        if (newLabel is not null)
            output.Append("+++ ").Append(Quoted(newLabel)).Append('\n');
        foreach (var (first, last) in hunks)
            AppendHunk(output, operations, oldLines, newLines, oldEndsWithNewline, newEndsWithNewline, first, last);
    }

    /// <summary>Groups changed operations into hunks, merging changes with at most two context spans between them.</summary>
    /// <returns>Operation index ranges, each extended with context lines.</returns>
    private static List<(int First, int Last)> GroupHunks(List<TextChangeBuilder.LineOperation> operations)
    {
        var groups = new List<(int First, int Last)>();
        var i = 0;
        while (i < operations.Count)
        {
            if (operations[i].Kind == TextChangeBuilder.LineKind.Equal)
            {
                i++;
                continue;
            }

            var first = i;
            var last = i;
            i++;
            while (i < operations.Count)
            {
                if (operations[i].Kind != TextChangeBuilder.LineKind.Equal)
                {
                    last = i;
                    i++;
                    continue;
                }

                var gap = 0;
                while (i + gap < operations.Count && operations[i + gap].Kind == TextChangeBuilder.LineKind.Equal)
                    gap++;
                if (i + gap >= operations.Count || gap > 2 * ContextLines)
                    break;
                last = i + gap - 1;
                i += gap;
            }

            groups.Add((Math.Max(0, first - ContextLines), Math.Min(operations.Count - 1, last + ContextLines)));
        }

        return groups;
    }

    /// <summary>Renders one hunk header and body, with a newline marker when the file end lacks its newline.</summary>
    private static void AppendHunk(
        StringBuilder output,
        List<TextChangeBuilder.LineOperation> operations,
        string[] oldLines,
        string[] newLines,
        bool oldEndsWithNewline,
        bool newEndsWithNewline,
        int first,
        int last)
    {
        var oldCount = 0;
        var newCount = 0;
        var oldBefore = 0;
        var newBefore = 0;
        for (var i = 0; i < first; i++)
        {
            if (operations[i].Kind != TextChangeBuilder.LineKind.Insert)
                oldBefore++;
            if (operations[i].Kind != TextChangeBuilder.LineKind.Delete)
                newBefore++;
        }

        for (var i = first; i <= last; i++)
        {
            if (operations[i].Kind != TextChangeBuilder.LineKind.Insert)
                oldCount++;
            if (operations[i].Kind != TextChangeBuilder.LineKind.Delete)
                newCount++;
        }

        output.Append("@@ -").Append(oldCount == 0 ? oldBefore : oldBefore + 1).Append(',').Append(oldCount);
        output.Append(" +").Append(newCount == 0 ? newBefore : newBefore + 1).Append(',').Append(newCount).Append(" @@\n");
        for (var i = first; i <= last; i++)
        {
            var operation = operations[i];
            switch (operation.Kind)
            {
                case TextChangeBuilder.LineKind.Equal:
                    output.Append(' ').Append(oldLines[operation.OldIndex]).Append('\n');
                    break;
                case TextChangeBuilder.LineKind.Delete:
                    output.Append('-').Append(oldLines[operation.OldIndex]).Append('\n');
                    break;
                default:
                    output.Append('+').Append(newLines[operation.NewIndex]).Append('\n');
                    break;
            }

            var oldEndsHere = operation.Kind != TextChangeBuilder.LineKind.Insert && operation.OldIndex == oldLines.Length - 1;
            var newEndsHere = operation.Kind != TextChangeBuilder.LineKind.Delete && operation.NewIndex == newLines.Length - 1;
            if ((oldEndsHere && !oldEndsWithNewline) || (newEndsHere && !newEndsWithNewline))
                output.Append("\\ No newline at end of file\n");
        }
    }

    /// <summary>How similar the two texts are, as a whole percent of shared lines over all lines.</summary>
    private static int Similarity(string before, string after)
    {
        var oldLines = TextChangeBuilder.SplitRealLines(before, out _);
        var newLines = TextChangeBuilder.SplitRealLines(after, out _);
        if (oldLines.Length == 0 && newLines.Length == 0)
            return 100;
        var common = TextChangeBuilder.DiffLines(oldLines, newLines).Count(o => o.Kind == TextChangeBuilder.LineKind.Equal);
        return Math.Clamp((200 * common) / (oldLines.Length + newLines.Length), 0, 100);
    }

    /// <summary>The path as a diff label, C-quoted when it holds quotes, backslashes, or non-ASCII bytes.</summary>
    private static string Quoted(string path)
    {
        var needsQuotes = false;
        foreach (var c in path)
        {
            if (c == '"' || c == '\\' || c < 0x20 || c >= 0x7f)
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
            return path;
        var quoted = new StringBuilder(path.Length + 2);
        quoted.Append('"');
        foreach (var c in path)
        {
            if (c == '"')
                quoted.Append("\\\"");
            else if (c == '\\')
                quoted.Append("\\\\");
            else if (c is >= (char)0x20 and < (char)0x7f)
                quoted.Append(c);
            else
            {
                foreach (var b in Encoding.UTF8.GetBytes(c.ToString()))
                    quoted.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
            }
        }

        quoted.Append('"');
        return quoted.ToString();
    }
}
