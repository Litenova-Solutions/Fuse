using Fuse.Refactor.Model;
namespace Fuse.Refactor.Planning;

/// <summary>
/// Turns a before and after file text into the minimal sorted span edits a planned edit carries on the wire.
/// The edits are offsets into the decoded base text matching <c>BaseSha256</c>, so the pipe stays compact for
/// large batches instead of duplicating untouched file bodies.
/// </summary>
internal static class TextChangeBuilder
{
    /// <summary>Line middles longer than this become one span edit instead of a Myers diff, keeping memory bounded.</summary>
    private const int MaxLineDiffLines = 2000;

    /// <summary>One aligned line step: a line kept on both sides, removed from the old text, or added by the new text.</summary>
    /// <param name="Kind">Whether the line is kept, removed, or added.</param>
    /// <param name="OldIndex">Index into the old lines for kept and removed lines, or -1 for added lines.</param>
    /// <param name="NewIndex">Index into the new lines for kept and added lines, or -1 for removed lines.</param>
    internal readonly record struct LineOperation(LineKind Kind, int OldIndex, int NewIndex);

    /// <summary>Whether an aligned line is kept on both sides, removed from the old text, or added by the new text.</summary>
    internal enum LineKind
    {
        /// <summary>The line is the same on both sides.</summary>
        Equal,

        /// <summary>The line is only in the old text.</summary>
        Delete,

        /// <summary>The line is only in the new text.</summary>
        Insert,
    }

    /// <summary>
    /// Computes the minimal non-overlapping span edits that turn <paramref name="originalText"/> into
    /// <paramref name="updatedText"/>, ordered by ascending start offset. Applying the edits in reverse offset
    /// order to <paramref name="originalText"/> yields <paramref name="updatedText"/>. Identical texts yield no edits.
    /// </summary>
    /// <param name="originalText">The decoded base text the edit offsets refer to.</param>
    /// <param name="updatedText">The text the edits produce.</param>
    public static IReadOnlyList<RefactorSpanEdit> ComputeEdits(string originalText, string updatedText)
    {
        ArgumentNullException.ThrowIfNull(originalText);
        ArgumentNullException.ThrowIfNull(updatedText);
        var oldLines = SplitRealLines(originalText, out var oldEndsWithNewline);
        var newLines = SplitRealLines(updatedText, out var newEndsWithNewline);
        var oldStarts = LineStarts(originalText, oldLines.Length);
        var newStarts = LineStarts(updatedText, newLines.Length);
        var edits = new List<RefactorSpanEdit>();
        foreach (var (oldStart, oldCount, newStart, newCount) in ChangedRegions(oldLines, newLines))
        {
            var edit = ToSpanEdit(originalText, updatedText, oldStarts[oldStart], oldStarts[oldStart + oldCount], newStarts[newStart], newStarts[newStart + newCount]);
            if (edit is not null)
                edits.Add(edit);
        }

        if (edits.Count == 0 && !string.Equals(originalText, updatedText, StringComparison.Ordinal))
        {
            // The real lines match, so only the trailing newline differs.
            edits.Add(newEndsWithNewline
                ? new RefactorSpanEdit(originalText.Length, 0, "\n")
                : new RefactorSpanEdit(originalText.Length - 1, 1, ""));
        }

        return edits;
    }

