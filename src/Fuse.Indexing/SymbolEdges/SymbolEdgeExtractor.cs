using System.Security.Cryptography;
using System.Text;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Workspace.Indexing;

/// <summary>Extracts the nodes and edges of one document, with a semantic model when one is available.</summary>
internal sealed class SymbolEdgeExtractor
{
    private readonly Func<RepoPath, SymbolEdgeDocumentEntry?> _existingLookup;

    internal SymbolEdgeExtractor(Func<RepoPath, SymbolEdgeDocumentEntry?> existingLookup)
    {
        ArgumentNullException.ThrowIfNull(existingLookup);
        _existingLookup = existingLookup;
    }

    /// <summary>Returns the hex checksum of <paramref name="text"/> used to stamp extracted entries.</summary>
    /// <param name="text">The document text.</param>
    internal static string TextChecksum(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>Returns the length and write ticks of the file at <paramref name="absolutePath"/>, or (-1, 0) when unreadable.</summary>
    /// <param name="absolutePath">The absolute file path to stamp.</param>
    internal static (long Length, long WrittenTicks) ReadFileStamp(string absolutePath)
    {
        ArgumentNullException.ThrowIfNull(absolutePath);
        try
        {
            var info = new FileInfo(absolutePath);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (-1, 0);
        }
    }

    /// <summary>Extracts the entry for one Roslyn document, reusing the held entry when its checksum still matches.</summary>
    /// <param name="document">The document to extract.</param>
    /// <param name="repoPath">The document, by its repository path.</param>
    /// <param name="length">The file length the entry is scanned from.</param>
    /// <param name="writtenTicks">The file write time the entry is scanned from.</param>
    /// <param name="cancellationToken">Cancels semantic binding and scanning.</param>
    internal async Task<SymbolEdgeDocumentEntry?> ExtractDocumentEntryAsync(
        Document document,
        RepoPath repoPath,
        long length,
        long writtenTicks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var checksum = Convert.ToHexString(text.GetContentHash().AsSpan());
        var existing = _existingLookup(repoPath);
        if (existing is { IsSemantic: true }
            && string.Equals(existing.Checksum, checksum, StringComparison.Ordinal))
        {
            return existing with { Length = length, WrittenTicks = writtenTicks };
        }

        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null)
            return null;

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel is null)
            return SymbolEdgeSyntaxExtractor.ExtractSyntaxOnly(repoPath, document.Project.Name, length, writtenTicks, checksum, syntaxRoot);

        var nodes = new Dictionary<string, IndexedNode>(StringComparer.Ordinal);
        var edgeSet = new HashSet<(string From, string To, SymbolEdgeKind Kind, int Line, int Column)>();
        var edges = new List<IndexedEdge>();
        var projectName = document.Project.Name;
        var relPath = repoPath.Relative;

        void AddNode(ISymbol symbol, SyntaxNode? syntaxNode = null)
        {
            var id = SymbolEdgeIdentity.CanonicalIdOf(symbol);
            if (nodes.ContainsKey(id))
                return;
            var (line, col) = SymbolEdgeIdentity.LocationOf(symbol, syntaxNode);
            var display = SymbolEdgeIdentity.DisplayNameOf(symbol);
            nodes[id] = new IndexedNode(id, display, symbol.Name, SymbolEdgeIdentity.KindLabelOf(symbol), projectName, relPath, line, col);
        }

        void AddEdge(ISymbol fromSymbol, ISymbol toSymbol, SymbolEdgeKind kind, SyntaxNode site)
        {
            var fromId = SymbolEdgeIdentity.CanonicalIdOf(fromSymbol);
            var toId = SymbolEdgeIdentity.CanonicalIdOf(toSymbol);
            if (string.Equals(fromId, toId, StringComparison.Ordinal))
                return;
            var span = site.GetLocation().GetLineSpan();
            var line = span.StartLinePosition.Line + 1;
            var col = span.StartLinePosition.Character + 1;
            if (edgeSet.Add((fromId, toId, kind, line, col)))
                edges.Add(new IndexedEdge(fromId, toId, kind, relPath, line, col, IsSemantic: true));
        }

