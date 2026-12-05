using Fuse.Graph;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation;

/// <summary>
///     Resolves a <see cref="NavigationTarget"/> against one Roslyn <see cref="Solution"/>: the token at a
///     1-based location, the type or member a qualified name addresses, or the single top-level type matching a
///     file stem. A name that matches nothing answers <c>NotFound</c>; overloads and types declared in unrelated
///     projects answer <c>Ambiguous</c> with every candidate, so the caller picks one with <c>--at</c>.
/// </summary>
internal sealed class SymbolLocator
{
    /// <summary>Creates a symbol locator. Resolution is stateless, so one value serves every request.</summary>
    public SymbolLocator()
    {
    }

    /// <summary>Resolves <paramref name="target"/> against <paramref name="sourceSolution"/>.</summary>
    /// <param name="sourceSolution">The working solution, already unsummarized for the scope being searched.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="graph">The evaluated project graph, for ordering candidates.</param>
    /// <param name="target">The location, qualified name, or file the caller names.</param>
    /// <param name="cancellationToken">Cancels loading compilations and semantic models.</param>
    /// <returns>
    ///     The resolved symbol with its owning project and declaring files, or the refusal naming what matched.
    /// </returns>
    internal static async Task<ResolvedSymbol> ResolveAsync(
        Solution sourceSolution,
        RepoRoot root,
        RepoGraph graph,
        NavigationTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceSolution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(target);

        return target switch
        {
            NavigationTarget.AtLocation at => await ResolveAtLocationAsync(sourceSolution, root, at, cancellationToken).ConfigureAwait(false),
            NavigationTarget.BySymbol by => await ResolveBySymbolAsync(sourceSolution, root, by, cancellationToken).ConfigureAwait(false),
            NavigationTarget.ByFile by => await ResolveByFileAsync(sourceSolution, root, by, cancellationToken).ConfigureAwait(false),
            _ => new ResolvedSymbol.NotFound("The target names no known address kind."),
        };
    }

    /// <summary>Resolves the token at a 1-based line and column, stepping past whitespace and punctuation.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="target">The path, 1-based line, and 1-based column.</param>
    /// <param name="cancellationToken">Cancels loading the semantic model.</param>
    /// <returns>The symbol at the location, or the refusal naming it.</returns>
    private static async Task<ResolvedSymbol> ResolveAtLocationAsync(
        Solution solution,
        RepoRoot root,
        NavigationTarget.AtLocation target,
        CancellationToken cancellationToken)
    {
        if (target.Line < 1 || target.Column < 1)
            return new ResolvedSymbol.NotFound($"No symbol is at {target.Path.Relative}:{target.Line}:{target.Column}: the line and column each start at 1.");

        var documents = DocumentsForPath(solution, root, target.Path);
        if (documents.Count == 0)
            return new ResolvedSymbol.NotFound($"No source document is at {target.Path.Relative}.");

        foreach (var document in documents)
        {
            var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            if (target.Line > text.Lines.Count)
                continue;
            var line = text.Lines[target.Line - 1].ToString();
            if (target.Column > line.Length + 1)
                continue;

            var position = text.Lines[target.Line - 1].Start + target.Column - 1;
            var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (syntaxRoot is null)
                continue;
            var token = syntaxRoot.FindToken(position);
            if (token.RawKind == 0)
                continue;

            var identifier = NearestIdentifier(token, position);
            if (!identifier.IsKind(SyntaxKind.IdentifierToken))
                continue;
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (model is null)
                continue;

            var symbol = DeclaredOrReferenced(model, identifier, cancellationToken);
            if (symbol is null || symbol.Kind == SymbolKind.ErrorType)
                continue;
            if (symbol is IAliasSymbol alias && alias.Target is { } aliasTarget)
                symbol = aliasTarget;

            return new ResolvedSymbol.Found(symbol, document.Project, DeclaringFilesOf(root, symbol));
        }

        return new ResolvedSymbol.NotFound($"No symbol is at {target.Path.Relative}:{target.Line}:{target.Column}.");
    }