    /// <summary>
    /// Aligns the old and new real lines with a Myers diff, returning one operation per line. Both consumers of the
    /// slice share it: <see cref="ComputeEdits"/> groups changed runs into span edits, and the plan diff builder
    /// groups them into hunks with context.
    /// </summary>
    /// <param name="oldLines">The old real lines, without line terminators and without the phantom after a trailing newline.</param>
    /// <param name="newLines">The new real lines, without line terminators and without the phantom after a trailing newline.</param>
    internal static IReadOnlyList<LineOperation> DiffLines(string[] oldLines, string[] newLines)
    {
        ArgumentNullException.ThrowIfNull(oldLines);
        ArgumentNullException.ThrowIfNull(newLines);
        var prefix = 0;
        while (prefix < oldLines.Length && prefix < newLines.Length && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
            prefix++;
        var suffix = 0;
        while (suffix < oldLines.Length - prefix && suffix < newLines.Length - prefix
               && string.Equals(oldLines[oldLines.Length - 1 - suffix], newLines[newLines.Length - 1 - suffix], StringComparison.Ordinal))
            suffix++;
        var operations = new List<LineOperation>(prefix + suffix + (oldLines.Length - prefix - suffix) + (newLines.Length - prefix - suffix));
        for (var i = 0; i < prefix; i++)
            operations.Add(new LineOperation(LineKind.Equal, i, i));
        operations.AddRange(DiffMiddle(oldLines, prefix, oldLines.Length - suffix, newLines, prefix, newLines.Length - suffix));
        for (var i = 0; i < suffix; i++)
            operations.Add(new LineOperation(LineKind.Equal, oldLines.Length - suffix + i, newLines.Length - suffix + i));
        return operations;
    }

    /// <summary>Diffs the middle that the common prefix and suffix leave behind, or one hunk when it is too large to diff.</summary>
    private static List<LineOperation> DiffMiddle(string[] oldLines, int oldStart, int oldEnd, string[] newLines, int newStart, int newEnd)
    {
        var operations = new List<LineOperation>();
        if (oldStart == oldEnd && newStart == newEnd)
            return operations;
        if (oldStart == oldEnd || newStart == newEnd || oldEnd - oldStart + (newEnd - newStart) > MaxLineDiffLines)
        {
            // One side is empty or the middle is too large for a Myers trace: one hunk stays correct.
            for (var i = oldStart; i < oldEnd; i++)
                operations.Add(new LineOperation(LineKind.Delete, i, -1));
            for (var i = newStart; i < newEnd; i++)
                operations.Add(new LineOperation(LineKind.Insert, -1, i));
            return operations;
        }

        return Myers(oldLines, oldStart, oldEnd, newLines, newStart, newEnd);
    }

    /// <summary>Runs the Myers greedy diff over the two line ranges and returns the edit script as line operations.</summary>
    private static List<LineOperation> Myers(string[] oldLines, int oldStart, int oldEnd, string[] newLines, int newStart, int newEnd)
    {
        var n = oldEnd - oldStart;
        var m = newEnd - newStart;
        var max = n + m;
        var offset = max;
        var width = 2 * max + 1;
        var v = new int[width];
        for (var i = 0; i < width; i++)
            v[i] = -1;
        v[offset + 1] = 0;
        var trace = new List<int[]>();
        var found = false;
        for (var d = 0; d <= max && !found; d++)
        {
            for (var k = -d; k <= d; k += 2)
            {
                int x;
                if (k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]))
                    x = v[offset + k + 1];
                else
                    x = v[offset + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && string.Equals(oldLines[oldStart + x], newLines[newStart + y], StringComparison.Ordinal))
                {
                    x++;
                    y++;
                }

                v[offset + k] = x;
                if (x >= n && y >= m)
                {
                    found = true;
                    break;
                }
            }

            trace.Add((int[])v.Clone());
        }

        var operations = new List<LineOperation>(n + m);
        var px = n;
        var py = m;
        for (var d = trace.Count - 1; d >= 1; d--)
        {
            var previous = trace[d - 1];
            var k = px - py;
            var previousK = (k == -d || (k != d && previous[offset + k - 1] < previous[offset + k + 1])) ? k + 1 : k - 1;
            var previousX = previous[offset + previousK];
            var previousY = previousX - previousK;
            while (px > previousX && py > previousY)
            {
                px--;
                py--;
                operations.Add(new LineOperation(LineKind.Equal, oldStart + px, newStart + py));
            }

            if (px == previousX)
            {
                py--;
                operations.Add(new LineOperation(LineKind.Insert, -1, newStart + py));
            }
            else
            {
                px--;
                operations.Add(new LineOperation(LineKind.Delete, oldStart + px, -1));
            }
        }

        while (px > 0 && py > 0)
        {
            px--;
            py--;
            operations.Add(new LineOperation(LineKind.Equal, oldStart + px, newStart + py));
        }

