using Fuse.Ide.Support;
using Fuse.Navigation.Resolution;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
using Fuse.Refactor;
using Fuse.Refactor.AutoFix;
using Fuse.Refactoring.Abstractions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Ide.Refactoring;

/// <summary>
///     Plans compiler-verified renames and quick-fix code actions as LSP <c>WorkspaceEdit</c> payloads
///     strictly in memory without ever mutating disk.
/// </summary>
internal sealed class FuseIdeRefactorService
{
    private readonly ICodeRefactorer _refactorer;
    private readonly AutoFixerRunner _quickFixRunner;
    private readonly WorkspaceEditPlanConverter _planConverter;
    private readonly LspRangeMapper _rangeMapper;

    public FuseIdeRefactorService(LspRangeMapper rangeMapper)
        : this(new CodeRefactorer(), new AutoFixerRunner(), new WorkspaceEditPlanConverter(), rangeMapper)
    {
    }

    public FuseIdeRefactorService(
        ICodeRefactorer refactorer,
        AutoFixerRunner quickFixRunner,
        WorkspaceEditPlanConverter planConverter,
        LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(refactorer);
        ArgumentNullException.ThrowIfNull(quickFixRunner);
        ArgumentNullException.ThrowIfNull(planConverter);
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _refactorer = refactorer;
        _quickFixRunner = quickFixRunner;
        _planConverter = planConverter;
        _rangeMapper = rangeMapper;
    }

    internal async Task<LspRenamePayload?> PlanRenameAsync(
        RepoRoot root,
        Solution solution,
        Document document,
        RepoPath path,
        int line,
        int character,
        string? newName,
        bool prepareOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);

        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
        if (resolved is null || !resolved.Symbol.Locations.Any(loc => loc.IsInSource))
            return null;

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null || line < 0 || line >= text.Lines.Count)
            return null;

        var clampedChar = Math.Clamp(character, 0, text.Lines[line].Span.Length);
        var token = syntaxRoot.FindToken(text.Lines[line].Start + clampedChar);
        if (!token.IsKind(SyntaxKind.IdentifierToken))
        {
            var prev = token.GetPreviousToken();
            if (prev.IsKind(SyntaxKind.IdentifierToken) && prev.Span.End == text.Lines[line].Start + clampedChar)
                token = prev;
        }

        if (!token.IsKind(SyntaxKind.IdentifierToken))
            return null;

        var prepareRange = _rangeMapper.FromSpan(text, token.Span);
        if (prepareOnly)
        {
            return new LspRenamePayload
            {
                PrepareRange = prepareRange,
                Placeholder = resolved.Symbol.Name,
                Edits = [],
            };
        }

        if (string.IsNullOrWhiteSpace(newName) || !SyntaxFacts.IsValidIdentifier(newName))
            return null;

        var plan = await _refactorer.PlanRenameAsync(solution, root, path, line, character, newName, cancellationToken).ConfigureAwait(false);
        return new LspRenamePayload
        {
            PrepareRange = prepareRange,
            Placeholder = resolved.Symbol.Name,
            Edits = ToFileEdits(plan),
        };
    }

    internal async Task<IReadOnlyList<LspCodeActionItem>> GetCodeActionsAsync(
        RepoRoot root,
        Solution solution,
        Document document,
        RepoPath path,
        LspRange range,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(range);

        var step = await _quickFixRunner.ApplyFixersAsync(solution, root, [path], cancellationToken).ConfigureAwait(false);
        var afterDoc = step.Solution.GetDocument(document.Id);
        if (afterDoc is null)
            return [];
        var beforeText = (await document.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();
        var afterText = (await afterDoc.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();
        if (string.Equals(beforeText, afterText, StringComparison.Ordinal))
            return [];

        var plan = _planConverter.FromTextChanges([(path, beforeText, afterText)]);
        var edits = ToFileEdits(plan);
        if (edits.Length == 0)
            return [];

        return
        [
            new LspCodeActionItem
            {
                Title = "Fuse Quick Fix: Apply deterministic C# fixes",
                Kind = "quickfix",
                Edits = edits,
            },
        ];
    }

    private static LspFileEdit[] ToFileEdits(WorkspaceEditPlan plan)
    {
        if (plan.Edits.Count == 0)
            return [];

        var files = new List<LspFileEdit>(plan.Edits.Count);
        foreach (var (filePath, replacements) in plan.Edits.OrderBy(kv => kv.Key.Relative, StringComparer.Ordinal))
        {
            if (replacements.Count == 0)
                continue;
            files.Add(new LspFileEdit
            {
                FilePath = filePath.Absolute,
                Edits = replacements.Select(r => new LspTextEdit
                {
                    Range = new LspRange
                    {
                        StartLine = r.StartLine,
                        StartCharacter = r.StartCharacter,
                        EndLine = r.EndLine,
                        EndCharacter = r.EndCharacter,
                    },
                    NewText = r.NewText,
                }).ToArray(),
            });
        }

        return [.. files];
    }
}
