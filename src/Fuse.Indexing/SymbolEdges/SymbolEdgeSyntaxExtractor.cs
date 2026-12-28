using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Workspace.Indexing;

/// <summary>Extracts syntax-only fallback nodes and edges from one parsed document without a semantic model.</summary>
internal static class SymbolEdgeSyntaxExtractor
{
    /// <summary>Extracts the syntax-only entry for one document from its parsed root.</summary>
    /// <param name="repoPath">The document, by its repository path.</param>
    /// <param name="projectName">Owning project name recorded on every node.</param>
    /// <param name="length">The file length the entry was scanned from.</param>
    /// <param name="writtenTicks">The file write time the entry was scanned from.</param>
    /// <param name="checksum">The text checksum the entry was scanned from.</param>
    /// <param name="root">The parsed syntax root of the document.</param>
    internal static SymbolEdgeDocumentEntry ExtractSyntaxOnly(
        RepoPath repoPath,
        string projectName,
        long length,
        long writtenTicks,
        string checksum,
        SyntaxNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var nodes = new List<IndexedNode>();
        var edges = new List<IndexedEdge>();
        var relPath = repoPath.Relative;

        foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var typeName = QualifiedSyntaxName(typeDecl);
            var typeId = "S:" + typeName;
            var typeSpan = typeDecl.Identifier.GetLocation().GetLineSpan();
            var kindLabel = typeDecl is TypeDeclarationSyntax td ? td.Keyword.ValueText : "enum";
            nodes.Add(new IndexedNode(
                typeId,
                typeName,
                typeDecl.Identifier.ValueText,
                kindLabel,
                projectName,
                relPath,
                typeSpan.StartLinePosition.Line + 1,
                typeSpan.StartLinePosition.Character + 1));

            if (typeDecl.BaseList is not null)
            {
                foreach (var baseType in typeDecl.BaseList.Types)
                {
                    var baseName = baseType.Type.ToString().Trim();
                    var baseSpan = baseType.GetLocation().GetLineSpan();
                    edges.Add(new IndexedEdge(
                        "S:" + baseName,
                        typeId,
                        SymbolEdgeKind.Implementation,
                        relPath,
                        baseSpan.StartLinePosition.Line + 1,
                        baseSpan.StartLinePosition.Character + 1,
                        IsSemantic: false));
                }
            }

            foreach (var method in typeDecl.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var methodName = $"{typeName}.{method.Identifier.ValueText}";
                var methodId = "S:" + methodName;
                var mSpan = method.Identifier.GetLocation().GetLineSpan();
                nodes.Add(new IndexedNode(
                    methodId,
                    methodName,
                    method.Identifier.ValueText,
                    "method",
                    projectName,
                    relPath,
                    mSpan.StartLinePosition.Line + 1,
                    mSpan.StartLinePosition.Character + 1));

                foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var targetName = invocation.Expression switch
                    {
                        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        _ => null,
                    };
                    if (string.IsNullOrEmpty(targetName))
                        continue;
                    var invSpan = invocation.GetLocation().GetLineSpan();
                    edges.Add(new IndexedEdge(
                        methodId,
                        "S:" + targetName,
                        SymbolEdgeKind.Call,
                        relPath,
                        invSpan.StartLinePosition.Line + 1,
                        invSpan.StartLinePosition.Character + 1,
                        IsSemantic: false));
                }
            }
        }

        return new SymbolEdgeDocumentEntry(repoPath, projectName, length, writtenTicks, checksum, IsSemantic: false, [.. nodes], [.. edges]);
    }

    private static string QualifiedSyntaxName(BaseTypeDeclarationSyntax typeDecl)
    {
        var parts = new Stack<string>();
        parts.Push(typeDecl.Identifier.ValueText);
        for (var current = typeDecl.Parent; current is not null; current = current.Parent)
        {
            if (current is BaseTypeDeclarationSyntax parentType)
                parts.Push(parentType.Identifier.ValueText);
            else if (current is BaseNamespaceDeclarationSyntax ns)
                parts.Push(ns.Name.ToString());
        }

        return string.Join('.', parts);
    }
}
