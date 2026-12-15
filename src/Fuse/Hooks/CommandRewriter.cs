using System.Text;
using System.Text.RegularExpressions;
namespace Fuse.Hooks;

/// <summary>
///     Rewrites <c>dotnet build</c> and <c>dotnet test</c>, and the frontend checks <c>svelte-check</c>, <c>tsc
///     --noEmit</c> and <c>vitest run</c>, in a shell command to the <c>fuse</c> command that answers the same question,
///     reading the command as a shell reads it: only an invocation at a command-segment start, outside every quote and
///     comment, is rewritten (<see cref="Rewrite"/>), and only a command that is one plain invocation is rewritten whole
///     (<see cref="RewriteWhole"/>). A <c>fuse test</c> rewrite also gets <c>--session</c> and the session whose command
///     it is, when that id holds only plain characters, so its affected tests are that session's. Each <c>fuse build</c>,
///     <c>fuse test</c> and frontend test rewrite carries <c>--from-rewrite</c>, which the command reads and never
///     forwards, so it can say it ran through Fuse; a frontend check rewrite carries none, because <c>fuse check</c>
///     takes no such flag. A frontend invocation is rewritten only when every argument after the ones consumed
///     (<c>--noEmit</c> for <c>tsc</c>, <c>run</c> for <c>vitest</c>) is a plain path or pattern with no option flag,
///     because <c>fuse check</c> and <c>fuse test</c> refuse options they do not know; any other form runs as written.
/// </summary>
internal static partial class CommandRewriter
{
    /// <summary>
    ///     Returns the rewritten command, or null when it holds no recognized invocation at the start of a command
    ///     segment. A segment starts at the beginning and after <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c>, <c>&amp;</c>
    ///     or a newline, outside quotes and comments, optionally after plain variable assignments such as
    ///     <c>CI=true</c>, which are kept as written. Text inside single or double quotes, after a <c>#</c> comment
    ///     marker, or after a backslash escape is never a segment start, so a command that merely mentions
    ///     <c>dotnet test</c> in an argument is left alone.
    /// </summary>
    /// <param name="command">The shell command the agent is about to run.</param>
    /// <param name="session">The session whose command it is, prefixed with the harness's name, or null.</param>
    public static string? Rewrite(string command, string? session = null)
    {
        var sessionArgument = session is not null && PlainSession().IsMatch(session) ? $" --session {session}" : "";
        var result = new StringBuilder(command.Length + 32);
        var changed = false;
        var inSingle = false;
        var inDouble = false;
        var inComment = false;
        var segmentStart = true;
        var wordStart = true;
        var i = 0;
        while (i < command.Length)
        {
            var c = command[i];
            if (inComment)
            {
                result.Append(c);
                i++;
                if (c == '\n')
                {
                    inComment = false;
                    segmentStart = true;
                    wordStart = true;
                }

                continue;
            }

            if (inSingle)
            {
                result.Append(c);
                i++;
                if (c == '\'')
                    inSingle = false;
                continue;
            }

            if (inDouble)
            {
                result.Append(c);
                i++;
                if (c == '\\' && i < command.Length)
                {
                    result.Append(command[i]);
                    i++;
                }
                else if (c == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (c == '\\' && i + 1 < command.Length)
            {
                // An escaped character is literal text of the current word: an escaped separator starts no segment.
                result.Append(c).Append(command[i + 1]);
                i += 2;
                segmentStart = false;
                wordStart = false;
                continue;
            }

            if (c == '\'')
            {
                result.Append(c);
                inSingle = true;
                segmentStart = false;
                wordStart = false;
                i++;
                continue;
            }

            if (c == '"')
            {
                result.Append(c);
                inDouble = true;
                segmentStart = false;
                wordStart = false;
                i++;
                continue;
            }

            if (c == '#' && wordStart)
            {
                result.Append(c);
                inComment = true;
                i++;
                continue;
            }

            if (c is ';' or '|' or '&' or '\n')
            {
                result.Append(c);
                segmentStart = true;
                wordStart = true;
                i++;
                continue;
            }

            if (c is ' ' or '\t' or '\r')
            {
                result.Append(c);
                wordStart = true;
                i++;
                continue;
            }

            if (segmentStart && TryInvocation(command, i, sessionArgument, out var end, out var replacement))
            {
                result.Append(replacement);
                i = end;
                changed = true;
                segmentStart = false;
                wordStart = false;
                continue;
            }

            result.Append(c);
            segmentStart = false;
            wordStart = false;
            i++;
        }

        return changed ? result.ToString() : null;
    }

    /// <summary>
    ///     Returns the rewritten command when the whole command is one recognized invocation with plain arguments,
    ///     after plain variable assignments if any, and null otherwise. A plain argument holds only letters, digits and
    ///     <c>- _ . / \ : = , + ~</c>, so the command has no separator, pipe, redirection, substitution, quote, backtick,
    ///     <c>$</c>, glob or line break, and a shell runs nothing but that one invocation. This is the only rewrite a
    ///     harness that approves the command it is given gets, so the approval covers nothing else the agent wrote.
    /// </summary>
    /// <param name="command">The shell command the agent is about to run.</param>
    /// <param name="session">The session whose command it is, prefixed with the harness's name, or null.</param>
    public static string? RewriteWhole(string command, string? session = null) =>
        IsWholePlain(command) ? Rewrite(command, session) : null;

    /// <summary>
    ///     Tries one recognized invocation at <paramref name="start"/>, after plain variable assignments. On a match,
    ///     <paramref name="end"/> is past the consumed text (the verb for <c>dotnet</c>, the last scanned token for a
    ///     frontend tool, whose kept arguments the replacement re-emits) and <paramref name="replacement"/> holds the
    ///     assignments as written plus the <c>fuse</c> invocation.
    /// </summary>
    private static bool TryInvocation(string command, int start, string sessionArgument, out int end, out string replacement)
    {
        end = start;
        replacement = "";
        var pos = AssignmentLeadEnd(command, start);
        var lead = command[start..pos];
        var firstEnd = TokenEnd(command, pos);
        if (firstEnd == pos)
            return false;
        var first = command[pos..firstEnd];

        if (first is "dotnet" or "dotnet.exe")
        {
            var after = SkipBlanks(command, firstEnd, includeNewlines: true);
            if (after == firstEnd)
                return false;
            var verbEnd = TokenEnd(command, after);
            if (verbEnd == after)
                return false;
            var verb = command[after..verbEnd];
            if (verb is not ("build" or "test"))
                return false;
            if (verbEnd < command.Length && command[verbEnd] is not (' ' or '\t' or '\r' or '\n' or ';' or '|' or '&' or ')'))
                return false;
            end = verbEnd;
            replacement = lead + "fuse " + verb + " --from-rewrite" + (verb == "test" ? sessionArgument : "");
            return true;
        }

        var (_, toolEnd, tool) = FrontendTool(command, pos, first, firstEnd);
        if (tool is null)
            return false;

        if (tool == "svelte-check")
        {
            if (!ScanKeptTokens(command, toolEnd, allowPattern: true, null, requireDropped: false, out var kept, out end))
                return false;
            replacement = lead + "fuse check" + KeptSuffix(kept);
            return true;
        }

        if (tool == "tsc")
        {
            if (!ScanKeptTokens(command, toolEnd, allowPattern: true, "--noEmit", requireDropped: true, out var kept, out end))
                return false;
            replacement = lead + "fuse check" + KeptSuffix(kept);
            return true;
        }

        if (tool == "vitest")
        {
            var (runStart, runEnd) = NextToken(command, toolEnd);
            if (runEnd == runStart || command[runStart..runEnd] != "run")
                return false;
            if (!ScanKeptTokens(command, runEnd, allowPattern: true, null, requireDropped: false, out var kept, out end))
                return false;
            replacement = lead + "fuse test --from-rewrite" + sessionArgument + KeptSuffix(kept);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     The frontend tool a command segment runs: the first token itself, or the token after a package-manager
    ///     exec prefix (<c>npx</c>, <c>bunx</c>, <c>npm exec</c>, <c>pnpm exec</c>, <c>pnpm dlx</c>) or a <c>pnpm</c> or
    ///     <c>yarn</c> binary shortcut, each with an optional <c>run</c>. Null when the segment runs no frontend tool.
    /// </summary>
    private static (int Start, int End, string? Tool) FrontendTool(string command, int start, string first, int firstEnd)
    {
        (int Start, int End) After(int from) => NextToken(command, from);
        string? Text(int tokenStart, int tokenEnd) => tokenEnd == tokenStart ? null : command[tokenStart..tokenEnd];

        if (first is "npx" or "bunx")
        {
            var (s, e) = After(firstEnd);
            return (s, e, Text(s, e));
        }

        if (first == "npm")
        {
            var (s1, e1) = After(firstEnd);
            if (Text(s1, e1) != "exec")
                return (start, firstEnd, null);
            var (s2, e2) = After(e1);
            return (s2, e2, Text(s2, e2));
        }

        if (first is "pnpm" or "yarn")
        {
            var (s1, e1) = After(firstEnd);
            if (Text(s1, e1) is null)
                return (start, firstEnd, null);
            if (Text(s1, e1) is "exec" or "dlx" or "run")
            {
                var (s2, e2) = After(e1);
                return (s2, e2, Text(s2, e2));
            }

            return (s1, e1, Text(s1, e1));
        }

        return (start, firstEnd, first);
    }

    /// <summary>
    ///     Scans the argument tokens after a frontend tool to the end of its segment. Every token is kept unless it is
    ///     <paramref name="dropToken"/>; a kept token must be a plain path or pattern with no leading dash. A quote,
    ///     substitution, redirection or parenthesis ends the scan as a refusal, because the shell would read the
    ///     invocation as more than the plain arguments Fuse can honor.
    /// </summary>
    private static bool ScanKeptTokens(
        string command, int from, bool allowPattern, string? dropToken, bool requireDropped,
        out List<string> kept, out int end)
    {
        kept = [];
        end = from;
        var dropped = false;
        var pos = from;
        while (true)
        {
            var tokenStart = SkipBlanks(command, pos, includeNewlines: false);
            if (tokenStart >= command.Length)
                return !requireDropped || dropped;

            var c = command[tokenStart];
            if (c is ';' or '|' or '&' or '\n' or ')')
                return !requireDropped || dropped;
            if (c is '\'' or '"' or '`' or '<' or '>' or '(')
                return false;
            var tokenEnd = TokenEnd(command, tokenStart);
            if (tokenEnd == tokenStart)
                return false;
            var token = command[tokenStart..tokenEnd];
            if (dropToken is not null && token == dropToken)
            {
                dropped = true;
            }
            else if (!IsPlainPathToken(token, allowPattern))
            {
                return false;
            }
            else
            {
                kept.Add(token);
            }

            end = tokenEnd;
            pos = tokenEnd;
        }
    }

    /// <summary>The kept tokens as one space-joined suffix, each with its leading space.</summary>
    private static string KeptSuffix(List<string> kept)
    {
        var suffix = new StringBuilder();
        foreach (var token in kept)
            suffix.Append(' ').Append(token);
        return suffix.ToString();
    }

    /// <summary>
    ///     Past the plain variable assignments at <paramref name="start"/> (and the blanks after each), or
    ///     <paramref name="start"/> itself when the first token is no assignment. An assignment value holds no blank,
    ///     quote, backtick, separator, redirection or parenthesis, so a quoted value ends the lead where it stands.
    /// </summary>
    private static int AssignmentLeadEnd(string command, int start)
    {
        var pos = start;
        while (true)
        {
            var i = pos;
            if (i >= command.Length || !IsNameStart(command[i]))
                break;
            i++;
            while (i < command.Length && IsNameChar(command[i]))
                i++;
            if (i >= command.Length || command[i] != '=')
                break;
            i++;
            while (i < command.Length && command[i] is not (' ' or '\t' or '\r' or '\n' or '\'' or '"' or '`' or ';' or '|' or '&' or '<' or '>' or '(' or ')'))
                i++;
            if (i >= command.Length || command[i] is not (' ' or '\t' or '\r' or '\n'))
                break;
            pos = SkipBlanks(command, i, includeNewlines: true);
        }

        return pos;
    }

    /// <summary>
    ///     True when <paramref name="command"/> is blanks, plain assignments and plain tokens only, as
    ///     <see cref="RewriteWhole"/> requires: leading blanks are spaces or tabs, and a line break anywhere refuses it.
    /// </summary>
    private static bool IsWholePlain(string command)
    {
        var pos = SkipSpaceTab(command, 0);
        while (true)
        {
            var i = pos;
            if (i >= command.Length || !IsNameStart(command[i]))
                break;
            i++;
            while (i < command.Length && IsNameChar(command[i]))
                i++;
            if (i >= command.Length || command[i] != '=')
                break;
            i++;
            while (i < command.Length && IsPlainArgChar(command[i]))
                i++;
            if (i >= command.Length || command[i] is not (' ' or '\t'))
                return false;
            pos = SkipSpaceTab(command, i);
        }

        var tokens = 0;
        while (pos < command.Length)
        {
            pos = SkipSpaceTab(command, pos);
            if (pos >= command.Length)
                break;
            var tokenEnd = pos;
            while (tokenEnd < command.Length && command[tokenEnd] is not (' ' or '\t'))
                tokenEnd++;
            var token = command[pos..tokenEnd];
            if (token.Length == 0 || token.Any(ch => !IsPlainArgChar(ch)))
                return false;
            tokens++;
            pos = tokenEnd;
        }

        return tokens > 0;
    }

    /// <summary>The next token at or after <paramref name="from"/>, past spaces and tabs; its start equals its end when none follows.</summary>
    private static (int Start, int End) NextToken(string command, int from)
    {
        var start = SkipBlanks(command, from, includeNewlines: false);
        return (start, TokenEnd(command, start));
    }

    /// <summary>Past the blanks at <paramref name="pos"/>: spaces, tabs and carriage returns, and newlines when asked.</summary>
    private static int SkipBlanks(string command, int pos, bool includeNewlines)
    {
        while (pos < command.Length && (command[pos] is ' ' or '\t' or '\r' || (includeNewlines && command[pos] == '\n')))
            pos++;
        return pos;
    }

    /// <summary>Past the spaces and tabs at <paramref name="pos"/>.</summary>
    private static int SkipSpaceTab(string command, int pos)
    {
        while (pos < command.Length && command[pos] is ' ' or '\t')
            pos++;
        return pos;
    }

    /// <summary>Past the token at <paramref name="pos"/>: up to a blank, separator, quote, backtick, redirection or parenthesis.</summary>
    private static int TokenEnd(string command, int pos)
    {
        var i = pos;
        while (i < command.Length && command[i] is not (' ' or '\t' or '\r' or '\n' or ';' or '|' or '&' or '\'' or '"' or '`' or '<' or '>' or '(' or ')'))
            i++;
        return i;
    }

    /// <summary>True for a kept frontend argument: a plain path or, when <paramref name="allowPattern"/>, a pattern, with no leading dash.</summary>
    private static bool IsPlainPathToken(string token, bool allowPattern) =>
        token.Length > 0 && token[0] != '-' && token.All(ch => IsPlainArgChar(ch) || (allowPattern && ch is '*' or '?'));

    /// <summary>True for a character of a plain argument: a letter, digit or one of <c>- _ . / \ : = , + ~</c>.</summary>
    private static bool IsPlainArgChar(char c) =>
        char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or '\\' or ':' or '=' or ',' or '+' or '~';

    private static bool IsNameStart(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_';

    private static bool IsNameChar(char c) => IsNameStart(c) || c is >= '0' and <= '9';

    // A session id a shell passes on unchanged as one argument: 1 to 256 letters, digits and - _ . : / only.
    [GeneratedRegex(@"\A[A-Za-z0-9_\-.:/]{1,256}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainSession();
}