    /// <summary>Resolves a qualified type or member name across every loaded project.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="target">The qualified name, with generic arity as <c>Type`1</c> or <c>Type&lt;T&gt;</c>.</param>
    /// <param name="cancellationToken">Cancels loading compilations.</param>
    /// <returns>The resolved symbol, or the refusal listing every candidate when overloaded or repeated.</returns>
    private static async Task<ResolvedSymbol> ResolveBySymbolAsync(
        Solution solution,
        RepoRoot root,
        NavigationTarget.BySymbol target,
        CancellationToken cancellationToken)
    {
        var qualified = target.QualifiedName.Trim().Replace("global::", "", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(qualified))
            return new ResolvedSymbol.NotFound("No symbol is named by an empty qualified name.");

        var projects = solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList();
        var compilationTasks = projects.Select(p => p.GetCompilationAsync(cancellationToken)).ToArray();
        var compilations = await Task.WhenAll(compilationTasks).ConfigureAwait(false);
        foreach (var split in TypeMemberSplits(qualified))
        {
            var matches = new List<(ISymbol Symbol, Project Project)>();
            for (var i = 0; i < projects.Count; i++)
            {
                var compilation = compilations[i];
                if (compilation is null)
                    continue;
                var type = FindType(compilation, split.TypeName);
                if (type is null)
                    continue;
                if (split.MemberPath.Count == 0)
                {
                    matches.Add((type, projects[i]));
                    continue;
                }

                matches.AddRange(ResolveMemberPath(type, split.MemberPath).Select(m => (m, projects[i])));
            }

            if (matches.Count == 0)
                continue;

            return FinishSymbolMatches(root, qualified, matches);
        }

        return new ResolvedSymbol.NotFound($"No type or member is named {qualified}.");
    }

    /// <summary>Resolves the single top-level type whose name matches the stem of a file.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="target">The file whose stem names the type.</param>
    /// <param name="cancellationToken">Cancels loading semantic models.</param>
    /// <returns>The matching type, or the refusal naming the file.</returns>
    private static async Task<ResolvedSymbol> ResolveByFileAsync(
        Solution solution,
        RepoRoot root,
        NavigationTarget.ByFile target,
        CancellationToken cancellationToken)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(target.Path.FileName);
        if (string.IsNullOrWhiteSpace(stem))
            return new ResolvedSymbol.NotFound($"No top-level type matches {target.Path.Relative}.");

        var documents = DocumentsForPath(solution, root, target.Path);
        if (documents.Count == 0)
            return new ResolvedSymbol.NotFound($"No source document is at {target.Path.Relative}.");

        var matches = new List<(ISymbol Symbol, Project Project)>();
        foreach (var document in documents)
        {
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (model is null || syntaxRoot is null)
                continue;
            foreach (var declaration in TopLevelDeclarations(syntaxRoot))
            {
                if (!string.Equals(declaration.Identifier.Text, stem, StringComparison.Ordinal))
                    continue;
                var declared = model.GetDeclaredSymbol(declaration, cancellationToken);
                if (declared is null)
                    continue;
                matches.Add((declared, document.Project));
            }
        }

        if (matches.Count == 0)
            return new ResolvedSymbol.NotFound($"No top-level type {stem} is declared in {target.Path.Relative}.");

