using Fuse.Contracts.Model;
using static Fuse.Contracts.OpenApiArtifactDiff;
namespace Fuse.Contracts;

/// <summary>
///     Diffs parsed OpenAPI documents against their HEAD contents and reports the contract changes.
/// </summary>
internal sealed class OpenApiArtifactDiffer
{
    private readonly OpenApiDocumentParser _parser;

    /// <summary>Creates an OpenAPI artifact differ.</summary>
    /// <param name="parser">Parses OpenAPI documents before diffing.</param>
    public OpenApiArtifactDiffer(OpenApiDocumentParser parser)
    {
        _parser = parser;
    }

    /// <summary>Diffs one document's HEAD text (null when the document is new) against its working-tree text.</summary>
    /// <param name="documentPath">Repository-relative document path.</param>
    /// <param name="baselineText">The document at HEAD, or null when it did not exist.</param>
    /// <param name="currentText">The document on disk, or null when it was deleted.</param>
    /// <returns>The diff for this document.</returns>
    public DiffResult Diff(string documentPath, string? baselineText, string? currentText) =>
        DiffDocuments(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [documentPath] = baselineText },
            currentText is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal) { [documentPath] = currentText });

    /// <summary>Diffs every current document against its HEAD text (a missing HEAD entry means a new document).</summary>
    /// <param name="baselineByPath">HEAD texts by repository-relative path.</param>
    /// <param name="currentByPath">Working-tree texts by repository-relative path.</param>
    /// <returns>The combined diff.</returns>
    public DiffResult DiffDocuments(
        IReadOnlyDictionary<string, string?> baselineByPath,
        IReadOnlyDictionary<string, string> currentByPath)
    {
        var changes = new List<ContractChange>();
        var documents = new List<ArtifactDocument>();
        var operations = new List<ContractOperationKey>();
        var complete = true;
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in baselineByPath.Keys)
            paths.Add(path);
        foreach (var path in currentByPath.Keys)
            paths.Add(path);
        foreach (var path in paths)
        {
            var baseline = baselineByPath.TryGetValue(path, out var baselineText) && baselineText != null
                ? _parser.Parse(path, baselineText)
                : null;
            var current = currentByPath.TryGetValue(path, out var currentText) ? _parser.Parse(path, currentText) : null;
            if (current != null)
            {
                documents.Add(current);
                complete &= current.IsComplete;
                operations.AddRange(current.Operations.Select(op => new ContractOperationKey(path, op.Method, op.Route, op.OperationId)));
            }

            if (baseline != null)
                complete &= baseline.IsComplete;
            DiffDocument(path, baseline, current, changes);
        }

        return new DiffResult(operations, changes, documents, currentByPath.Count > 0, complete);
    }

    private void DiffDocument(string documentPath, ArtifactDocument? baseline, ArtifactDocument? current, List<ContractChange> changes)
    {
        var beforeOps = (baseline?.Operations ?? []).GroupBy(o => o.Method + " " + o.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var afterOps = (current?.Operations ?? []).GroupBy(o => o.Method + " " + o.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var key in beforeOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterOps.ContainsKey(key))
                changes.Add(new ContractChange("operation_removed", key, $"operation {key} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        }

        foreach (var key in afterOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeOps.TryGetValue(key, out var before))
            {
                changes.Add(new ContractChange("operation_added", key, $"operation {key} was added to {documentPath}", ContractProvenance.SchemaArtifact, false));
                continue;
            }

            DiffParameters(key, documentPath, before.Parameters, afterOps[key].Parameters, changes);
        }

        var beforeSchemas = (baseline?.Schemas ?? []).ToDictionary(s => s.Name, StringComparer.Ordinal);
        var afterSchemas = (current?.Schemas ?? []).ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var name in beforeSchemas.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterSchemas.ContainsKey(name))
                changes.Add(new ContractChange("schema_removed", name, $"schema {name} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        }

        foreach (var name in afterSchemas.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeSchemas.TryGetValue(name, out var before))
            {
                changes.Add(new ContractChange("schema_added", name, $"schema {name} was added to {documentPath}", ContractProvenance.SchemaArtifact, false));
                continue;
            }

            DiffSchema(name, documentPath, before, afterSchemas[name], changes);
        }
    }

    private void DiffParameters(string key, string documentPath, IReadOnlyList<ParamInfo> before, IReadOnlyList<ParamInfo> after, List<ContractChange> changes)
    {
        var beforeByKey = before.GroupBy(p => p.Name + ":" + p.Location).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var afterByKey = after.GroupBy(p => p.Name + ":" + p.Location).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var parameterKey in beforeByKey.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterByKey.ContainsKey(parameterKey))
                changes.Add(new ContractChange("parameter_removed", key, $"operation {key} parameter {parameterKey} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        }

        foreach (var parameterKey in afterByKey.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeByKey.TryGetValue(parameterKey, out var beforeParameter))
            {
                var required = afterByKey[parameterKey].Required;
                changes.Add(new ContractChange("parameter_added", key, $"operation {key} parameter {parameterKey} was added" + (required ? " as required" : "") + $" to {documentPath}", ContractProvenance.SchemaArtifact, required));
            }
            else if (beforeParameter.Required != afterByKey[parameterKey].Required)
            {
                var nowRequired = afterByKey[parameterKey].Required;
                changes.Add(new ContractChange("parameter_required_changed", key, $"operation {key} parameter {parameterKey} became {(nowRequired ? "required" : "optional")} in {documentPath}", ContractProvenance.SchemaArtifact, nowRequired));
            }
        }
    }

    private void DiffSchema(string name, string documentPath, ArtifactSchema before, ArtifactSchema after, List<ContractChange> changes)
    {
        var beforeProps = before.PropertyNames.ToHashSet(StringComparer.Ordinal);
        var afterProps = after.PropertyNames.ToHashSet(StringComparer.Ordinal);
        var beforeRequired = before.RequiredNames.ToHashSet(StringComparer.Ordinal);
        var afterRequired = after.RequiredNames.ToHashSet(StringComparer.Ordinal);
        foreach (var property in beforeProps.Except(afterProps, StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
            changes.Add(new ContractChange("property_removed", name, $"schema {name} property {property} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        foreach (var property in afterProps.Except(beforeProps, StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
        {
            var required = afterRequired.Contains(property);
            changes.Add(new ContractChange("property_added", name, $"schema {name} property {property} was added" + (required ? " as required" : "") + $" to {documentPath}", ContractProvenance.SchemaArtifact, required));
        }

        foreach (var property in beforeProps.Intersect(afterProps, StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
        {
            if (beforeRequired.Contains(property) != afterRequired.Contains(property))
            {
                var nowRequired = afterRequired.Contains(property);
                changes.Add(new ContractChange(nowRequired ? "required_added" : "required_removed", name, $"schema {name} property {property} became {(nowRequired ? "required" : "optional")} in {documentPath}", ContractProvenance.SchemaArtifact, nowRequired));
            }
        }

        if (!string.Equals(before.TypeName, after.TypeName, StringComparison.Ordinal))
            changes.Add(new ContractChange("property_type_changed", name, $"schema {name} type changed from {before.TypeName ?? "none"} to {after.TypeName ?? "none"} in {documentPath}", ContractProvenance.SchemaArtifact, true));
        foreach (var value in before.EnumValues.Except(after.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_removed", name, $"schema {name} enum value {value} was removed from {documentPath}", ContractProvenance.SchemaArtifact, true));
        foreach (var value in after.EnumValues.Except(before.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_added", name, $"schema {name} enum value {value} was added to {documentPath}", ContractProvenance.SchemaArtifact, false));
        var beforeDisc = (before.DiscriminatorProperty ?? "") + "|" + string.Join(",", before.DiscriminatorValues);
        var afterDisc = (after.DiscriminatorProperty ?? "") + "|" + string.Join(",", after.DiscriminatorValues);
        if (!string.Equals(beforeDisc, afterDisc, StringComparison.Ordinal))
            changes.Add(new ContractChange("discriminator_changed", name, $"schema {name} discriminator changed in {documentPath}", ContractProvenance.SchemaArtifact, true));
    }

    // Minimal block-YAML reader for OpenAPI documents: indentation maps and sequences, quoted scalars, and
    // one-line flow collections. It reads the structure OpenAPI emitters write; anchors and multi-line scalars are
}

