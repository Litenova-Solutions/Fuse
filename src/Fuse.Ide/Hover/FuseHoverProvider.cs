using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Fuse.Contracts.Abstractions;
using Fuse.Ide.Support;
using Fuse.Navigation;
using Fuse.Navigation.Resolution;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Ide.Hover;

/// <summary>
///     Builds rich Markdown hover cards for C# symbols: full signature, XML documentation,
///     owning project or assembly, implementation and reference counts, and cross-stack frontend consumer links.
/// </summary>
internal sealed class FuseHoverProvider
{
    private static readonly SymbolDisplayFormat HoverSignatureFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility
            | SymbolDisplayMemberOptions.IncludeModifiers
            | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeConstantValue,
        parameterOptions: SymbolDisplayParameterOptions.IncludeModifiers
            | SymbolDisplayParameterOptions.IncludeType
            | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeDefaultValue,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        localOptions: SymbolDisplayLocalOptions.IncludeType | SymbolDisplayLocalOptions.IncludeConstantValue,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeMemberKeyword | SymbolDisplayKindOptions.IncludeNamespaceKeyword,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    private readonly LspRangeMapper _rangeMapper;

    public FuseHoverProvider(LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _rangeMapper = rangeMapper;
    }

    internal async Task<LspHoverPayload?> GetHoverAsync(
        RepoRoot root,
        Solution solution,
        Document document,
        RepoPath path,
        int line,
        int character,
        IContractGraph? contractGraph,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);

        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
            return null;

        var symbol = resolved.Symbol;
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        LspRange? highlightRange = null;
        if (syntaxRoot is not null && line >= 0 && line < text.Lines.Count)
        {
            var clampedChar = Math.Clamp(character, 0, text.Lines[line].Span.Length);
            var token = syntaxRoot.FindToken(text.Lines[line].Start + clampedChar);
            if (!token.Span.IsEmpty)
                highlightRange = _rangeMapper.FromSpan(text, token.Span);
        }

        var builder = new StringBuilder();
        var signature = symbol.ToDisplayString(HoverSignatureFormat);
        builder.AppendLine("```csharp");
        builder.AppendLine(signature);
        builder.AppendLine("```");

        var xmlDocs = FormatXmlDocumentation(symbol.GetDocumentationCommentXml(expandIncludes: true, cancellationToken: cancellationToken));
        if (!string.IsNullOrWhiteSpace(xmlDocs))
        {
            builder.AppendLine();
            builder.AppendLine(xmlDocs);
        }

        var metaParts = new List<string>();
        var sourceLocation = symbol.Locations.FirstOrDefault(loc => loc.IsInSource && loc.SourceTree is not null);
        if (sourceLocation?.SourceTree is { } tree && solution.GetDocument(tree) is { } declaringDoc)
        {
            metaParts.Add("Project: `" + declaringDoc.Project.Name + "`");
        }
        else if (symbol.ContainingAssembly is { Name.Length: > 0 } assembly)
        {
            metaParts.Add("Assembly: `" + assembly.Name + "`");
        }

        if (sourceLocation is not null
            && symbol is INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IEventSymbol
            && solution.Projects.Count() <= 16)
        {
            var scopeIds = solution.Projects.Select(p => p.Id).ToHashSet();
            var (_, totalRefs) = await WorkingReferenceFinder.FindReferencesCappedAsync(
                solution,
                symbol,
                scopeIds,
                tokenIndex,
                maxHits: 1,
                cancellationToken).ConfigureAwait(false);
            metaParts.Add(string.Create(CultureInfo.InvariantCulture, $"{totalRefs} {(totalRefs == 1 ? "reference" : "references")}"));

            if (CanHaveImplementations(symbol))
            {
                var impls = await WorkingReferenceFinder.FindImplementationsAsync(solution, symbol, scopeIds, cancellationToken).ConfigureAwait(false);
                if (impls.Count > 0)
                    metaParts.Add(string.Create(CultureInfo.InvariantCulture, $"{impls.Count} {(impls.Count == 1 ? "implementation" : "implementations")}"));
            }
        }

        if (metaParts.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine(string.Join(" | ", metaParts));
        }

