using Fuse.Contracts.Model;
namespace Fuse.Contracts;

/// <summary>
///     Diffs the semantic endpoint and DTO extraction of the current tree against the baseline at HEAD.
/// </summary>
internal sealed class SemanticContractDiffer
{
    /// <summary>Creates a semantic contract differ.</summary>
    public SemanticContractDiffer()
    {
    }

    internal List<ContractChange> Diff(WalkResult current, WalkResult baseline)
    {
        var changes = new List<ContractChange>();
        var currentOps = current.Endpoints.GroupBy(e => e.Method + " " + e.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var baselineOps = baseline.Endpoints.GroupBy(e => e.Method + " " + e.Route).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var key in baselineOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!currentOps.ContainsKey(key))
                changes.Add(new ContractChange("operation_removed", key, $"operation {key} was removed", ContractProvenance.Semantic, true));
        }

        foreach (var key in currentOps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!baselineOps.ContainsKey(key))
                changes.Add(new ContractChange("operation_added", key, $"operation {key} was added", ContractProvenance.Semantic, false));
        }

        foreach (var name in baseline.SchemasByName.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!current.SchemasByName.ContainsKey(name))
                changes.Add(new ContractChange("schema_removed", name, $"schema {name} was removed", ContractProvenance.Semantic, true));
        }

        foreach (var name in current.SchemasByName.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!baseline.SchemasByName.TryGetValue(name, out var before))
            {
                changes.Add(new ContractChange("schema_added", name, $"schema {name} was added", ContractProvenance.Semantic, false));
                continue;
            }

            var after = current.SchemasByName[name];
            DiffSchema(name, before, after, changes);
        }

        return changes;
    }

    private void DiffSchema(string name, AspNetEndpointExtractor.DtoSchema before, AspNetEndpointExtractor.DtoSchema after, List<ContractChange> changes)
    {
        var beforeProps = before.Properties.ToDictionary(p => p.WireName, StringComparer.Ordinal);
        var afterProps = after.Properties.ToDictionary(p => p.WireName, StringComparer.Ordinal);
        foreach (var wire in beforeProps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!afterProps.ContainsKey(wire))
                changes.Add(new ContractChange("property_removed", name, $"schema {name} property {wire} was removed", ContractProvenance.Semantic, true));
        }

        foreach (var wire in afterProps.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!beforeProps.TryGetValue(wire, out var beforeProperty))
            {
                var required = afterProps[wire].Required;
                changes.Add(new ContractChange("property_added", name, $"schema {name} property {wire} was added" + (required ? " as required" : ""), ContractProvenance.Semantic, required));
            }
            else if (beforeProperty.Required != afterProps[wire].Required)
            {
                var nowRequired = afterProps[wire].Required;
                changes.Add(new ContractChange(nowRequired ? "required_added" : "required_removed", name, $"schema {name} property {wire} became {(nowRequired ? "required" : "optional")}", ContractProvenance.Semantic, nowRequired));
            }
            else if (!string.Equals(beforeProperty.TypeName, afterProps[wire].TypeName, StringComparison.Ordinal))
            {
                changes.Add(new ContractChange("property_type_changed", name, $"schema {name} property {wire} type changed from {beforeProperty.TypeName} to {afterProps[wire].TypeName}", ContractProvenance.Semantic, true));
            }
        }

        foreach (var value in before.EnumValues.Except(after.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_removed", name, $"schema {name} enum value {value} was removed", ContractProvenance.Semantic, true));
        foreach (var value in after.EnumValues.Except(before.EnumValues, StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
            changes.Add(new ContractChange("enum_value_added", name, $"schema {name} enum value {value} was added", ContractProvenance.Semantic, false));
        var beforeDisc = DiscriminatorKey(before);
        var afterDisc = DiscriminatorKey(after);
        if (!string.Equals(beforeDisc, afterDisc, StringComparison.Ordinal))
            changes.Add(new ContractChange("discriminator_changed", name, $"schema {name} discriminator changed", ContractProvenance.Semantic, true));
    }

    private string DiscriminatorKey(AspNetEndpointExtractor.DtoSchema schema) =>
        (schema.DiscriminatorProperty ?? "") + "|" + string.Join(",", schema.DerivedTypes.Select(d => d.TypeName + "=" + d.DiscriminatorValue).OrderBy(v => v, StringComparer.Ordinal));
}

