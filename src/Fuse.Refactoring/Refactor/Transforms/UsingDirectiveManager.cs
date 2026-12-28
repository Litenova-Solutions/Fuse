using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Inserts and removes C# using directives while preserving the file's placement and ordering.
/// </summary>
internal static class UsingDirectiveManager
{
    /// <summary>
    /// Returns <paramref name="root"/> with <c>using <paramref name="namespaceName"/>;</c> inserted in sorted
    /// position, or <paramref name="root"/> unchanged when the file already imports it.
    /// </summary>
    /// <param name="root">The compilation unit to extend.</param>
    /// <param name="namespaceName">Dotted namespace to import, such as <c>System.Text</c>.</param>
    /// <returns>The compilation unit with the new using directive, or the same instance when unchanged.</returns>
    /// <remarks>
    /// The using goes where the file already keeps its usings: inside a single block-scoped namespace when that
    /// namespace holds the file's usings, otherwise at the top of the compilation unit. Ordering keeps
    /// <c>System</c> namespaces first when the first existing using puts <c>System</c> first, and alphabetical
    /// order otherwise. A file-level <c>global using</c> for the namespace counts as already imported.
    /// </remarks>
    internal static CompilationUnitSyntax AddUsing(CompilationUnitSyntax root, string namespaceName)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceName);
        var name = namespaceName.Trim();
        ValidateNamespaceName(name);
        if (ImportsNamespace(root, name))
            return root;
        var newline = root.ToFullString().Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (root.Usings.Count > 0 || InsideNamespaceHost(root) is not { Usings.Count: > 0 } host)
            return root.WithUsings(InsertUsing(root.Usings, name, newline));
        return (CompilationUnitSyntax)root.ReplaceNode(host, host.WithUsings(InsertUsing(host.Usings, name, newline)));
    }

    /// <summary>
    /// Returns <paramref name="document"/> without the using directives nothing in the file needs.
    /// </summary>
    /// <param name="document">The document to prune.</param>
    /// <param name="candidateNamespaces">
    /// Only usings that name one of these namespaces are considered for removal, or every non-global using
    /// when null.
    /// </param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The document with the verified-unused usings removed, or the same document when unchanged.</returns>
    /// <remarks>
    /// Candidates come from the compiler's <c>CS8019</c> unnecessary-using diagnostics, with a recompile fallback
    /// that checks every eligible using when the compiler reports none. A using is removed only when a recompile
    /// without it reports no new error, so extension method users and other semantic references keep their using.
    /// Global usings, usings inside preprocessor branches, and alias usings the file references are never removed.
    /// A using shared with another target framework of the same file is removed only when no framework needs it.
    /// </remarks>
    internal static async Task<Document> RemoveUnusedUsingsAsync(Document document, IReadOnlySet<string>? candidateNamespaces, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is not CompilationUnitSyntax compilationUnit)
            return document;
        var eligible = EligibleUsings(compilationUnit, candidateNamespaces);
        if (eligible.Count == 0)
            return document;
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (model is null)
            return document;
        var unnecessary = UnnecessaryUsings(model.Compilation, model.SyntaxTree, eligible, cancellationToken);
        foreach (var siblingId in SiblingIds(document))
        {
            if (unnecessary.Count == 0)
                return document;
            unnecessary.IntersectWith(await SiblingUnnecessaryAsync(document, siblingId, candidateNamespaces, cancellationToken).ConfigureAwait(false));
        }

        if (unnecessary.Count == 0)
            return document;
        var pruned = RemoveDirectives(compilationUnit, unnecessary, eligible);
        return ReferenceEquals(pruned, compilationUnit) ? document : document.WithSyntaxRoot(pruned);
    }

    /// <summary>True when the file already imports <paramref name="name"/> with a plain or global using.</summary>
    /// <param name="root">The compilation unit to search, including its namespace declarations.</param>
    /// <param name="name">Dotted namespace to look for.</param>
    private static bool ImportsNamespace(CompilationUnitSyntax root, string name)
    {
        foreach (var directive in AllUsings(root))
        {
            if (directive.Alias is null
                && !directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                && string.Equals(directive.Name?.ToString(), name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>Every using directive of the file, at the top level and inside namespace declarations.</summary>
    /// <param name="root">The compilation unit to search.</param>
    private static IEnumerable<UsingDirectiveSyntax> AllUsings(CompilationUnitSyntax root)
    {
        foreach (var directive in root.Usings)
            yield return directive;
        foreach (var host in root.Members.OfType<BaseNamespaceDeclarationSyntax>())
        {
            foreach (var directive in host.Usings)
                yield return directive;
        }
    }

    /// <summary>
    /// The single block-scoped namespace of the file, or null when the file has none, has more than one member,
    /// or uses a file-scoped namespace, whose usings always live at the top of the compilation unit.
    /// </summary>
    /// <param name="root">The compilation unit to inspect.</param>
    private static NamespaceDeclarationSyntax? InsideNamespaceHost(CompilationUnitSyntax root)
    {
        NamespaceDeclarationSyntax? found = null;
        foreach (var member in root.Members)
        {
            if (member is not NamespaceDeclarationSyntax block)
                return null;
            if (found is not null)
                return null;
            found = block;
        }

        return found;
    }

    /// <summary>Throws when <paramref name="name"/> is not a single dotted namespace name.</summary>
    /// <param name="name">Trimmed candidate namespace.</param>
    private static void ValidateNamespaceName(string name)
    {
        var probe = CSharpSyntaxTree.ParseText("using " + name + ";");
        var matches = false;
        var count = 0;
        foreach (var directive in probe.GetCompilationUnitRoot().DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            count++;
            matches = string.Equals(directive.Name?.ToString(), name, StringComparison.Ordinal);
        }

        if (count != 1 || !matches || probe.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new ArgumentException("'" + name + "' is not a dotted namespace name.", nameof(name));
    }

    /// <summary>
    /// The using list with a new plain using for <paramref name="name"/> in sorted position, keeping the header
    /// comment and indentation of the using that follows it.
    /// </summary>
    /// <param name="list">The existing using directives of one declaration list.</param>
    /// <param name="name">Dotted namespace to import.</param>
    /// <param name="newline">The line ending the file uses.</param>
    private static SyntaxList<UsingDirectiveSyntax> InsertUsing(SyntaxList<UsingDirectiveSyntax> list, string name, string newline)
    {
        var node = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(name))
            .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space))
            .WithTrailingTrivia(SyntaxFactory.EndOfLine(newline));
        var index = FindInsertIndex(list, name);
        var head = FirstNonGlobalIndex(list);
        if (index == head && index < list.Count)
        {
            var follows = list[index];
            var leading = follows.GetLeadingTrivia();
            if (leading.Count != 0)
            {
                node = node.WithLeadingTrivia(leading);
                list = list.Replace(follows, follows.WithLeadingTrivia(TrailingWhitespace(leading)));
            }
        }
        else if (head < list.Count)
        {
            var indent = TrailingWhitespace(list[head].GetLeadingTrivia());
            if (indent.Count != 0)
                node = node.WithLeadingTrivia(indent);
        }

        return list.Insert(index, node);
    }

    /// <summary>The sorted position for a new plain using among the plain usings of <paramref name="list"/>.</summary>
    /// <param name="list">The existing using directives of one declaration list.</param>
    /// <param name="name">Dotted namespace to import.</param>
    private static int FindInsertIndex(SyntaxList<UsingDirectiveSyntax> list, string name)
    {
        var start = FirstNonGlobalIndex(list);
        var plains = new List<(int Index, string Name)>();
        for (var i = start; i < list.Count; i++)
        {
            if (IsPlain(list[i]))
                plains.Add((i, list[i].Name?.ToString() ?? string.Empty));
        }

        if (plains.Count == 0)
            return start;
        var systemFirst = IsSystemNamespace(plains[0].Name);
        var newcomerIsSystem = IsSystemNamespace(name);
        var fallback = start;
        if (systemFirst && !newcomerIsSystem)
        {
            foreach (var (index, existing) in plains)
            {
                if (!IsSystemNamespace(existing))
                {
                    fallback = index;
                    break;
                }

                fallback = index + 1;
            }
        }

        foreach (var (index, existing) in plains)
        {
            if (systemFirst && IsSystemNamespace(existing) != newcomerIsSystem)
                continue;
            if (string.Compare(existing, name, StringComparison.Ordinal) > 0)
                return index;
            fallback = index + 1;
        }

        return fallback;
    }

    /// <summary>The first position after the leading global usings of <paramref name="list"/>.</summary>
    /// <param name="list">The using directives of one declaration list.</param>
    private static int FirstNonGlobalIndex(SyntaxList<UsingDirectiveSyntax> list)
    {
        var index = 0;
        while (index < list.Count && list[index].GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
            index++;
        return index;
    }

    /// <summary>True when the directive is a plain namespace import, not an alias, static, or global using.</summary>
    /// <param name="directive">The using directive to classify.</param>
    private static bool IsPlain(UsingDirectiveSyntax directive) =>
        directive.Alias is null
        && !directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
        && !directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);

    /// <summary>True when the namespace is <c>System</c> or starts with <c>System.</c>.</summary>
    /// <param name="name">Dotted namespace to classify.</param>
    private static bool IsSystemNamespace(string name) =>
        name.Length >= 6
        && (string.Equals(name, "System", StringComparison.Ordinal) || name.StartsWith("System.", StringComparison.Ordinal));

    /// <summary>The whitespace after the last line break of <paramref name="trivia"/>, the line indentation.</summary>
    /// <param name="trivia">Leading trivia whose indentation to read.</param>
    private static SyntaxTriviaList TrailingWhitespace(SyntaxTriviaList trivia)
    {
        var indent = new List<SyntaxTrivia>();
        for (var i = trivia.Count - 1; i >= 0; i--)
        {
            if (!trivia[i].IsKind(SyntaxKind.WhitespaceTrivia))
                break;
            indent.Add(trivia[i]);
        }

        indent.Reverse();
        return SyntaxFactory.TriviaList(indent);
    }

    /// <summary>A fresh line break with the indentation of <paramref name="leading"/>.</summary>
    /// <param name="newline">The line ending the file uses.</param>
    /// <param name="leading">Leading trivia whose indentation to keep.</param>
    private static SyntaxTriviaList IndentAfter(string newline, SyntaxTriviaList leading)
    {
        var indent = TrailingWhitespace(leading);
        if (indent.Count == 0)
            return SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(newline));
        return SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(newline)).AddRange(indent);
    }

    /// <summary>
    /// The usings that may be removed: every non-global using, or only those naming
    /// <paramref name="candidateNamespaces"/>, minus global usings, usings inside preprocessor branches, and alias
    /// usings the file references.
    /// </summary>
    /// <param name="root">The compilation unit to prune.</param>
    /// <param name="candidateNamespaces">Namespaces to restrict the removal to, or null for every using.</param>
    private static List<UsingDirectiveSyntax> EligibleUsings(CompilationUnitSyntax root, IReadOnlySet<string>? candidateNamespaces)
    {
        var eligible = new List<UsingDirectiveSyntax>();
        List<TextSpan>? regions = null;
        foreach (var directive in AllUsings(root))
        {
            if (directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                continue;
            if (candidateNamespaces is not null && !candidateNamespaces.Contains(directive.Name?.ToString() ?? string.Empty))
                continue;
            regions ??= ConditionalRegions(root);
            if (regions.Any(region => region.Contains(directive.Span)))
                continue;
            if (directive.Alias is not null && IsAliasReferenced(root, directive))
                continue;
            eligible.Add(directive);
        }

        return eligible;
    }

    /// <summary>Every preprocessor branch region and disabled text span of the file, by span.</summary>
    /// <param name="root">The compilation unit to scan.</param>
    private static List<TextSpan> ConditionalRegions(CompilationUnitSyntax root)
    {
        var regions = new List<TextSpan>();
        var starts = new Stack<int>();
        foreach (var trivia in root.DescendantTrivia())
        {
            var structure = trivia.GetStructure();
            if (structure is null)
                continue;
            switch (structure.Kind())
            {
                case SyntaxKind.IfDirectiveTrivia:
                    starts.Push(trivia.SpanStart);
                    break;
                case SyntaxKind.EndIfDirectiveTrivia when starts.Count > 0:
                    regions.Add(TextSpan.FromBounds(starts.Pop(), structure.Span.End));
                    break;
                case SyntaxKind.DisabledTextTrivia:
                    regions.Add(structure.Span);
                    break;
                default:
                    break;
            }
        }

        return regions;
    }

    /// <summary>True when the alias of <paramref name="directive"/> is named outside using directives.</summary>
    /// <param name="root">The compilation unit to search.</param>
    /// <param name="directive">The alias using directive to check.</param>
    private static bool IsAliasReferenced(CompilationUnitSyntax root, UsingDirectiveSyntax directive)
    {
        if (directive.Alias is null)
            return false;
        var name = directive.Alias.Name.Identifier.ValueText;
        foreach (var identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!string.Equals(identifier.Identifier.ValueText, name, StringComparison.Ordinal))
                continue;
            if (identifier.Ancestors().OfType<UsingDirectiveSyntax>().Any())
                continue;
            return true;
        }

        return false;
    }

    /// <summary>The document ids that share <paramref name="document"/>'s file path, excluding itself.</summary>
    /// <param name="document">The document whose siblings to find.</param>
    private static List<DocumentId> SiblingIds(Document document)
    {
        if (document.FilePath is null)
            return [];
        var siblings = new List<DocumentId>();
        foreach (var id in document.Project.Solution.GetDocumentIdsWithFilePath(document.FilePath))
        {
            if (id != document.Id)
                siblings.Add(id);
        }

        return siblings;
    }

    /// <summary>The keys of the eligible usings no target framework of the sibling file needs.</summary>
    /// <param name="document">The document being pruned, for its solution.</param>
    /// <param name="siblingId">The sibling document id to check.</param>
    /// <param name="candidateNamespaces">Namespaces to restrict the removal to, or null for every using.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static async Task<HashSet<string>> SiblingUnnecessaryAsync(Document document, DocumentId siblingId, IReadOnlySet<string>? candidateNamespaces, CancellationToken cancellationToken)
    {
        var sibling = document.Project.Solution.GetDocument(siblingId);
        var siblingModel = sibling is null ? null : await sibling.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var siblingRoot = sibling is null ? null : await sibling.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (siblingModel is null || siblingRoot is not CompilationUnitSyntax siblingUnit)
            return [];
        var eligible = EligibleUsings(siblingUnit, candidateNamespaces);
        return UnnecessaryUsings(siblingModel.Compilation, siblingModel.SyntaxTree, eligible, cancellationToken);
    }

    /// <summary>The keys of the eligible usings whose removal reports no new compiler error.</summary>
    /// <param name="compilation">The compilation that binds the file.</param>
    /// <param name="tree">The syntax tree of the file in that compilation.</param>
    /// <param name="eligible">The usings that may be removed.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static HashSet<string> UnnecessaryUsings(Compilation compilation, SyntaxTree tree, IReadOnlyList<UsingDirectiveSyntax> eligible, CancellationToken cancellationToken)
    {
        var unnecessary = new HashSet<string>(StringComparer.Ordinal);
        var model = compilation.GetSemanticModel(tree);
        var diagnostics = model.GetDiagnostics(cancellationToken: cancellationToken);
        var reported = ReportedUsings(diagnostics, eligible);
        if (reported.Count == 0 && !IsUnusedUsingSuppressed(compilation))
            return unnecessary;
        var candidates = reported.Count == 0 ? eligible : eligible.Where(reported.Contains).ToList();
        if (candidates.Count == 0)
            return unnecessary;
        var baseline = ErrorKeys(diagnostics);
        if (tree.GetRoot(cancellationToken) is not CompilationUnitSyntax root)
            return unnecessary;

        // Fast path: verify removing every candidate in one single-tree rebind before falling back to one-by-one probing.
        if (candidates.Count > 1)
        {
            var allKeys = new HashSet<string>(candidates.Select(UsingKey), StringComparer.Ordinal);
            var batchRoot = RemoveDirectives(root, allKeys, eligible);
            if (!ReferenceEquals(batchRoot, root) && RootIsClean(compilation, tree, batchRoot, baseline, cancellationToken))
                return allKeys;
        }

        foreach (var directive in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RemovalIsClean(compilation, tree, root, directive, baseline, cancellationToken))
                unnecessary.Add(UsingKey(directive));
        }

        return unnecessary;
    }

    /// <summary>True when compilation options suppress <c>CS8019</c>, requiring a rebind fallback.</summary>
    private static bool IsUnusedUsingSuppressed(Compilation compilation) =>
        compilation.Options.SpecificDiagnosticOptions.TryGetValue("CS8019", out var report)
        && report == ReportDiagnostic.Suppress;

    /// <summary>The eligible usings the compiler flags with <c>CS8019</c> in <paramref name="diagnostics"/>.</summary>
    /// <param name="diagnostics">Single-tree semantic diagnostics of the file.</param>
    /// <param name="eligible">The usings that may be removed.</param>
    private static HashSet<UsingDirectiveSyntax> ReportedUsings(ImmutableArray<Diagnostic> diagnostics, IReadOnlyList<UsingDirectiveSyntax> eligible)
    {
        var reported = new HashSet<UsingDirectiveSyntax>();
        foreach (var diagnostic in diagnostics)
        {
            if (!string.Equals(diagnostic.Id, "CS8019", StringComparison.Ordinal))
                continue;
            foreach (var directive in eligible)
            {
                if (directive.Span.IntersectsWith(diagnostic.Location.SourceSpan))
                    reported.Add(directive);
            }
        }

        return reported;
    }

    /// <summary>True when removing <paramref name="directive"/> reports no error beyond <paramref name="baseline"/>.</summary>
    private static bool RemovalIsClean(Compilation compilation, SyntaxTree tree, CompilationUnitSyntax root, UsingDirectiveSyntax directive, Dictionary<string, int> baseline, CancellationToken cancellationToken) =>
        RootIsClean(compilation, tree, RemoveSingle(root, directive), baseline, cancellationToken);

    /// <summary>True when rebinding <paramref name="updatedRoot"/> alone reports no error beyond <paramref name="baseline"/>.</summary>
    private static bool RootIsClean(Compilation compilation, SyntaxTree tree, CompilationUnitSyntax updatedRoot, Dictionary<string, int> baseline, CancellationToken cancellationToken)
    {
        var tentativeTree = tree.WithRootAndOptions(updatedRoot, tree.Options);
        var tentative = compilation.ReplaceSyntaxTree(tree, tentativeTree);
        var errors = ErrorKeys(tentative.GetSemanticModel(tentativeTree).GetDiagnostics(cancellationToken: cancellationToken));
        foreach (var (key, count) in errors)
        {
            if (count > (baseline.TryGetValue(key, out var before) ? before : 0))
                return false;
        }

        return true;
    }

    /// <summary>The error counts of one tree's diagnostics, keyed by diagnostic id and message.</summary>
    /// <param name="diagnostics">Single-tree diagnostics to count.</param>
    private static Dictionary<string, int> ErrorKeys(ImmutableArray<Diagnostic> diagnostics)
    {
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity != DiagnosticSeverity.Error)
                continue;
            var key = diagnostic.Id + "|" + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            keys[key] = keys.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        return keys;
    }

    /// <summary>A stable key for one using directive, shared across target frameworks of the same file.</summary>
    /// <param name="directive">The using directive to key.</param>
    private static string UsingKey(UsingDirectiveSyntax directive)
    {
        if (directive.Alias is not null)
            return "alias " + directive.Alias.Name.Identifier.ValueText + " = " + (directive.Name?.ToString() ?? string.Empty);
        if (directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
            return "static " + (directive.Name?.ToString() ?? string.Empty);
        return directive.Name?.ToString() ?? string.Empty;
    }

    /// <summary>The compilation unit without <paramref name="directive"/>, keeping comments it carried.</summary>
    /// <param name="root">The compilation unit to prune.</param>
    /// <param name="directive">The single using directive to remove.</param>
    private static CompilationUnitSyntax RemoveSingle(CompilationUnitSyntax root, UsingDirectiveSyntax directive) =>
        RemoveDirectives(root, new HashSet<string>(StringComparer.Ordinal) { UsingKey(directive) }, [directive]);

    /// <summary>The compilation unit without the keyed usings, keeping comments they carried.</summary>
    /// <param name="root">The compilation unit to prune.</param>
    /// <param name="keys">Keys of the usings to remove, as <see cref="UsingKey"/> builds them.</param>
    /// <param name="eligible">The usings that may be removed.</param>
    private static CompilationUnitSyntax RemoveDirectives(CompilationUnitSyntax root, HashSet<string> keys, IReadOnlyList<UsingDirectiveSyntax> eligible)
    {
        var doomed = new HashSet<UsingDirectiveSyntax>();
        foreach (var directive in eligible)
        {
            if (keys.Contains(UsingKey(directive)))
                doomed.Add(directive);
        }

        if (doomed.Count == 0)
            return root;
        var (rootUsings, rootPending) = PruneList(root.Usings, doomed);
        var updated = root.WithUsings(rootUsings);
        var carry = new List<SyntaxTrivia>(rootPending);
        foreach (var host in updated.Members.OfType<BaseNamespaceDeclarationSyntax>().ToList())
        {
            var (usings, pending) = PruneList(host.Usings, doomed);
            if (usings.Count == host.Usings.Count && pending.Count == 0)
                continue;
            var newHost = host.WithUsings(usings);
            if (pending.Count != 0)
            {
                var first = newHost.Members.FirstOrDefault();
                if (first is not null)
                    newHost = (BaseNamespaceDeclarationSyntax)newHost.ReplaceNode(first, first.WithLeadingTrivia(SyntaxFactory.TriviaList(pending).AddRange(first.GetLeadingTrivia())));
                else
                    carry.AddRange(pending);
            }

            updated = (CompilationUnitSyntax)updated.ReplaceNode(host, newHost);
        }

        if (carry.Count != 0)
            updated = CarryComments(updated, carry);
        return updated;
    }

    /// <summary>The using list without the doomed directives, and the comments the removed ones carried.</summary>
    /// <param name="list">The using directives of one declaration list.</param>
    /// <param name="doomed">The directives to remove.</param>
    private static (SyntaxList<UsingDirectiveSyntax> Kept, List<SyntaxTrivia> Pending) PruneList(SyntaxList<UsingDirectiveSyntax> list, HashSet<UsingDirectiveSyntax> doomed)
    {
        var kept = new List<UsingDirectiveSyntax>();
        var pending = new List<SyntaxTrivia>();
        foreach (var directive in list)
        {
            if (!doomed.Contains(directive))
            {
                if (pending.Count != 0)
                {
                    kept.Add(directive.WithLeadingTrivia(SyntaxFactory.TriviaList(pending).AddRange(directive.GetLeadingTrivia())));
                    pending.Clear();
                }
                else
                {
                    kept.Add(directive);
                }

                continue;
            }

            foreach (var trivia in directive.GetLeadingTrivia())
            {
                if (!trivia.IsKind(SyntaxKind.WhitespaceTrivia) && !trivia.IsKind(SyntaxKind.EndOfLineTrivia))
                    pending.Add(trivia);
            }
        }

        return (SyntaxFactory.List(kept), pending);
    }

    /// <summary>The compilation unit with leftover carried comments attached to its first declaration.</summary>
    /// <param name="root">The pruned compilation unit.</param>
    /// <param name="pending">Comments left behind by removed trailing usings.</param>
    private static CompilationUnitSyntax CarryComments(CompilationUnitSyntax root, List<SyntaxTrivia> pending)
    {
        var first = root.Members.FirstOrDefault();
        if (first is null)
            return root.WithTrailingTrivia(root.GetTrailingTrivia().AddRange(pending));
        return (CompilationUnitSyntax)root.ReplaceNode(first, first.WithLeadingTrivia(SyntaxFactory.TriviaList(pending).AddRange(first.GetLeadingTrivia())));
    }
}