        while (px > 0)
        {
            px--;
            operations.Add(new LineOperation(LineKind.Delete, oldStart + px, -1));
        }

        while (py > 0)
        {
            py--;
            operations.Add(new LineOperation(LineKind.Insert, -1, newStart + py));
        }

        operations.Reverse();
        return operations;
    }

    /// <summary>Groups the aligned operations into changed line regions, each holding consecutive changed lines.</summary>
    private static List<(int OldStart, int OldCount, int NewStart, int NewCount)> ChangedRegions(string[] oldLines, string[] newLines)
    {
        var regions = new List<(int OldStart, int OldCount, int NewStart, int NewCount)>();
        var operations = DiffLines(oldLines, newLines);
        var oldPosition = 0;
        var newPosition = 0;
        var i = 0;
        while (i < operations.Count)
        {
            if (operations[i].Kind == LineKind.Equal)
            {
                oldPosition++;
                newPosition++;
                i++;
                continue;
            }

            var oldStart = oldPosition;
            var newStart = newPosition;
            var oldCount = 0;
            var newCount = 0;
            while (i < operations.Count && operations[i].Kind != LineKind.Equal)
            {
                if (operations[i].Kind != LineKind.Insert)
                {
                    oldCount++;
                    oldPosition++;
                }

                if (operations[i].Kind != LineKind.Delete)
                {
                    newCount++;
                    newPosition++;
                }

                i++;
            }

            regions.Add((oldStart, oldCount, newStart, newCount));
        }

        return regions;
    }

    /// <summary>Trims the common character prefix and suffix of one changed line region into a single span edit.</summary>
    /// <returns>The span edit, or null when the region is empty.</returns>
    private static RefactorSpanEdit? ToSpanEdit(string originalText, string updatedText, int oldStart, int oldEnd, int newStart, int newEnd)
    {
        var oldLength = oldEnd - oldStart;
        var newLength = newEnd - newStart;
        if (oldLength == 0 && newLength == 0)
            return null;
        var prefix = 0;
        while (prefix < oldLength && prefix < newLength && originalText[oldStart + prefix] == updatedText[newStart + prefix])
            prefix++;
        var suffix = 0;
        while (suffix < oldLength - prefix && suffix < newLength - prefix && originalText[oldEnd - 1 - suffix] == updatedText[newEnd - 1 - suffix])
            suffix++;
        // Never split a surrogate pair: a boundary inside one moves past the whole pair.
        if (prefix > 0 && prefix < oldLength && char.IsLowSurrogate(originalText[oldStart + prefix]) && char.IsHighSurrogate(originalText[oldStart + prefix - 1]))
            prefix--;
        if (suffix > 0 && oldLength - suffix > prefix && oldLength - suffix < oldLength
            && char.IsLowSurrogate(originalText[oldStart + oldLength - suffix]) && char.IsHighSurrogate(originalText[oldStart + oldLength - suffix - 1]))
            suffix++;
        return new RefactorSpanEdit(oldStart + prefix, oldLength - prefix - suffix, updatedText.Substring(newStart + prefix, newLength - prefix - suffix));
    }

    /// <summary>Splits text into its real lines, leaving out the phantom after a trailing newline.</summary>
    /// <param name="text">The text to split.</param>
    /// <param name="endsWithNewline">True when <paramref name="text"/> ends with a newline.</param>
    internal static string[] SplitRealLines(string text, out bool endsWithNewline)
    {
        if (text.Length == 0)
        {
            endsWithNewline = false;
            return [];
        }

        var segments = text.Split('\n');
        endsWithNewline = segments[^1].Length == 0;
        return endsWithNewline ? segments[..^1] : segments;
    }

    /// <summary>Char offsets where each real line starts, with the text length past the last line.</summary>
    private static int[] LineStarts(string text, int lineCount)
    {
        var starts = new int[lineCount + 1];
        var line = 0;
        for (var i = 0; i < text.Length && line < lineCount; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                starts[line] = i + 1;
            }
        }

        starts[lineCount] = text.Length;
        return starts;
    }
}
