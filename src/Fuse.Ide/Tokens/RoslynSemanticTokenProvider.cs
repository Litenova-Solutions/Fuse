using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Fuse.Protocol.Lsp.Payloads;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Classification;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Tokens;

/// <summary>
///     Emits LSP 3.17 delta-encoded semantic tokens backed by Roslyn's <see cref="Classifier"/>.
///     Token indices and modifier bit flags align with <see cref="LspSemanticTokenLegend"/>.
/// </summary>
internal sealed class RoslynSemanticTokenProvider
{
    private const int ModifierReadonly = 1 << 2;
    private const int ModifierStatic = 1 << 3;

    private static readonly FrozenDictionary<string, int> TypeIndexByName = BuildTypeIndex();
    private readonly ConditionalWeakTable<Document, ConcurrentDictionary<(int Start, int End), int[]>> _cache = new();

    internal async Task<int[]> GetTokensAsync(
        Document document,
        int? startLine,
        int? endLine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var cacheKey = (startLine ?? -1, endLine ?? -1);
        var perDoc = _cache.GetOrCreateValue(document);
        if (perDoc.TryGetValue(cacheKey, out var cached))
            return cached;

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (text.Length == 0 || text.Lines.Count == 0)
            return [];

        var targetSpan = ComputeSpan(text, startLine, endLine);
        var spans = await Classifier.GetClassifiedSpansAsync(document, targetSpan, cancellationToken).ConfigureAwait(false);

        var grouped = new Dictionary<TextSpan, (int TokenType, int Modifiers)>();
        foreach (var classified in spans)
        {
            if (classified.TextSpan.IsEmpty)
                continue;

            if (string.Equals(classified.ClassificationType, ClassificationTypeNames.StaticSymbol, StringComparison.Ordinal))
            {
                if (grouped.TryGetValue(classified.TextSpan, out var existing))
                    grouped[classified.TextSpan] = (existing.TokenType, existing.Modifiers | ModifierStatic);
                else
                    grouped[classified.TextSpan] = (-1, ModifierStatic);
                continue;
            }

            if (!TryMapClassification(classified.ClassificationType, out var tokenType, out var extraModifiers))
                continue;

            if (grouped.TryGetValue(classified.TextSpan, out var current))
            {
                var chosenType = current.TokenType >= 0 ? current.TokenType : tokenType;
                grouped[classified.TextSpan] = (chosenType, current.Modifiers | extraModifiers);
            }
            else
            {
                grouped[classified.TextSpan] = (tokenType, extraModifiers);
            }
        }

        if (grouped.Count == 0)
            return [];

        var tokens = new List<(int Line, int Start, int Length, int Type, int Modifiers)>(grouped.Count);
        foreach (var (span, (tokenType, modifiers)) in grouped)
        {
            if (tokenType < 0)
                continue;
            AppendSingleLineTokens(text, span, tokenType, modifiers, tokens);
        }

        if (tokens.Count == 0)
            return [];

        tokens.Sort(static (left, right) =>
        {
            var lineCmp = left.Line.CompareTo(right.Line);
            if (lineCmp != 0)
                return lineCmp;
            var startCmp = left.Start.CompareTo(right.Start);
            return startCmp != 0 ? startCmp : left.Length.CompareTo(right.Length);
        });

        var data = new List<int>(tokens.Count * 5);
        var prevLine = 0;
        var prevStart = 0;
        var lastLine = -1;
        var lastEnd = -1;
        foreach (var (line, start, length, type, modifiers) in tokens)
        {
            if (length <= 0)
                continue;
            // LSP semantic tokens must be non-overlapping and strictly ordered.
            if (line == lastLine && start < lastEnd)
                continue;

            var deltaLine = line - prevLine;
            var deltaStart = deltaLine == 0 ? start - prevStart : start;
            data.Add(deltaLine);
            data.Add(deltaStart);
            data.Add(length);
            data.Add(type);
            data.Add(modifiers);

            prevLine = line;
            prevStart = start;
            lastLine = line;
            lastEnd = start + length;
        }

        int[] encoded = [.. data];
        perDoc[cacheKey] = encoded;
        return encoded;
    }