        return FinishSymbolMatches(root, stem, matches);
    }

    /// <summary>The documents of <paramref name="solution"/> whose file is <paramref name="path"/>.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="path">The repository path to match.</param>
    /// <returns>Every matching document, one per target framework, ordered by project name.</returns>
    private static List<Document> DocumentsForPath(Solution solution, RepoRoot root, RepoPath path)
    {
        var documents = new List<Document>();
        var direct = solution.GetDocumentIdsWithFilePath(path.Absolute);
        if (!direct.IsEmpty)
        {
            foreach (var id in direct)
            {
                if (solution.GetDocument(id) is { } doc && doc.Project.Language == LanguageNames.CSharp)
                    documents.Add(doc);
            }
        }
        else
        {
            foreach (var project in solution.Projects)
            {
                if (project.Language != LanguageNames.CSharp)
                    continue;
                foreach (var document in project.Documents)
                {
                    if (document.FilePath is not null && path.Matches(document.FilePath))
                        documents.Add(document);
                }
            }
        }

        documents.Sort((left, right) => string.Compare(left.Project.Name, right.Project.Name, StringComparison.Ordinal));
        return documents;
    }

    /// <summary>The identifier token at <paramref name="position"/>, or the nearest one on the same line.</summary>
    /// <param name="token">The token the position falls in.</param>
    /// <param name="position">The absolute position in the file.</param>
    /// <returns>The identifier token at or immediately adjacent (within 1 character on the same token boundary) to <paramref name="position"/>.</returns>
    private static SyntaxToken NearestIdentifier(SyntaxToken token, int position)
    {
        if (token.IsKind(SyntaxKind.IdentifierToken) && position >= token.SpanStart && position <= token.Span.End)
            return token;

        var neighbors = new[] { token.GetPreviousToken(), token.GetNextToken() };
        SyntaxToken? best = null;
        var bestDistance = int.MaxValue;
        foreach (var neighbor in neighbors)
        {
            if (!neighbor.IsKind(SyntaxKind.IdentifierToken))
                continue;
            var distance = neighbor.Span.Contains(position)
                ? 0
                : Math.Min(Math.Abs(neighbor.SpanStart - position), Math.Abs(neighbor.Span.End - position));
            if (distance <= 1 && distance < bestDistance)
            {
                best = neighbor;
                bestDistance = distance;
            }
        }

        return best ?? default;
    }

    /// <summary>The symbol an identifier declares, or the symbol its name refers to.</summary>
    /// <param name="model">The semantic model of the document.</param>
    /// <param name="identifier">The identifier token at the target location.</param>
    /// <param name="cancellationToken">Cancels binding.</param>
    /// <returns>The declared or referenced symbol, or null when the token names none.</returns>
    private static ISymbol? DeclaredOrReferenced(SemanticModel model, SyntaxToken identifier, CancellationToken cancellationToken)
    {
        var node = identifier.Parent;
        if (node is null)
            return null;

        var declared = model.GetDeclaredSymbol(node, cancellationToken);
        if (declared is not null)
            return declared;

        var info = model.GetSymbolInfo(node, cancellationToken);
        if (info.Symbol is not null)
            return info.Symbol;
        if (!info.CandidateSymbols.IsEmpty)
            return info.CandidateSymbols[0];

        if (node.Parent is BaseNamespaceDeclarationSyntax ns && ns.Name.Span.Contains(identifier.Span))
            return model.GetDeclaredSymbol(ns, cancellationToken);

        return null;
    }

    /// <summary>Every way to split <paramref name="qualified"/> into a type name and a member path.</summary>
    /// <param name="qualified">The qualified name the caller names.</param>
    /// <returns>Each split from the longest type name to the shortest, so nested types match first.</returns>
    private static List<(string TypeName, IReadOnlyList<string> MemberPath)> TypeMemberSplits(string qualified)
    {
        var splits = new List<(string TypeName, IReadOnlyList<string> MemberPath)>
        {
            (ToMetadataTypeName(qualified), []),
        };
        var remainder = qualified;
        var members = new List<string>();
        while (remainder.Contains('.', StringComparison.Ordinal))
        {
            var dot = remainder.LastIndexOf('.');
            members.Insert(0, remainder[(dot + 1)..]);
            remainder = remainder[..dot];
            splits.Add((ToMetadataTypeName(remainder), [.. members]));
        }

        return splits;
    }

    /// <summary>A type name with generic arguments rewritten to metadata arity, such as <c>Box`1</c>.</summary>
    /// <param name="name">The source spelling, such as <c>Lib.Box&lt;T&gt;</c> or <c>Lib.Box`1</c>.</param>
    /// <returns>The metadata spelling <see cref="Compilation.GetTypeByMetadataName"/> takes.</returns>
    private static string ToMetadataTypeName(string name)
    {
        var open = name.IndexOf('<', StringComparison.Ordinal);
        if (open < 0)
            return name;
        var depth = 0;
        var commas = 0;
        for (var i = open; i < name.Length; i++)
        {
            if (name[i] == '<')
                depth++;
            else if (name[i] == '>')
            {
                depth--;
                if (depth == 0)
                    return name[..open] + "`" + (commas + 1) + name[(i + 1)..];
            }
            else if (name[i] == ',' && depth == 1)
            {
                commas++;
            }
        }

        return name[..open];
    }

    /// <summary>The type <paramref name="typeName"/> names in <paramref name="compilation"/>.</summary>
    /// <param name="compilation">The project compilation.</param>
    /// <param name="typeName">The metadata type name, with <c>+</c> tried for nested types.</param>
    /// <returns>The named type, or null when no compilation type carries it.</returns>
    private static INamedTypeSymbol? FindType(Compilation compilation, string typeName)
    {
        var direct = compilation.GetTypeByMetadataName(typeName);
        if (direct is not null)
            return direct;

        var variant = typeName;
        while (variant.Contains('.', StringComparison.Ordinal))
        {
            var dot = variant.LastIndexOf('.');
            variant = variant[..dot] + "+" + variant[(dot + 1)..];
            var nested = compilation.GetTypeByMetadataName(variant);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    /// <summary>Every member the dotted <paramref name="memberPath"/> reaches from <paramref name="type"/>.</summary>
    /// <param name="type">The containing type.</param>
    /// <param name="memberPath">The member segments after the type name.</param>
    /// <returns>Every overload of the last segment each intermediate segment reaches.</returns>
    private static List<ISymbol> ResolveMemberPath(INamedTypeSymbol type, IReadOnlyList<string> memberPath)
    {
        ISymbol current = type;
        for (var i = 0; i < memberPath.Count - 1; i++)
        {
            var next = MembersOf(current, memberPath[i]).OfType<INamedTypeSymbol>().FirstOrDefault();
            if (next is null)
                return [];
            current = next;
        }

        return MembersOf(current, memberPath[^1]);
    }

    /// <summary>The members named <paramref name="name"/> on <paramref name="container"/>.</summary>
    /// <param name="container">The type or namespace holding the member.</param>
    /// <param name="name">The simple member name.</param>
    /// <returns>Every overload carrying the name.</returns>
    private static List<ISymbol> MembersOf(ISymbol container, string name) =>
        container switch
        {
            INamedTypeSymbol type => [.. type.GetMembers(name)],
            INamespaceSymbol space => [.. space.GetMembers(name)],
            _ => [],
        };

    /// <summary>One shared verdict for every symbol a name resolves to across projects.</summary>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="qualified">The name the caller gave, for refusal messages.</param>
    /// <param name="matches">Every symbol matched with the project that found it.</param>
    /// <returns>The single symbol, or the ambiguity listing every candidate.</returns>
    private static ResolvedSymbol FinishSymbolMatches(
        RepoRoot root,
        string qualified,
        List<(ISymbol Symbol, Project Project)> matches)
    {
        var sourced = matches.Where(m => m.Symbol.DeclaringSyntaxReferences.Any(r => r.SyntaxTree.FilePath is not null)).ToList();
        var deciding = sourced.Count > 0 ? sourced : matches;
        var distinct = deciding
            .GroupBy(m => SignatureKey(m.Symbol))
            .Select(g => g.First())
            .ToList();
        if (distinct.Count == 1)
        {
            var single = distinct[0];
            return new ResolvedSymbol.Found(single.Symbol, single.Project, DeclaringFilesOf(root, single.Symbol));
        }

        var candidates = distinct
            .SelectMany(m => CandidatesOf(root, m.Symbol, m.Project))
            .OrderBy(c => c.Project, StringComparer.Ordinal)
            .ThenBy(c => c.Path.Relative, StringComparer.Ordinal)
            .ThenBy(c => c.Line)
            .ThenBy(c => c.Column)
            .ToList();
        return new ResolvedSymbol.Ambiguous(
            $"{qualified} matches {distinct.Count} symbols: pick one with --at using its path:line:col.",
            candidates);
    }

    /// <summary>What makes two matched symbols one match: same display signature and same declaring files.</summary>
    /// <param name="symbol">The matched symbol.</param>
    /// <returns>The key grouping one declaration across target frameworks.</returns>
    private static string SignatureKey(ISymbol symbol)
    {
        var files = symbol.DeclaringSyntaxReferences
            .Where(r => r.SyntaxTree.FilePath is not null)
            .Select(r => r.SyntaxTree.FilePath + ":" + r.Span.Start)
            .OrderBy(f => f, StringComparer.Ordinal);
        return symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "|" + string.Join(";", files);
    }

    /// <summary>Every declaring location of <paramref name="symbol"/> as a candidate for disambiguation.</summary>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="symbol">The candidate symbol.</param>
    /// <param name="project">The project that found it.</param>
    /// <returns>One candidate per declaring location, or one without a location for metadata symbols.</returns>
    private static List<SymbolCandidate> CandidatesOf(RepoRoot root, ISymbol symbol, Project project)
    {
        var display = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var candidates = new List<SymbolCandidate>();
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (reference.SyntaxTree.FilePath is null)
                continue;
            var path = root.PathOf(reference.SyntaxTree.FilePath);
            var position = reference.SyntaxTree.GetText().Lines.GetLinePosition(reference.Span.Start);
            candidates.Add(new SymbolCandidate(display, path, position.Line + 1, position.Character + 1, project.Name));
        }

        return candidates;
    }

    /// <summary>Every source file declaring <paramref name="symbol"/>, including partial parts.</summary>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="symbol">The resolved symbol.</param>
    /// <returns>The declaring repository paths, ordered by relative path.</returns>
    private static List<RepoPath> DeclaringFilesOf(RepoRoot root, ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences
            .Where(r => r.SyntaxTree.FilePath is not null)
            .Select(r => root.PathOf(r.SyntaxTree.FilePath ?? ""))
            .Distinct()
            .OrderBy(p => p.Relative, StringComparer.Ordinal)
            .ToList();

    /// <summary>Every top-level type declaration under <paramref name="syntaxRoot"/>.</summary>
    /// <param name="syntaxRoot">The syntax root of one document.</param>
    /// <returns>The base type declarations whose parent is a namespace or the compilation unit.</returns>
    private static List<BaseTypeDeclarationSyntax> TopLevelDeclarations(SyntaxNode syntaxRoot)
    {
        var declarations = new List<BaseTypeDeclarationSyntax>();
        foreach (var node in syntaxRoot.DescendantNodes())
        {
            if (node is BaseTypeDeclarationSyntax declaration
                && declaration.Parent is (BaseNamespaceDeclarationSyntax or CompilationUnitSyntax))
                declarations.Add(declaration);
        }

        return declarations;
    }
}
