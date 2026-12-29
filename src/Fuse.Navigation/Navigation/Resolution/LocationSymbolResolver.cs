using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation.Resolution;

/// <summary>Resolves the symbol named at one 1-based location in a loaded <see cref="Solution"/> through its semantic model.</summary>
internal sealed class LocationSymbolResolver
{
    /// <summary>Creates a location symbol resolver. Resolving is stateless, so one value serves every request.</summary>
    public LocationSymbolResolver()
    {
    }

    /// <summary>Resolves the symbol at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>, or null when no symbol is there.</summary>
    internal static async Task<ResolvedLocationSymbol?> ResolveAsync(Solution solution, RepoPath path, int line, int column, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        if (line < 1 || column < 1)
            return null;
        foreach (var document in DocumentsForPath(solution, path))
        {
            var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            if (line > text.Lines.Count)
                continue;
            var targetLine = text.Lines[line - 1];
            if (column > targetLine.Span.Length + 1)
                continue;
            var position = targetLine.Start + column - 1;
            var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (syntaxRoot is null)
                continue;
            var token = syntaxRoot.FindToken(position);
            if (token.RawKind == 0)
                continue;
            var identifier = NearestIdentifier(token, position);
            var targetToken = identifier.IsKind(SyntaxKind.IdentifierToken)
                ? identifier
                : (token.Parent is PredefinedTypeSyntax && position >= token.SpanStart && position <= token.Span.End ? token : default);
            if (targetToken.RawKind == 0)
                continue;
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (model is null)
                continue;
            var symbol = DeclaredOrReferenced(model, targetToken, cancellationToken);
            if (symbol is null || symbol.Kind == SymbolKind.ErrorType)
                continue;
            if (symbol is IAliasSymbol alias && alias.Target is { } aliasTarget)
                symbol = aliasTarget;
            return new ResolvedLocationSymbol(symbol, document);
        }

        return null;
    }

    /// <summary>The documents of <paramref name="solution"/> whose file is <paramref name="path"/>, ordered by project name.</summary>
    private static List<Document> DocumentsForPath(Solution solution, RepoPath path)
    {
        var documents = new List<Document>();
        var direct = solution.GetDocumentIdsWithFilePath(path.Absolute);
        if (!direct.IsEmpty)
        {
            foreach (var id in direct)
            {
                if (solution.GetDocument(id) is { } doc && doc.Project.Language == LanguageNames.CSharp)
                    documents.Add(doc);
            }
        }
        else
        {
            foreach (var project in solution.Projects)
            {
                if (project.Language != LanguageNames.CSharp)
                    continue;
                foreach (var document in project.Documents)
                {
                    if (document.FilePath is not null && path.Matches(document.FilePath))
                        documents.Add(document);
                }
            }
        }

        documents.Sort((left, right) => string.Compare(left.Project.Name, right.Project.Name, StringComparison.Ordinal));
        return documents;
    }

    /// <summary>The identifier token at <paramref name="position"/>, or the nearest one within one character.</summary>
    private static SyntaxToken NearestIdentifier(SyntaxToken token, int position)
    {
        if (token.IsKind(SyntaxKind.IdentifierToken) && position >= token.SpanStart && position <= token.Span.End)
            return token;

        SyntaxToken? best = null;
        var bestDistance = int.MaxValue;
        CheckNeighbor(token.GetPreviousToken(), position, ref best, ref bestDistance);
        CheckNeighbor(token.GetNextToken(), position, ref best, ref bestDistance);
        return best ?? default;
    }

    private static void CheckNeighbor(SyntaxToken neighbor, int position, ref SyntaxToken? best, ref int bestDistance)
    {
        if (!neighbor.IsKind(SyntaxKind.IdentifierToken))
            return;
        var distance = neighbor.Span.Contains(position)
            ? 0
            : Math.Min(Math.Abs(neighbor.SpanStart - position), Math.Abs(neighbor.Span.End - position));
        if (distance <= 1 && distance < bestDistance)
        {
            best = neighbor;
            bestDistance = distance;
        }
    }

    /// <summary>The symbol an identifier declares, or the symbol its name refers to.</summary>
    private static ISymbol? DeclaredOrReferenced(SemanticModel model, SyntaxToken identifier, CancellationToken cancellationToken)
    {
        var node = identifier.Parent;
        if (node is null)
            return null;
        var declared = model.GetDeclaredSymbol(node, cancellationToken);
        if (declared is not null)
            return declared;
        var info = model.GetSymbolInfo(node, cancellationToken);
        if (info.Symbol is not null)
            return info.Symbol;
        if (!info.CandidateSymbols.IsEmpty)
            return info.CandidateSymbols[0];
        if (node is TypeSyntax typeSyntax && model.GetTypeInfo(typeSyntax, cancellationToken).Type is { } resolvedType)
            return resolvedType;
        if (node.Parent is BaseNamespaceDeclarationSyntax ns && ns.Name.Span.Contains(identifier.Span))
            return model.GetDeclaredSymbol(ns, cancellationToken);
        return null;
    }
}