    private static TextSpan ComputeSpan(SourceText text, int? startLine, int? endLine)
    {
        if (startLine is null && endLine is null)
            return new TextSpan(0, text.Length);

        var maxLine = text.Lines.Count - 1;
        var from = Math.Clamp(startLine ?? 0, 0, maxLine);
        var to = Math.Clamp(endLine ?? maxLine, from, maxLine);
        return TextSpan.FromBounds(text.Lines[from].Start, text.Lines[to].End);
    }

    private static void AppendSingleLineTokens(
        SourceText text,
        TextSpan span,
        int tokenType,
        int modifiers,
        List<(int Line, int Start, int Length, int Type, int Modifiers)> output)
    {
        var lineSpan = text.Lines.GetLinePositionSpan(span);
        if (lineSpan.Start.Line == lineSpan.End.Line)
        {
            var len = lineSpan.End.Character - lineSpan.Start.Character;
            if (len > 0)
                output.Add((lineSpan.Start.Line, lineSpan.Start.Character, len, tokenType, modifiers));
            return;
        }

        for (var line = lineSpan.Start.Line; line <= lineSpan.End.Line; line++)
        {
            var textLine = text.Lines[line];
            var startCol = line == lineSpan.Start.Line ? lineSpan.Start.Character : 0;
            var endCol = line == lineSpan.End.Line ? lineSpan.End.Character : textLine.Span.Length;
            var len = endCol - startCol;
            if (len > 0)
                output.Add((line, startCol, len, tokenType, modifiers));
        }
    }

    private static bool TryMapClassification(string classification, out int tokenType, out int modifiers)
    {
        modifiers = 0;
        var mappedName = classification switch
        {
            ClassificationTypeNames.NamespaceName => "namespace",
            ClassificationTypeNames.ClassName or ClassificationTypeNames.RecordClassName => "class",
            ClassificationTypeNames.InterfaceName => "interface",
            ClassificationTypeNames.StructName or ClassificationTypeNames.RecordStructName => "struct",
            ClassificationTypeNames.EnumName => "enum",
            ClassificationTypeNames.EnumMemberName => "enumMember",
            ClassificationTypeNames.TypeParameterName => "typeParameter",
            ClassificationTypeNames.DelegateName => "delegate",
            ClassificationTypeNames.MethodName or ClassificationTypeNames.ExtensionMethodName => "method",
            ClassificationTypeNames.PropertyName or ClassificationTypeNames.EventName => "property",
            ClassificationTypeNames.FieldName => "field",
            ClassificationTypeNames.ConstantName => MapConstant(out modifiers),
            ClassificationTypeNames.LocalName or ClassificationTypeNames.LabelName => "variable",
            ClassificationTypeNames.ParameterName => "parameter",
            ClassificationTypeNames.Keyword => "keyword",
            ClassificationTypeNames.ControlKeyword => "controlKeyword",
            ClassificationTypeNames.StringLiteral or ClassificationTypeNames.VerbatimStringLiteral or ClassificationTypeNames.StringEscapeCharacter => "string",
            ClassificationTypeNames.NumericLiteral => "number",
            ClassificationTypeNames.Comment or ClassificationTypeNames.XmlDocCommentText or ClassificationTypeNames.XmlDocCommentName or ClassificationTypeNames.XmlDocCommentDelimiter => "comment",
            ClassificationTypeNames.Operator or ClassificationTypeNames.OperatorOverloaded => "operator",
            _ => null,
        };

        if (mappedName is null)
        {
            tokenType = -1;
            return false;
        }

        return TypeIndexByName.TryGetValue(mappedName, out tokenType);
    }

    private static string MapConstant(out int modifiers)
    {
        modifiers = ModifierReadonly | ModifierStatic;
        return "field";
    }

    private static FrozenDictionary<string, int> BuildTypeIndex()
    {
        var map = new Dictionary<string, int>(LspSemanticTokenLegend.TokenTypes.Length, StringComparer.Ordinal);
        for (var i = 0; i < LspSemanticTokenLegend.TokenTypes.Length; i++)
            map[LspSemanticTokenLegend.TokenTypes[i]] = i;
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
