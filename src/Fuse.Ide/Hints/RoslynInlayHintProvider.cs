using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Fuse.Protocol.Lsp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Hints;

/// <summary>
///     Emits LSP 3.17 inline inlay hints for inferred <c>var</c> types, lambda parameter types,
///     and non-obvious argument parameter names within a requested 0-based line range.
/// </summary>
internal sealed class RoslynInlayHintProvider
{
    private const int TypeHintKind = 1;
    private const int ParameterHintKind = 2;

    private readonly ConditionalWeakTable<Document, ConcurrentDictionary<(int Start, int End), IReadOnlyList<LspInlayHintItem>>> _cache = new();

    internal async Task<IReadOnlyList<LspInlayHintItem>> GetHintsAsync(
        Document document,
        int startLine,
        int endLine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var perDoc = _cache.GetOrCreateValue(document);
        var key = (startLine, endLine);
        if (perDoc.TryGetValue(key, out var cached))
            return cached;

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (text.Lines.Count == 0)
            return [];

        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null || model is null)
            return [];

        var maxLine = text.Lines.Count - 1;
        var from = Math.Clamp(startLine, 0, maxLine);
        var to = Math.Clamp(endLine, from, maxLine);
        var window = TextSpan.FromBounds(text.Lines[from].Start, text.Lines[to].End);

        var hints = new List<LspInlayHintItem>();
        foreach (var node in syntaxRoot.DescendantNodes(span: window))
        {
            if (!window.IntersectsWith(node.Span))
                continue;

            switch (node)
            {
                case VariableDeclarationSyntax varDecl when varDecl.Type.IsVar:
                    CollectVarHints(varDecl, model, text, window, hints, cancellationToken);
                    break;
                case ForEachStatementSyntax forEach when forEach.Type.IsVar:
                    CollectForEachHint(forEach, model, text, window, hints, cancellationToken);
                    break;
                case DeclarationExpressionSyntax declExpr when declExpr.Type.IsVar:
                    CollectDeclarationExpressionHint(declExpr, model, text, window, hints, cancellationToken);
                    break;
                case ParameterSyntax parameter when parameter.Type is null
                    && (parameter.Parent is SimpleLambdaExpressionSyntax || parameter.Parent?.Parent is ParenthesizedLambdaExpressionSyntax):
                    CollectLambdaParameterHint(parameter, model, text, window, hints, cancellationToken);
                    break;
                case ArgumentSyntax argument when argument.NameColon is null:
                    CollectArgumentParameterHint(argument, model, text, window, hints, cancellationToken);
                    break;
            }
        }