        if (contractGraph is not null && sourceLocation?.SourceTree?.FilePath is { Length: > 0 } sourceFilePath
            && root.Contains(sourceFilePath))
        {
            var sourceRepoPath = root.PathOf(sourceFilePath);
            var oneBasedLine = sourceLocation.GetLineSpan().StartLinePosition.Line + 1;
            var consumers = contractGraph.FindFrontendConsumersForBackendFile(sourceRepoPath, oneBasedLine);
            if (consumers.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("**Cross-stack frontend consumers:**");
                foreach (var consumer in consumers.Take(6))
                {
                    builder.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"- `{consumer.Path.Relative}:{consumer.Line}` ({consumer.Label})"));
                }
            }
        }

        return new LspHoverPayload
        {
            Markdown = builder.ToString().TrimEnd(),
            Range = highlightRange,
        };
    }

    private static bool CanHaveImplementations(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Interface } => true,
        INamedTypeSymbol { IsAbstract: true } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: false } => true,
        IMethodSymbol { IsAbstract: true } or IMethodSymbol { IsVirtual: true } or IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } => true,
        IPropertySymbol { IsAbstract: true } or IPropertySymbol { IsVirtual: true } or IPropertySymbol { ContainingType.TypeKind: TypeKind.Interface } => true,
        _ => false,
    };

    private static string? FormatXmlDocumentation(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return null;

        try
        {
            var doc = XDocument.Parse("<root>" + xml + "</root>");
            var container = doc.Root?.Element("member") ?? doc.Root;
            if (container is null)
                return null;

            var parts = new List<string>();
            if (container.Element("summary") is { } summary)
            {
                var summaryText = RenderXmlInline(summary);
                if (!string.IsNullOrWhiteSpace(summaryText))
                    parts.Add(summaryText);
            }

            if (container.Element("remarks") is { } remarks)
            {
                var remarksText = RenderXmlInline(remarks);
                if (!string.IsNullOrWhiteSpace(remarksText))
                    parts.Add(remarksText);
            }

            if (container.Element("returns") is { } returns)
            {
                var returnsText = RenderXmlInline(returns);
                if (!string.IsNullOrWhiteSpace(returnsText))
                    parts.Add("**Returns:** " + returnsText);
            }

            foreach (var ex in container.Elements("exception"))
            {
                var cref = TrimCref(ex.Attribute("cref")?.Value);
                var body = RenderXmlInline(ex);
                if (!string.IsNullOrWhiteSpace(cref))
                    parts.Add("**Throws** `" + cref + "`: " + body);
            }

            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string RenderXmlInline(XElement element)
    {
        var builder = new StringBuilder();
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText textNode:
                    builder.Append(textNode.Value);
                    break;
                case XElement child when child.Name.LocalName is "see" or "seealso":
                    var cref = TrimCref(child.Attribute("cref")?.Value ?? child.Attribute("langword")?.Value);
                    if (!string.IsNullOrWhiteSpace(cref))
                        builder.Append('`').Append(cref).Append('`');
                    break;
                case XElement child when child.Name.LocalName is "paramref" or "typeparamref":
                    var name = child.Attribute("name")?.Value;
                    if (!string.IsNullOrWhiteSpace(name))
                        builder.Append('`').Append(name).Append('`');
                    break;
                case XElement child when child.Name.LocalName == "c":
                    builder.Append('`').Append(child.Value.Trim()).Append('`');
                    break;
                case XElement child:
                    builder.Append(RenderXmlInline(child));
                    break;
            }
        }

        return CollapseWhitespace(builder.ToString());
    }

    private static string CollapseWhitespace(string value)
    {
        var result = new StringBuilder(value.Length);
        var inSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace && result.Length > 0)
                    result.Append(' ');
                inSpace = true;
            }
            else
            {
                result.Append(ch);
                inSpace = false;
            }
        }

        return result.ToString().TrimEnd();
    }

    private static string TrimCref(string? cref)
    {
        if (string.IsNullOrWhiteSpace(cref))
            return "";
        var trimmed = cref.Trim();
        return trimmed.Length > 2 && trimmed[1] == ':' ? trimmed[2..] : trimmed;
    }
}
