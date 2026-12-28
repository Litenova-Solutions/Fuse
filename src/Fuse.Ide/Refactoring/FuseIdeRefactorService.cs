using System.Runtime.CompilerServices;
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
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Refactoring;

/// <summary>
///     Plans compiler-verified renames and quick-fix code actions as LSP <c>WorkspaceEdit</c> payloads
///     strictly in memory without ever mutating disk.
/// </summary>
internal sealed class FuseIdeRefactorService
{
    private readonly ICodeRefactorer _refactorer;
    private readonly WorkspaceEditPlanConverter _planConverter;
    private readonly LspRangeMapper _rangeMapper;
    private readonly ConditionalWeakTable<Document, StrongBox<TextSpan[]>> _unusedUsingSpansCache = new();

    public FuseIdeRefactorService(LspRangeMapper rangeMapper)
        : this(new CodeRefactorer(), new WorkspaceEditPlanConverter(), rangeMapper)
    {
    }

    public FuseIdeRefactorService(
        ICodeRefactorer refactorer,
        WorkspaceEditPlanConverter planConverter,
        LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(refactorer);
        ArgumentNullException.ThrowIfNull(planConverter);
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _refactorer = refactorer;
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

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null || model is null || text.Lines.Count == 0)
            return [];

        var maxLine = text.Lines.Count - 1;
        var startLine = Math.Clamp(range.StartLine, 0, maxLine);
        var endLine = Math.Clamp(range.EndLine, startLine, maxLine);
        var rangeSpan = TextSpan.FromBounds(text.Lines[startLine].Start, text.Lines[endLine].End);

        var runMissingUsing = false;
        var runTypo = false;
        var runAsync = false;
        var runInterfaceStub = false;
        var runUnusedUsing = false;

        foreach (var diag in model.GetDiagnostics(rangeSpan, cancellationToken))
        {
            if (diag.IsSuppressed)
                continue;
            switch (diag.Id)
            {
                case "CS0246" or "CS0103" or "CS0234" or "CS0305" or "CS0308":
                    runMissingUsing = true;
                    runTypo = true;
                    break;
                case "CS1061" or "CS0117":
                    runMissingUsing = true;
                    runTypo = true;
                    break;
                case "CS4032" or "CS4033" or "CS1998" or "CS0161":
                    runAsync = true;
                    break;
                case "CS0535" or "CS0534" or "CS0738":
                    runInterfaceStub = true;
                    break;
                case "CS8019" or "IDE0005":
                    runUnusedUsing = true;
                    break;
            }
        }

        // Roslyn omits CS8019 when GetDiagnostics is called with a narrow filterSpan; only when the
        // cursor actually sits on a using directive, check the cached per-Document CS8019 span list.
        if (!runUnusedUsing && syntaxRoot is CompilationUnitSyntax cu && IntersectsAnyUsing(cu, rangeSpan))
        {
            var unusedSpans = GetUnusedUsingSpans(document, model, cancellationToken);
            foreach (var span in unusedSpans)
            {
                if (span.IntersectsWith(rangeSpan))
                {
                    runUnusedUsing = true;
                    break;
                }
            }
        }

        // Fast path: Zed queries textDocument/codeAction on every cursor move. Only invoke fixers
        // when a fixable diagnostic actually intersects the requested range.
        if (!runMissingUsing && !runTypo && !runAsync && !runInterfaceStub && !runUnusedUsing)
            return [];

        var working = solution;
        RepoPath[] targets = [path];
        if (runMissingUsing)
            working = (await MissingUsingFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false)).Solution;
        if (runTypo)
            working = (await TypoMemberFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false)).Solution;
        if (runAsync)
            working = (await AsyncSignatureFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false)).Solution;
        if (runInterfaceStub)
            working = (await InterfaceStubFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false)).Solution;
        if (runUnusedUsing)
            working = (await UnusedUsingFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false)).Solution;

        var afterDoc = working.GetDocument(document.Id);
        if (afterDoc is null)
            return [];
        var beforeText = text.ToString();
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

    private TextSpan[] GetUnusedUsingSpans(Document document, SemanticModel model, CancellationToken cancellationToken)
    {
        if (_unusedUsingSpansCache.TryGetValue(document, out var cached) && cached.Value is { } existing)
            return existing;

        List<TextSpan>? spans = null;
        if (model.Compilation.Options.SpecificDiagnosticOptions.TryGetValue("CS8019", out var report)
            && report == ReportDiagnostic.Suppress)
        {
            // CS8019 explicitly suppressed by compiler options: allow fixer probe on using lines.
            if (model.SyntaxTree.GetRoot(cancellationToken) is CompilationUnitSyntax cu)
            {
                spans = new List<TextSpan>(cu.Usings.Count);
                foreach (var u in cu.Usings)
                    spans.Add(u.Span);
            }
        }
        else
        {
            foreach (var diag in model.GetDiagnostics(span: null, cancellationToken))
            {
                if (diag.Id is "CS8019" or "IDE0005")
                {
                    spans ??= [];
                    spans.Add(diag.Location.SourceSpan);
                }
            }
        }

        var result = spans is { Count: > 0 } ? [.. spans] : Array.Empty<TextSpan>();
        _unusedUsingSpansCache.AddOrUpdate(document, new StrongBox<TextSpan[]>(result));
        return result;
    }

    private static bool IntersectsAnyUsing(CompilationUnitSyntax cu, TextSpan rangeSpan)
    {
        foreach (var usingDirective in cu.Usings)
        {
            if (usingDirective.Span.IntersectsWith(rangeSpan))
                return true;
        }

        return false;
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