        hints.Sort(static (left, right) =>
        {
            var lineCmp = left.Line.CompareTo(right.Line);
            return lineCmp != 0 ? lineCmp : left.Character.CompareTo(right.Character);
        });
        perDoc[key] = hints;
        return hints;
    }

    private static void CollectVarHints(
        VariableDeclarationSyntax varDecl,
        SemanticModel model,
        SourceText text,
        TextSpan window,
        List<LspInlayHintItem> hints,
        CancellationToken cancellationToken)
    {
        foreach (var variable in varDecl.Variables)
        {
            if (!window.Contains(variable.Identifier.SpanStart))
                continue;
            if (variable.Initializer?.Value is ObjectCreationExpressionSyntax or ArrayCreationExpressionSyntax)
                continue;
            if (model.GetDeclaredSymbol(variable, cancellationToken) is not ILocalSymbol local)
                continue;
            if (local.Type.TypeKind == TypeKind.Error)
                continue;

            var inferredType = variable.Initializer?.Value is { } initExpr
                ? model.GetTypeInfo(initExpr, cancellationToken).Type ?? local.Type
                : local.Type;
            if (inferredType.TypeKind == TypeKind.Error)
                continue;

            var typeName = inferredType.ToMinimalDisplayString(model, variable.Identifier.SpanStart);
            var pos = text.Lines.GetLinePosition(variable.Identifier.Span.End);
            hints.Add(new LspInlayHintItem
            {
                Line = pos.Line,
                Character = pos.Character,
                Label = ": " + typeName,
                Kind = TypeHintKind,
                PaddingLeft = false,
                PaddingRight = false,
            });
        }
    }

    private static void CollectForEachHint(
        ForEachStatementSyntax forEach,
        SemanticModel model,
        SourceText text,
        TextSpan window,
        List<LspInlayHintItem> hints,
        CancellationToken cancellationToken)
    {
        if (!window.Contains(forEach.Identifier.SpanStart))
            return;
        var info = model.GetForEachStatementInfo(forEach);
        if (info.ElementType is null || info.ElementType.TypeKind == TypeKind.Error)
            return;

        var typeName = info.ElementType.ToMinimalDisplayString(model, forEach.Identifier.SpanStart);
        var pos = text.Lines.GetLinePosition(forEach.Identifier.Span.End);
        hints.Add(new LspInlayHintItem
        {
            Line = pos.Line,
            Character = pos.Character,
            Label = ": " + typeName,
            Kind = TypeHintKind,
            PaddingLeft = false,
            PaddingRight = false,
        });
    }

    private static void CollectDeclarationExpressionHint(
        DeclarationExpressionSyntax declExpr,
        SemanticModel model,
        SourceText text,
        TextSpan window,
        List<LspInlayHintItem> hints,
        CancellationToken cancellationToken)
    {
        if (declExpr.Designation is not SingleVariableDesignationSyntax single)
            return;
        if (!window.Contains(single.Identifier.SpanStart))
            return;
        if (model.GetDeclaredSymbol(single, cancellationToken) is not ILocalSymbol local || local.Type.TypeKind == TypeKind.Error)
            return;

        var typeName = local.Type.ToMinimalDisplayString(model, single.Identifier.SpanStart);
        var pos = text.Lines.GetLinePosition(single.Identifier.Span.End);
        hints.Add(new LspInlayHintItem
        {
            Line = pos.Line,
            Character = pos.Character,
            Label = ": " + typeName,
            Kind = TypeHintKind,
            PaddingLeft = false,
            PaddingRight = false,
        });
    }

    private static void CollectLambdaParameterHint(
        ParameterSyntax parameter,
        SemanticModel model,
        SourceText text,
        TextSpan window,
        List<LspInlayHintItem> hints,
        CancellationToken cancellationToken)
    {
        if (!window.Contains(parameter.Identifier.SpanStart))
            return;
        if (model.GetDeclaredSymbol(parameter, cancellationToken) is not IParameterSymbol symbol || symbol.Type.TypeKind == TypeKind.Error)
            return;

        var typeName = symbol.Type.ToMinimalDisplayString(model, parameter.Identifier.SpanStart);
        var pos = text.Lines.GetLinePosition(parameter.Identifier.Span.End);
        hints.Add(new LspInlayHintItem
        {
            Line = pos.Line,
            Character = pos.Character,
            Label = ": " + typeName,
            Kind = TypeHintKind,
            PaddingLeft = false,
            PaddingRight = false,
        });
    }

    private static void CollectArgumentParameterHint(
        ArgumentSyntax argument,
        SemanticModel model,
        SourceText text,
        TextSpan window,
        List<LspInlayHintItem> hints,
        CancellationToken cancellationToken)
    {
        if (!window.Contains(argument.Expression.SpanStart))
            return;
        if (argument.Parent is not BaseArgumentListSyntax argList || argList.Parent is null)
            return;

        var index = argList.Arguments.IndexOf(argument);
        if (index < 0)
            return;

        var targetSymbol = model.GetSymbolInfo(argList.Parent, cancellationToken).Symbol;
        var parameters = targetSymbol switch
        {
            IMethodSymbol method => method.Parameters,
            IPropertySymbol property => property.Parameters,
            _ => default,
        };
        if (parameters.IsDefaultOrEmpty || index >= parameters.Length)
            return;

        var param = parameters[index];
        if (string.IsNullOrWhiteSpace(param.Name) || param.IsParams)
            return;

        // Skip obvious hints where the argument expression already names the parameter.
        if (IsObviousArgument(argument.Expression, param.Name))
            return;

        // For single-argument calls, only hint literals/nulls/booleans so reviews stay uncluttered.
        if (argList.Arguments.Count == 1 && !IsLiteralLike(argument.Expression))
            return;

        var pos = text.Lines.GetLinePosition(argument.SpanStart);
        hints.Add(new LspInlayHintItem
        {
            Line = pos.Line,
            Character = pos.Character,
            Label = param.Name + ":",
            Kind = ParameterHintKind,
            PaddingLeft = false,
            PaddingRight = true,
        });
    }

    private static bool IsObviousArgument(ExpressionSyntax expression, string parameterName)
    {
        var candidate = expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            _ => null,
        };
        if (candidate is null)
            return false;
        var trimmed = candidate.TrimStart('_');
        return string.Equals(trimmed, parameterName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLiteralLike(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax => true,
        PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax } => true,
        DefaultExpressionSyntax => true,
        _ => false,
    };
}
