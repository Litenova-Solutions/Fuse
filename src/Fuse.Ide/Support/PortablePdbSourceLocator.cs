using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Fuse.Protocol.Lsp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Support;

/// <summary>
///     Resolves metadata symbols defined in local compiled assemblies (such as sibling-repository projects bound as
///     <see cref="PortableExecutableReference"/> by <c>BlueprintWorkspace</c>) directly back to their real on-disk
///     C# source files via companion Portable PDBs, avoiding unnecessary ILSpy decompilation.
/// </summary>
internal static class PortablePdbSourceLocator
{
    private const int HiddenSequencePointLine = 0xFEEFEE;

    private static readonly ConcurrentDictionary<string, (long Ticks, string[] LocalDocuments)> PdbDocCache = new(StringComparer.OrdinalIgnoreCase);

    internal static LspLocation? TryResolve(ISymbol symbol, Compilation compilation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(compilation);

        var containingAssembly = symbol.ContainingAssembly;
        if (containingAssembly is null)
            return null;

        if (compilation.GetMetadataReference(containingAssembly) is not PortableExecutableReference { FilePath: { Length: > 0 } pePath }
            || !File.Exists(pePath))
        {
            return null;
        }

        var pdbPath = Path.ChangeExtension(pePath, ".pdb");
        if (string.IsNullOrEmpty(pdbPath) || !File.Exists(pdbPath))
            return null;

        var declaringType = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (declaringType is null)
            return null;

        try
        {
            using var peStream = new FileStream(pePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(peStream);
            if (!peReader.HasMetadata)
                return null;

            using var pdbStream = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pdbProvider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
            var peMetadata = peReader.GetMetadataReader();
            var pdbMetadata = pdbProvider.GetMetadataReader();

            var typeHandle = FindTypeDefinition(peMetadata, declaringType);
            if (!typeHandle.IsNil)
            {
                var typeDef = peMetadata.GetTypeDefinition(typeHandle);

                // For concrete methods or property accessors, locate the exact sequence point first.
                var targetMethod = symbol switch
                {
                    IMethodSymbol m => m,
                    IPropertySymbol p => p.GetMethod ?? p.SetMethod,
                    IEventSymbol e => e.AddMethod ?? e.RemoveMethod,
                    _ => null,
                };

                if (targetMethod is not null
                    && TryFindMethodSequencePoint(peMetadata, pdbMetadata, typeDef, targetMethod, out var methodFile, out var methodLine, out var methodCol)
                    && File.Exists(methodFile))
                {
                    var exact = TryFindExactSymbolSpan(methodFile, declaringType, symbol, cancellationToken);
                    if (exact is not null)
                        return exact;

                    var zeroLine = Math.Max(0, methodLine - 1);
                    var zeroCol = Math.Max(0, methodCol - 1);
                    return new LspLocation
                    {
                        FilePath = methodFile,
                        Range = new LspRange
                        {
                            StartLine = zeroLine,
                            StartCharacter = zeroCol,
                            EndLine = zeroLine,
                            EndCharacter = zeroCol + Math.Max(1, symbol.Name.Length),
                        },
                    };
                }

                // For types, fields, or abstract/interface members, find any method sequence point of the type to identify its file.
                foreach (var methodHandle in typeDef.GetMethods())
                {
                    if (TryReadFirstSequencePoint(pdbMetadata, methodHandle, out var docPath, out _, out _)
                        && File.Exists(docPath))
                    {
                        var located = TryFindExactSymbolSpan(docPath, declaringType, symbol, cancellationToken);
                        if (located is not null)
                            return located;
                    }
                }
            }

            // Fallback for interfaces, empty records, enums, or marker types with no method sequence points:
            // match against local existing documents recorded in the Portable PDB.
            var localDocs = GetLocalPdbDocuments(pdbPath, pdbMetadata);
            var preferredFileName = declaringType.Name + ".cs";
            foreach (var docPath in localDocs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(Path.GetFileName(docPath), preferredFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var located = TryFindExactSymbolSpan(docPath, declaringType, symbol, cancellationToken);
                if (located is not null)
                    return located;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }

        return null;
    }

    private static string[] GetLocalPdbDocuments(string pdbPath, MetadataReader pdbMetadata)
    {
        var ticks = File.GetLastWriteTimeUtc(pdbPath).Ticks;
        if (PdbDocCache.TryGetValue(pdbPath, out var cached) && cached.Ticks == ticks)
            return cached.LocalDocuments;

        var list = new List<string>();
        foreach (var docHandle in pdbMetadata.Documents)
        {
            var doc = pdbMetadata.GetDocument(docHandle);
            if (doc.Name.IsNil)
                continue;
            var path = pdbMetadata.GetString(doc.Name);
            if (!string.IsNullOrEmpty(path) && Path.IsPathRooted(path) && File.Exists(path))
                list.Add(path);
        }

        string[] result = [.. list];
        PdbDocCache[pdbPath] = (ticks, result);
        return result;
    }

    private static TypeDefinitionHandle FindTypeDefinition(MetadataReader peMetadata, INamedTypeSymbol targetType)
    {
        var chain = new List<string>();
        for (var current = targetType.OriginalDefinition; current is not null; current = current.ContainingType)
            chain.Add(current.MetadataName);
        chain.Reverse();

        var ns = targetType.ContainingNamespace is { IsGlobalNamespace: false } space
            ? space.ToDisplayString()
            : "";

        TypeDefinitionHandle currentHandle = default;
        foreach (var handle in peMetadata.TypeDefinitions)
        {
            var def = peMetadata.GetTypeDefinition(handle);
            if (def.IsNested)
                continue;
            if (peMetadata.StringComparer.Equals(def.Name, chain[0])
                && peMetadata.StringComparer.Equals(def.Namespace, ns))
            {
                currentHandle = handle;
                break;
            }
        }

        if (currentHandle.IsNil)
            return default;

        for (var i = 1; i < chain.Count; i++)
        {
            var outer = peMetadata.GetTypeDefinition(currentHandle);
            TypeDefinitionHandle nestedMatch = default;
            foreach (var nestedHandle in outer.GetNestedTypes())
            {
                var nested = peMetadata.GetTypeDefinition(nestedHandle);
                if (peMetadata.StringComparer.Equals(nested.Name, chain[i]))
                {
                    nestedMatch = nestedHandle;
                    break;
                }
            }

            if (nestedMatch.IsNil)
                return default;
            currentHandle = nestedMatch;
        }

        return currentHandle;
    }

    private static bool TryFindMethodSequencePoint(
        MetadataReader peMetadata,
        MetadataReader pdbMetadata,
        TypeDefinition typeDef,
        IMethodSymbol method,
        out string filePath,
        out int startLine,
        out int startCol)
    {
        filePath = "";
        startLine = 0;
        startCol = 0;

        var expectedName = method.MetadataName;
        var expectedParamCount = method.Parameters.Length;
        MethodDefinitionHandle fallbackMatch = default;

        foreach (var methodHandle in typeDef.GetMethods())
        {
            var def = peMetadata.GetMethodDefinition(methodHandle);
            if (!peMetadata.StringComparer.Equals(def.Name, expectedName))
                continue;

            var paramCount = def.GetParameters().Count;
            if (paramCount == expectedParamCount
                && TryReadFirstSequencePoint(pdbMetadata, methodHandle, out filePath, out startLine, out startCol))
            {
                return true;
            }

            if (fallbackMatch.IsNil)
                fallbackMatch = methodHandle;
        }

        if (!fallbackMatch.IsNil
            && TryReadFirstSequencePoint(pdbMetadata, fallbackMatch, out filePath, out startLine, out startCol))
        {
            return true;
        }

        return false;
    }

    private static bool TryReadFirstSequencePoint(
        MetadataReader pdbMetadata,
        MethodDefinitionHandle methodHandle,
        out string filePath,
        out int startLine,
        out int startCol)
    {
        filePath = "";
        startLine = 0;
        startCol = 0;

        var debugHandle = methodHandle.ToDebugInformationHandle();
        var rowNumber = MetadataTokens.GetRowNumber(debugHandle);
        if (rowNumber <= 0 || rowNumber > pdbMetadata.MethodDebugInformation.Count)
            return false;

        var debugInfo = pdbMetadata.GetMethodDebugInformation(debugHandle);
        if (debugInfo.SequencePointsBlob.IsNil)
            return false;

        foreach (var point in debugInfo.GetSequencePoints())
        {
            if (point.StartLine == HiddenSequencePointLine || point.Document.IsNil)
                continue;
            var doc = pdbMetadata.GetDocument(point.Document);
            if (doc.Name.IsNil)
                continue;
            filePath = pdbMetadata.GetString(doc.Name);
            startLine = point.StartLine;
            startCol = point.StartColumn;
            return !string.IsNullOrEmpty(filePath);
        }

        return false;
    }

    private static LspLocation? TryFindExactSymbolSpan(
        string filePath,
        INamedTypeSymbol declaringType,
        ISymbol symbol,
        CancellationToken cancellationToken)
    {
        var raw = File.ReadAllText(filePath, Encoding.UTF8);
        var sourceText = SourceText.From(raw, Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(sourceText, path: filePath, cancellationToken: cancellationToken);
        var root = tree.GetCompilationUnitRoot(cancellationToken);

        BaseTypeDeclarationSyntax? matchedType = null;
        foreach (var node in root.DescendantNodes())
        {
            if (node is BaseTypeDeclarationSyntax typeDecl
                && string.Equals(typeDecl.Identifier.ValueText, declaringType.Name, StringComparison.Ordinal))
            {
                var arity = typeDecl is TypeDeclarationSyntax td ? td.TypeParameterList?.Parameters.Count ?? 0 : 0;
                if (arity == declaringType.Arity)
                {
                    matchedType = typeDecl;
                    break;
                }
            }
        }

        if (matchedType is null)
            return null;

        TextSpan span = matchedType.Identifier.Span;
        if (symbol is not INamedTypeSymbol && matchedType is TypeDeclarationSyntax container)
        {
            foreach (var member in container.Members)
            {
                var found = MatchMemberSpan(member, symbol);
                if (found is { } memberSpan)
                {
                    span = memberSpan;
                    break;
                }
            }
        }
        else if (symbol is IFieldSymbol enumMember && matchedType is EnumDeclarationSyntax enumDecl)
        {
            foreach (var member in enumDecl.Members)
            {
                if (string.Equals(member.Identifier.ValueText, enumMember.Name, StringComparison.Ordinal))
                {
                    span = member.Identifier.Span;
                    break;
                }
            }
        }

        var lineSpan = sourceText.Lines.GetLinePositionSpan(span);
        return new LspLocation
        {
            FilePath = filePath,
            Range = new LspRange
            {
                StartLine = lineSpan.Start.Line,
                StartCharacter = lineSpan.Start.Character,
                EndLine = lineSpan.End.Line,
                EndCharacter = lineSpan.End.Character,
            },
        };
    }

    private static TextSpan? MatchMemberSpan(MemberDeclarationSyntax member, ISymbol symbol) => member switch
    {
        MethodDeclarationSyntax m when symbol is IMethodSymbol ms
            && string.Equals(m.Identifier.ValueText, ms.Name, StringComparison.Ordinal)
            && m.ParameterList.Parameters.Count == ms.Parameters.Length
            => m.Identifier.Span,
        ConstructorDeclarationSyntax c when symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor
            && c.ParameterList.Parameters.Count == ctor.Parameters.Length
            => c.Identifier.Span,
        PropertyDeclarationSyntax p when symbol is IPropertySymbol ps
            && string.Equals(p.Identifier.ValueText, ps.Name, StringComparison.Ordinal)
            => p.Identifier.Span,
        EventDeclarationSyntax e when symbol is IEventSymbol es
            && string.Equals(e.Identifier.ValueText, es.Name, StringComparison.Ordinal)
            => e.Identifier.Span,
        FieldDeclarationSyntax f when symbol is IFieldSymbol fs
            => f.Declaration.Variables.FirstOrDefault(v => string.Equals(v.Identifier.ValueText, fs.Name, StringComparison.Ordinal))?.Identifier.Span,
        EventFieldDeclarationSyntax ef when symbol is IEventSymbol es
            => ef.Declaration.Variables.FirstOrDefault(v => string.Equals(v.Identifier.ValueText, es.Name, StringComparison.Ordinal))?.Identifier.Span,
        _ => null,
    };
}
