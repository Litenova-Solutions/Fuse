using System.Text;
using System.Text.Json;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Navigation;

/// <summary>Renders a <see cref="SymbolRefsReport"/> as the text <c>fuse refs</c> prints, or as its JSON object.</summary>
internal static class RefsRenderer
{
    /// <summary>
    ///     Renders the report: the symbol header, its definitions, its implementations, overrides, and derived types, then
    ///     its references grouped by project.
    /// </summary>
    /// <param name="report">The engine's answer.</param>
    /// <param name="json">True for the report's JSON object instead of text.</param>
    /// <returns>A clean result: a found symbol exits 0 even with no references.</returns>
    internal static OperationResult Render(SymbolRefsReport report, bool json)
    {
        if (json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(report, ProtocolJson.Default.SymbolRefsReport));

        var text = new StringBuilder();
        text.Append($"fuse: {report.SymbolKind} {report.DisplayName} ({report.OwningProject})");
        if (!string.IsNullOrWhiteSpace(report.DocSummary))
            text.Append($"\n  summary: {report.DocSummary}");
        text.Append("\ndefinitions:");
        if (report.Definitions.Length == 0)
            text.Append("\n  none");
        foreach (var definition in report.Definitions)
            text.Append($"\n  {definition.Path}:{definition.Line}:{definition.Column}");
        AppendImplementationGroups(text, report.Implementations);
        AppendReferences(text, report);
        return new OperationResult(Outcome.Clean, text.ToString());
    }

    /// <summary>Prints implementations, overrides, and derived types under the heading for each kind, when non-empty.</summary>
    private static void AppendImplementationGroups(StringBuilder text, ReportedSymbolLocation[] locations)
    {
        var implementations = new List<ReportedSymbolLocation>();
        var overrides = new List<ReportedSymbolLocation>();
        var derived = new List<ReportedSymbolLocation>();
        foreach (var location in locations)
        {
            if (location.Kind == "override")
                overrides.Add(location);
            else if (location.Kind == "derived")
                derived.Add(location);
            else
                implementations.Add(location);
        }

        AppendLocations(text, "implementations", implementations);
        AppendLocations(text, "overrides", overrides);
        AppendLocations(text, "derived", derived);
    }

    /// <summary>Prints one heading and its locations, each as <c>path:line:column</c> followed by its source line.</summary>
    private static void AppendLocations(StringBuilder text, string heading, List<ReportedSymbolLocation> locations)
    {
        if (locations.Count == 0)
            return;
        text.Append($"\n{heading}:");
        foreach (var location in locations)
        {
            var signature = string.IsNullOrWhiteSpace(location.Snippet) ? "" : $" {location.Snippet}";
            text.Append($"\n  {location.Path}:{location.Line}:{location.Column}{signature}");
        }
    }

    /// <summary>Prints the reference count, then every reference grouped by project in the order the engine reported them.</summary>
    private static void AppendReferences(StringBuilder text, SymbolRefsReport report)
    {
        if (report.TotalReferenceCount == 0)
        {
            text.Append("\nreferences: none");
            return;
        }

        text.Append(report.References.Length < report.TotalReferenceCount
            ? $"\nreferences: {report.TotalReferenceCount} found, {report.References.Length} shown (raise --max)"
            : $"\nreferences: {report.References.Length}");
        var order = new List<string>();
        var groups = new Dictionary<string, List<ReportedSymbolLocation>>(StringComparer.Ordinal);
        foreach (var reference in report.References)
        {
            if (!groups.TryGetValue(reference.Project, out var locations))
            {
                locations = [];
                groups[reference.Project] = locations;
                order.Add(reference.Project);
            }

            locations.Add(reference);
        }

        foreach (var project in order)
        {
            text.Append($"\n  {project}:");
            foreach (var reference in groups[project])
            {
                var depthTag = reference.Depth is > 1 ? $" [depth {reference.Depth}]" : "";
                var callerTag = string.IsNullOrWhiteSpace(reference.CallerSymbol) ? "" : $" ({reference.CallerSymbol})";
                text.Append($"\n    {reference.Path}({reference.Line},{reference.Column}): [{reference.Kind}]{depthTag}{callerTag} {reference.Snippet}");
            }
        }
    }
}
