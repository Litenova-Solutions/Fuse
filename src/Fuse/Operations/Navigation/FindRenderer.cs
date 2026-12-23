using System.Globalization;
using System.Text;
using System.Text.Json;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Navigation;

/// <summary>
///     Renders a <see cref="FindReport"/> as the text an agent reads or as JSON. Text mode prints one scannable line per
///     match, <c>&lt;path&gt;:&lt;line&gt; [&lt;kind&gt;] &lt;symbol&gt; (&lt;base1, base2&gt;)</c>, after a header that
///     counts the matches shown and found.
/// </summary>
internal static class FindRenderer
{
    /// <summary>Renders <paramref name="report"/> as JSON when <paramref name="json"/> is true, and as text otherwise.</summary>
    /// <param name="report">The matches the engine answered with.</param>
    /// <param name="json">True for the JSON report.</param>
    /// <returns>The rendered matches, which always exit clean.</returns>
    internal static OperationResult Render(FindReport report, bool json)
    {
        if (json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(report, ProtocolJson.Default.FindReport));
        return new OperationResult(Outcome.Clean, RenderText(report));
    }

    /// <summary>Renders the header and one line per match.</summary>
    /// <param name="report">The matches the engine answered with.</param>
    /// <returns>The text, starting with the count header, without a trailing newline.</returns>
    private static string RenderText(FindReport report)
    {
        var text = new StringBuilder();
        text.Append("find: ")
            .Append(report.Matches.Length.ToString(CultureInfo.InvariantCulture))
            .Append(" of ")
            .Append(report.TotalCount.ToString(CultureInfo.InvariantCulture))
            .Append(" matches (")
            .Append(report.ElapsedMs.ToString(CultureInfo.InvariantCulture))
            .Append("ms)");
        var hasCategories = report.Matches.Any(m => !string.IsNullOrWhiteSpace(m.Category));
        if (!hasCategories)
        {
            foreach (var match in report.Matches)
                AppendMatch(text, match, indent: "");
            return text.ToString();
        }

        var order = new List<string>();
        var groups = new Dictionary<string, List<FindReport.FindMatch>>(StringComparer.Ordinal);
        foreach (var match in report.Matches)
        {
            var category = string.IsNullOrWhiteSpace(match.Category) ? "csharp" : match.Category;
            if (!groups.TryGetValue(category, out var list))
            {
                list = [];
                groups[category] = list;
                order.Add(category);
            }

            list.Add(match);
        }

        foreach (var category in order)
        {
            text.Append('\n').Append(category).Append(':');
            foreach (var match in groups[category])
                AppendMatch(text, match, indent: "  ");
        }

        return text.ToString();
    }

    private static void AppendMatch(StringBuilder text, FindReport.FindMatch match, string indent)
    {
        text.Append('\n')
            .Append(indent)
            .Append(match.Path)
            .Append(':')
            .Append(match.Line.ToString(CultureInfo.InvariantCulture))
            .Append(" [")
            .Append(match.Kind)
            .Append("] ")
            .Append(match.Symbol);
        if (match.BaseTypes.Length > 0)
            text.Append(" (").Append(string.Join(", ", match.BaseTypes)).Append(')');
    }
}
