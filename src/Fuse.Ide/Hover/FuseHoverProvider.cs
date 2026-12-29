using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using Fuse.Contracts.Abstractions;
using Fuse.Graph;
using Fuse.Ide.Navigation;
using Fuse.Ide.Support;
using Fuse.Navigation;
using Fuse.Navigation.Resolution;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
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

    private static readonly TimeSpan EnrichmentBudget = TimeSpan.FromMilliseconds(200);

    private readonly LspRangeMapper _rangeMapper;
    private readonly SymbolInheritanceResolver _inheritance;
    private readonly ConditionalWeakTable<Document, ConcurrentDictionary<(int Line, int Character, int ProjectCount, bool TypeIndexReady, bool HasContracts), LspHoverPayload?>> _cache = new();

    public FuseHoverProvider(LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _rangeMapper = rangeMapper;
        _inheritance = new SymbolInheritanceResolver(rangeMapper);
    }

    internal async Task<LspHoverPayload?> GetHoverAsync(
        RepoRoot root,
        RepoGraph? graph,
        Solution solution,
        Document document,
        RepoPath path,
        int line,
        int character,
        IContractGraph? contractGraph,
        SyntaxTokenIndex? tokenIndex,
        WorkspaceTypeIndex? typeIndex,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);

        var cacheKey = (line, character, solution.ProjectIds.Count, typeIndex?.IsReady ?? false, contractGraph is not null);
        var perDoc = _cache.GetOrCreateValue(document);
        if (perDoc.TryGetValue(cacheKey, out var cachedHover))
            return cachedHover;

        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
        {
            perDoc[cacheKey] = null;
            return null;
        }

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

        var baseSymbols = SymbolInheritanceResolver.FindBaseSymbols(symbol);
        if (baseSymbols.Count > 0)
        {
            var label = symbol is INamedTypeSymbol ? "**Inherits:** " : "**Overrides / Implements:** ";
            var formatted = baseSymbols
                .Take(6)
                .Select(static s => "`" + s.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + "`");
            builder.AppendLine();
            builder.AppendLine(label + string.Join(", ", formatted));
        }

        var metaParts = new List<string>();
        var sourceLocation = symbol.Locations.FirstOrDefault(loc => loc.IsInSource && loc.SourceTree is not null);
        ProjectId? declaringProjectId = null;
        if (sourceLocation?.SourceTree is { } tree && solution.GetDocument(tree) is { } declaringDoc)
        {
            declaringProjectId = declaringDoc.Project.Id;
            metaParts.Add("Project: `" + declaringDoc.Project.Name + "`");
        }
        else if (symbol.ContainingAssembly is { Name.Length: > 0 } assembly)
        {
            metaParts.Add("Assembly: `" + assembly.Name + "`");
        }

        var enrichmentTimedOut = false;
        IReadOnlyList<SymbolInheritanceResolver.DerivedEntry> derivedEntries = [];
        if (sourceLocation is not null
            && symbol is INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IEventSymbol
            && !SymbolInheritanceResolver.IsObjectBaseOverride(symbol))
        {
            var scopeIds = SymbolInheritanceResolver.DependentProjectIds(solution, symbol, declaringProjectId ?? document.Project.Id);
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budgetCts.CancelAfter(EnrichmentBudget);
            try
            {
                if (SymbolInheritanceResolver.CanHaveDerivedOrImplementations(symbol))
                {
                    derivedEntries = await _inheritance.FindDerivedAndImplementationsAsync(
                        solution,
                        symbol,
                        scopeIds,
                        tokenIndex,
                        budgetCts.Token,
                        root,
                        graph,
                        typeIndex,
                        TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
                    if (derivedEntries.Count > 0)
                    {
                        var derivedLabel = FormatDerivedLabel(symbol, derivedEntries.Count);
                        metaParts.Add(derivedLabel);
                    }
                }

                var (refHits, totalRefs) = await WorkingReferenceFinder.FindReferencesCappedAsync(
                    solution,
                    symbol,
                    scopeIds,
                    tokenIndex,
                    maxHits: 128,
                    budgetCts.Token,
                    includeDetails: false).ConfigureAwait(false);
                var testRefs = refHits.Count(hit => SymbolInheritanceResolver.IsTestProject(root, graph, hit.Document.Project));

                metaParts.Add(string.Create(CultureInfo.InvariantCulture, $"{totalRefs} {(totalRefs == 1 ? "reference" : "references")}"));
                if (testRefs > 0)
                    metaParts.Add(string.Create(CultureInfo.InvariantCulture, $"{testRefs} {(testRefs == 1 ? "test" : "tests")}"));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Enrichment budget expired; return signature + docs immediately without stalling hover.
                enrichmentTimedOut = true;
            }
        }

        if (metaParts.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine(string.Join(" | ", metaParts));
        }

        if (derivedEntries.Count > 0 && symbol is INamedTypeSymbol)
        {
            var sample = derivedEntries
                .Select(static e => e.DisplayName)
                .Where(static n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.Ordinal)
                .Take(6)
                .Select(static n => "`" + n + "`")
                .ToList();
            if (sample.Count > 0)
            {
                var suffix = derivedEntries.Count > sample.Count
                    ? string.Create(CultureInfo.InvariantCulture, $" (+{derivedEntries.Count - sample.Count} more)")
                    : "";
                builder.AppendLine();
                builder.AppendLine("**Derived / Implementations:** " + string.Join(", ", sample) + suffix);
            }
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

        var payload = new LspHoverPayload
        {
            Markdown = builder.ToString().TrimEnd(),
            Range = highlightRange,
        };
        if (!enrichmentTimedOut)
            perDoc[cacheKey] = payload;
        return payload;
    }

    private static string FormatDerivedLabel(ISymbol symbol, int count) => symbol switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Interface } =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "implementation" : "implementations")}"),
        INamedTypeSymbol =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "derived type" : "derived types")}"),
        IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } or IPropertySymbol { ContainingType.TypeKind: TypeKind.Interface } =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "implementation" : "implementations")}"),
        _ =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "override" : "overrides")}"),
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
