using System.Diagnostics;
using System.Text.Json;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Refactor;

/// <summary>
///     Reads a batch manifest: a JSON object <c>{ "operations": [ ... ] }</c> or an NDJSON stream of one operation per
///     line. Every step is a <c>Rename</c>, <c>Move</c>, <c>AdjustNamespaces</c> or <c>FixUsings</c> operation in the
///     wire's own JSON shape, read with the same names <see cref="RefactorPlanRequest"/> carries, and a manifest holds
///     at most <see cref="RefactorArguments.MaxBatchOperations"/> of them.
/// </summary>
internal static class RefactorManifestParser
{
    /// <summary>Reads <paramref name="input"/> as an operations envelope or as one operation per line.</summary>
    /// <param name="input">The manifest text, from a file or standard input.</param>
    /// <returns>The operations in order, or the refusal to print when the manifest does not parse.</returns>
    public static ParseResult<RefactorOpSpec[]> Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var text = input.Trim();
        if (text.Length == 0)
            return Refused("fuse: the refactor batch manifest is empty; give {\"operations\": [...]} or one operation per line");

        var elements = ReadElements(text);
        List<JsonElement> read;
        switch (elements)
        {
            case ParseResult<List<JsonElement>>.Parsed parsed:
                read = parsed.Value;
                break;
            case ParseResult<List<JsonElement>>.Refused refused:
                return Refused(refused.Message);
            default:
                throw new UnreachableException($"a manifest read is parsed or refused, not {elements.GetType().Name}");
        }
        if (read.Count == 0)
            return Refused("fuse: the refactor batch manifest holds no operations; give at least one rename, move, adjust_namespaces or fix_usings step");
        if (read.Count > RefactorArguments.MaxBatchOperations)
            return Refused($"fuse: the manifest names {read.Count} operations, more than the {RefactorArguments.MaxBatchOperations} one batch runs; split it");

        var operations = new List<RefactorOpSpec>(read.Count);
        for (var index = 0; index < read.Count; index++)
        {
            RefactorOpSpec? operation;
            try
            {
                operation = JsonSerializer.Deserialize(read[index], ProtocolJson.Default.RefactorOpSpec);
            }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                return Refused($"fuse: manifest operation {index + 1} is not a refactor operation: {e.Message}");
            }

            if (operation is null)
                return Refused($"fuse: manifest operation {index + 1} is empty");
            if (operation is RefactorOpSpec.Batch)
                return Refused($"fuse: manifest operation {index + 1} is a batch; a batch manifest holds only rename, move, adjust_namespaces and fix_usings steps");
            operations.Add(operation);
        }

        return new ParseResult<RefactorOpSpec[]>.Parsed([.. operations]);
    }

    /// <summary>
    ///     Reads the manifest as one JSON document, or as one operation per line when it is not one document. An object
    ///     with an <c>operations</c> array is the envelope; any other object is one operation.
    /// </summary>
    /// <param name="text">The trimmed manifest text.</param>
    /// <returns>The operation elements, or the refusal to print.</returns>
    private static ParseResult<List<JsonElement>> ReadElements(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ParseResult<List<JsonElement>>.Refused("fuse: the manifest is a JSON object {\"operations\": [...]} or one operation JSON object per line");
            if (root.TryGetProperty("operations", out var operations) && !root.TryGetProperty("op", out _))
            {
                if (operations.ValueKind != JsonValueKind.Array)
                    return new ParseResult<List<JsonElement>>.Refused("fuse: the manifest's \"operations\" is an array of rename, move, adjust_namespaces and fix_usings steps");
                return new ParseResult<List<JsonElement>>.Parsed([.. operations.EnumerateArray().Select(element => element.Clone())]);
            }

            return new ParseResult<List<JsonElement>>.Parsed([root.Clone()]);
        }
        catch (JsonException)
        {
            // Several operation lines are not one JSON document, so read them one line at a time.
        }

        var elements = new List<JsonElement>();
        var lines = text.Split('\n');
        for (var line = 0; line < lines.Length; line++)
        {
            var trimmed = lines[line].Trim();
            if (trimmed.Length == 0)
                continue;
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return new ParseResult<List<JsonElement>>.Refused($"fuse: manifest line {line + 1} is not a JSON operation object");
                elements.Add(document.RootElement.Clone());
            }
            catch (JsonException e)
            {
                return new ParseResult<List<JsonElement>>.Refused($"fuse: manifest line {line + 1} is not JSON: {e.Message}");
            }
        }

        return new ParseResult<List<JsonElement>>.Parsed(elements);
    }

    /// <summary>The refusal that ends parsing.</summary>
    private static ParseResult<RefactorOpSpec[]> Refused(string message) => new ParseResult<RefactorOpSpec[]>.Refused(message);
}