        foreach (var typeDecl in syntaxRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (semanticModel.GetDeclaredSymbol(typeDecl, cancellationToken) is not INamedTypeSymbol typeSymbol)
                continue;
            AddNode(typeSymbol, typeDecl);

            foreach (var iface in typeSymbol.Interfaces)
            {
                AddEdge(iface, typeSymbol, SymbolEdgeKind.Implementation, typeDecl);
                AddEdge(typeSymbol, iface, SymbolEdgeKind.TypeReference, typeDecl);
            }

            if (typeSymbol.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
                AddEdge(typeSymbol, baseType, SymbolEdgeKind.TypeReference, typeDecl);

            foreach (var attrList in typeDecl.AttributeLists)
            {
                foreach (var attr in attrList.Attributes)
                {
                    if (semanticModel.GetSymbolInfo(attr, cancellationToken).Symbol is IMethodSymbol attrCtor)
                        AddEdge(typeSymbol, attrCtor.ContainingType, SymbolEdgeKind.Attribute, attr);
                }
            }

            // Map interface members implemented by this concrete type so forward call paths traverse interface boundaries.
            if (typeSymbol.TypeKind is TypeKind.Class or TypeKind.Struct)
            {
                foreach (var iface in typeSymbol.AllInterfaces)
                {
                    foreach (var ifaceMember in iface.GetMembers())
                    {
                        if (ifaceMember is not (IMethodSymbol or IPropertySymbol or IEventSymbol))
                            continue;
                        var impl = typeSymbol.FindImplementationForInterfaceMember(ifaceMember);
                        if (impl is not null && SymbolEqualityComparer.Default.Equals(impl.ContainingType, typeSymbol))
                        {
                            AddNode(impl);
                            AddEdge(ifaceMember, impl, SymbolEdgeKind.Implementation, typeDecl);
                        }
                    }
                }
            }
        }

        foreach (var memberDecl in syntaxRoot.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (memberDecl is BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax)
                continue;

            if (memberDecl is FieldDeclarationSyntax fieldDecl)
            {
                foreach (var variable in fieldDecl.Declaration.Variables)
                {
                    if (semanticModel.GetDeclaredSymbol(variable, cancellationToken) is not IFieldSymbol fieldSymbol)
                        continue;
                    AddNode(fieldSymbol, variable);
                    if (fieldSymbol.Type is INamedTypeSymbol fieldType && fieldType.SpecialType == SpecialType.None)
                        AddEdge(fieldSymbol, fieldType, SymbolEdgeKind.TypeReference, variable);
                    SymbolEdgeBodyScanner.ScanExecutableBody(variable.Initializer, fieldSymbol, semanticModel, AddEdge, cancellationToken);
                }

                continue;
            }

            var declared = semanticModel.GetDeclaredSymbol(memberDecl, cancellationToken);
            if (declared is null)
                continue;
            AddNode(declared, memberDecl);

            if (declared is IMethodSymbol methodSymbol)
            {
                if (methodSymbol.OverriddenMethod is { } overriddenMethod)
                    AddEdge(overriddenMethod, methodSymbol, SymbolEdgeKind.Override, memberDecl);
                foreach (var explicitImpl in methodSymbol.ExplicitInterfaceImplementations)
                    AddEdge(explicitImpl, methodSymbol, SymbolEdgeKind.Implementation, memberDecl);
                if (methodSymbol.ReturnType is INamedTypeSymbol retType && retType.SpecialType == SpecialType.None)
                    AddEdge(methodSymbol, retType, SymbolEdgeKind.TypeReference, memberDecl);
                foreach (var param in methodSymbol.Parameters)
                {
                    if (param.Type is INamedTypeSymbol paramType && paramType.SpecialType == SpecialType.None)
                        AddEdge(methodSymbol, paramType, SymbolEdgeKind.TypeReference, memberDecl);
                }
            }
            else if (declared is IPropertySymbol propSymbol)
            {
                if (propSymbol.OverriddenProperty is { } overriddenProp)
                    AddEdge(overriddenProp, propSymbol, SymbolEdgeKind.Override, memberDecl);
                foreach (var explicitImpl in propSymbol.ExplicitInterfaceImplementations)
                    AddEdge(explicitImpl, propSymbol, SymbolEdgeKind.Implementation, memberDecl);
                if (propSymbol.Type is INamedTypeSymbol propType && propType.SpecialType == SpecialType.None)
                    AddEdge(propSymbol, propType, SymbolEdgeKind.TypeReference, memberDecl);
            }

            foreach (var attrList in memberDecl.AttributeLists)
            {
                foreach (var attr in attrList.Attributes)
                {
                    if (semanticModel.GetSymbolInfo(attr, cancellationToken).Symbol is IMethodSymbol attrCtor)
                        AddEdge(declared, attrCtor.ContainingType, SymbolEdgeKind.Attribute, attr);
                }
            }

            SymbolEdgeBodyScanner.ScanExecutableBody(memberDecl, declared, semanticModel, AddEdge, cancellationToken);
        }

        return new SymbolEdgeDocumentEntry(repoPath, projectName, length, writtenTicks, checksum, IsSemantic: true, [.. nodes.Values], [.. edges]);
    }
}
