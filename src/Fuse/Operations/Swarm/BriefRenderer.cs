using System.Text;
using System.Text.Json;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Swarm;

/// <summary>
///     Renders a <see cref="BriefReport"/> as the text a worker reads or as JSON. Text mode names the slice, its
///     owning projects and target frameworks, the dependencies a worker may and may not use, the frontend roots it
///     intersects, the active guards it must not cross, and then the ranked referenced outlines, test fixtures, and
///     contract surface entries. JSON carries the whole report, including the target frameworks, the allowed and
///     disallowed dependencies, the contract surface, and the frontend roots.
/// </summary>
internal static class BriefRenderer
{
    /// <summary>Renders <paramref name="report"/> as JSON when <paramref name="json"/> is true, and as text otherwise.</summary>
    /// <param name="report">The brief the engine answered with.</param>
    /// <param name="json">True for the JSON report.</param>
    /// <returns>The brief text or JSON, which always exits clean.</returns>
    internal static OperationResult Render(BriefReport report, bool json)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(report, ProtocolJson.Default.BriefReport));
        return new OperationResult(Outcome.Clean, RenderText(report));
    }

    /// <summary>The text form of a brief: metadata first, then the ranked symbols and fixtures the budget kept.</summary>
    /// <param name="report">The brief the engine answered with.</param>
    /// <returns>The text, without a trailing newline.</returns>
    private static string RenderText(BriefReport report)
    {
        var text = new StringBuilder();
        text.Append(
            $"fuse: {report.OwnedFiles.Length} owned file(s), {report.OwningProjects.Length} owning project(s), {report.ReferencedSymbols.Length} referenced symbol(s), {report.TestFixtures.Length} test fixture(s) ({report.UsedBytes} of {report.BudgetBytes} bytes{(report.Truncated ? ", truncated" : "")})");
        foreach (var file in report.OwnedFiles)
            text.Append($"\n  {file}");
        AppendLine(text, "owning projects", report.OwningProjects);
        AppendLine(text, "target frameworks", report.TargetFrameworks);
        AppendLine(text, "project references", report.ProjectReferences);
        AppendLine(text, "allowed dependencies", report.AllowedDependencies);
        AppendLine(text, "disallowed dependencies", report.DisallowedDependencies);
        AppendLine(text, "frontend roots", report.FrontendRoots);
        if (report.ActiveGuards.Length > 0)
            AppendLine(text, "active guards", report.ActiveGuards);
        if (report.Truncated)
            text.Append("\nlower-priority symbols, contract surface entries, and fixtures were omitted to stay within the budget");

        if (report.ReferencedSymbols.Length > 0)
        {
            text.Append("\n  referenced symbols:");
            foreach (var symbol in report.ReferencedSymbols)
            {
                text.Append($"\n  {symbol.Symbol} ({symbol.Project}, {symbol.File})");
                foreach (var member in symbol.Members)
                    text.Append($"\n    {member}");
            }
        }

        if (report.TestFixtures.Length > 0)
        {
            text.Append("\n  test fixtures:");
            foreach (var fixture in report.TestFixtures)
            {
                text.Append($"\n  {fixture.TypeName} ({fixture.Project}, {fixture.File})");
                foreach (var member in fixture.Members)
                    text.Append($"\n    {member}");
            }
        }

        if (report.ContractSurface is { Length: > 0 })
        {
            text.Append("\n  contract surface:");
            foreach (var entry in report.ContractSurface)
                text.Append($"\n    {entry}");
        }

        return text.ToString();
    }

    /// <summary>Appends one <c>label: values</c> line, skipped when <paramref name="values"/> is empty.</summary>
    /// <param name="text">The text being built.</param>
    /// <param name="label">The line label.</param>
    /// <param name="values">The values to join.</param>
    private static void AppendLine(StringBuilder text, string label, string[] values)
    {
        if (values.Length == 0)
            return;
        text.Append($"\n  {label}: ").Append(string.Join(", ", values));
    }
}
