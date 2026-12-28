using System.Globalization;
using Fuse.Contracts.Abstractions;
using Fuse.Ide.Support;
using Fuse.Navigation;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Ide.Navigation;

/// <summary>
///     Emits Code Lenses above C# types, interfaces, methods, and ASP.NET Core endpoints
///     reporting implementation counts, semantic reference counts, and cross-stack frontend caller counts.
/// </summary>
internal sealed class FuseCodeLensProvider
{
    private const int MaxDeclarationsPerFile = 64;

    private readonly LspRangeMapper _rangeMapper;

    public FuseCodeLensProvider(LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _rangeMapper = rangeMapper;
    }

    internal async Task<IReadOnlyList<LspCodeLensItem>> GetLensesAsync(
        RepoRoot root,
        Solution solution,
        Document document,
        RepoPath? path,
        IContractGraph? contractGraph,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);

        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null || model is null)
            return [];

        var owningProjectId = document.Project.Id;
        var scopeProjectIds = solution.Projects
            .Where(p => p.Id == owningProjectId || p.ProjectReferences.Any(pr => pr.ProjectId == owningProjectId))
            .Select(p => p.Id)
            .ToHashSet();
        var declarations = syntaxRoot.DescendantNodes()
            .Where(static node => node is TypeDeclarationSyntax or EnumDeclarationSyntax or MethodDeclarationSyntax)
            .Take(MaxDeclarationsPerFile)
            .ToList();

        var lenses = new List<LspCodeLensItem>(declarations.Count);
        foreach (var decl in declarations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (model.GetDeclaredSymbol(decl, cancellationToken) is not { } symbol)
                continue;

            var identifierToken = decl switch
            {
                TypeDeclarationSyntax typeDecl => typeDecl.Identifier,
                EnumDeclarationSyntax enumDecl => enumDecl.Identifier,
                MethodDeclarationSyntax methodDecl => methodDecl.Identifier,
                _ => default,
            };
            if (identifierToken.Span.IsEmpty)
                continue;

            var range = _rangeMapper.FromSpan(text, identifierToken.Span);
            var (_, refCount) = await WorkingReferenceFinder.FindReferencesCappedAsync(
                solution,
                symbol,
                scopeProjectIds,
                tokenIndex,
                maxHits: 1,
                cancellationToken).ConfigureAwait(false);

            var parts = new List<string>(3);
            if (CanHaveImplementations(symbol))
            {
                var impls = await WorkingReferenceFinder.FindImplementationsAsync(solution, symbol, scopeProjectIds, cancellationToken).ConfigureAwait(false);
                if (impls.Count > 0)
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"{impls.Count} {(impls.Count == 1 ? "implementation" : "implementations")}"));
            }

            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{refCount} {(refCount == 1 ? "reference" : "references")}"));

            if (contractGraph is not null && path is { } repoPath)
            {
                var oneBasedLine = range.StartLine + 1;
                var frontendCallers = contractGraph.FindFrontendConsumersForBackendFile(repoPath, oneBasedLine);
                if (frontendCallers.Count > 0)
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"{frontendCallers.Count} {(frontendCallers.Count == 1 ? "frontend caller" : "frontend callers")}"));
            }

            lenses.Add(new LspCodeLensItem
            {
                Range = range,
                Title = string.Join(" | ", parts),
            });
        }

        return lenses;
    }

    private static bool CanHaveImplementations(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Interface } => true,
        INamedTypeSymbol { IsAbstract: true } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: false } => true,
        IMethodSymbol { IsAbstract: true } or IMethodSymbol { IsVirtual: true } or IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } => true,
        _ => false,
    };
}
