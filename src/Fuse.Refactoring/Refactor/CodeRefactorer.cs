using Fuse.Paths;
using Fuse.Refactoring.Abstractions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Rename;
namespace Fuse.Refactor;

/// <summary>Plans a verified symbol rename as an in-memory <see cref="WorkspaceEditPlan"/> with Roslyn <c>Renamer</c>.</summary>
internal sealed class CodeRefactorer : ICodeRefactorer
{
    private readonly WorkspaceEditPlanConverter _converter = new();

    /// <summary>Plans a verified rename of the symbol at the position, without writing disk.</summary>
    /// <param name="solution">The solution to plan against; it is never written to disk.</param>
    /// <param name="root">The repository owning <paramref name="path"/>, for canonical result paths.</param>
    /// <param name="path">The file holding the symbol to rename.</param>
    /// <param name="line">0-based line of the symbol.</param>
    /// <param name="column">0-based column of the symbol.</param>
    /// <param name="newName">The new identifier for the symbol.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The rename plan, or an empty plan when no symbol sits at the position.</returns>
    /// <exception cref="ArgumentException">The new name is not a valid C# identifier.</exception>
    public async Task<WorkspaceEditPlan> PlanRenameAsync(
        Solution solution,
        RepoRoot root,
        RepoPath path,
        int line,
        int column,
        string newName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        if (!SyntaxFacts.IsValidIdentifier(newName))
            throw new ArgumentException("'" + newName + "' is not a valid C# identifier.", nameof(newName));
        var empty = new WorkspaceEditPlan { Edits = new Dictionary<RepoPath, IReadOnlyList<TextReplacement>>() };
        var ids = solution.GetDocumentIdsWithFilePath(path.Absolute);
        if (ids.Length == 0)
            return empty;
        var document = solution.GetDocument(ids[0]);
        if (document is null)
            return empty;
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (line < 0 || line >= text.Lines.Count || column < 0 || column > text.Lines[line].Span.Length)
            return empty;
        var offset = text.Lines[line].Start + column;
        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null || model is null)
            return empty;
        var node = syntaxRoot.FindToken(offset).Parent;
        if (node is null)
            return empty;
        var symbol = model.GetSymbolInfo(node, cancellationToken).Symbol ?? model.GetDeclaredSymbol(node, cancellationToken);
        if (symbol is null)
            return empty;
        var options = new SymbolRenameOptions(
            RenameOverloads: true,
            RenameInStrings: false,
            RenameInComments: false,
            RenameFile: false);
        var renamed = await Renamer.RenameSymbolAsync(solution, symbol, options, newName, cancellationToken).ConfigureAwait(false);
        var changes = new List<(RepoPath Path, string Before, string After)>();
        foreach (var projectChanges in renamed.GetChanges(solution).GetProjectChanges())
        {
            foreach (var docId in projectChanges.GetChangedDocuments())
            {
                var beforeDoc = solution.GetDocument(docId);
                var afterDoc = renamed.GetDocument(docId);
                if (beforeDoc?.FilePath is null || afterDoc is null)
                    continue;
                var before = (await beforeDoc.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();
                var after = (await afterDoc.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();
                if (!string.Equals(before, after, StringComparison.Ordinal))
                    changes.Add((root.PathOf(beforeDoc.FilePath), before, after));
            }
        }

        return _converter.FromTextChanges(changes);
    }
}
