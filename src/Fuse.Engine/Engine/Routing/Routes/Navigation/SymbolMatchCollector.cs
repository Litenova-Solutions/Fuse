using Fuse.Paths;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Engine.Routing;

/// <summary>
///     Collects the C# declaration matches of a find request: it scans the selected projects' sources as
///     syntax only, narrows the scan through the token index when the index covers every candidate, parses
///     in parallel, and ranks the matches. The name and pattern matching helpers are pure.
/// </summary>
internal sealed class SymbolMatchCollector
{
    private readonly SyntaxTokenIndex? _tokenIndex;
    private readonly Func<int>? _innerParallelism;

    /// <summary>Creates the collector over the token index.</summary>
    /// <param name="tokenIndex">The syntax token index, or null.</param>
    /// <param name="innerParallelism">The adaptive inner degree of parallelism, or null for the processor count.</param>
    public SymbolMatchCollector(SyntaxTokenIndex? tokenIndex, Func<int>? innerParallelism)
    {
        _tokenIndex = tokenIndex;
        _innerParallelism = innerParallelism;
    }

    /// <summary>
    ///     Scans the C# sources of the selected projects and returns the ranked matches: declared type names,
    ///     their base-type lists, and member names matched against the query and the optional derived base
    ///     type, deduplicated to the best rank per declaration.
    /// </summary>
    /// <param name="generation">The pinned generation whose projects are scanned.</param>
    /// <param name="query">The query to match, or null when only <paramref name="derived"/> narrows.</param>
    /// <param name="derived">The base type pattern to match, or null.</param>
    /// <param name="projectFilter">The project name or path filter, or null for every project.</param>
    /// <param name="typesOnly">True to skip member matches.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The ranked matches, best rank first.</returns>
    internal async Task<List<MatchCandidate>> ScanAsync(
        Generation generation,
        string? query,
        string? derived,
        string? projectFilter,
        bool typesOnly,
        CancellationToken cancellationToken)
    {
        var projects = generation.Graph.Projects
            .Where(project => projectFilter is null || FindNameMatcher.ProjectMatches(project, projectFilter))
            .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)
            .ToList();
        var projectByPath = new Dictionary<RepoPath, string?>();
        var candidates = new List<RepoPath>();
        foreach (var project in projects)
        {
            foreach (var source in project.Sources)
            {
                if (!source.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || projectByPath.ContainsKey(source))
                    continue;
                projectByPath[source] = project.Name;
                candidates.Add(source);
            }
        }

        // A direct base-type match needs the base type token the file declares, so the syntax index may narrow the scan
        // to the files it knows declare it, but only when it covers every candidate, or narrowing would miss a match.
        if (_tokenIndex is not null && derived is not null && !FindNameMatcher.HasWildcard(derived))
        {
            var simpleName = FindNameMatcher.RightmostSegment(derived);
            if (_tokenIndex.DirectDerivedCandidates(simpleName, candidates) is { } narrowed)
                candidates = [.. narrowed];
        }

        var found = new List<MatchCandidate>();
        var merge = new Lock();
        var degree = Math.Clamp(_innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount));
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = cancellationToken },
            async (path, token) =>
            {
                string text;
                try
                {
                    text = await File.ReadAllTextAsync(path.Absolute, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return;
                }

                var tree = CSharpSyntaxTree.ParseText(text, path: path.Absolute, cancellationToken: token);
                var local = new List<MatchCandidate>();
                CollectMatches(tree.GetCompilationUnitRoot(token), path, projectByPath[path], query, derived, typesOnly, local);
                if (local.Count == 0)
                    return;
                lock (merge)
                    found.AddRange(local);
            }).ConfigureAwait(false);

        var best = new Dictionary<(RepoPath Path, int Line, string Symbol), MatchCandidate>();
        foreach (var match in found)
        {
            var key = (match.Path, match.Line, match.Symbol);
            if (!best.TryGetValue(key, out var current) || match.Rank < current.Rank)
                best[key] = match;
        }

        return best.Values
            .OrderBy(match => match.Rank)
            .ThenBy(match => match.Path.Relative, StringComparer.Ordinal)
            .ThenBy(match => match.Line)
            .ThenBy(match => match.Symbol, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>One matched declaration before it is ranked and mapped to the wire report.</summary>
    /// <param name="Symbol">The declared type or member name.</param>
    /// <param name="Kind">How it matched: <c>type</c>, <c>derived</c>, or <c>token</c>.</param>
    /// <param name="Rank">The sort rank, where a lower value matches more closely.</param>
    /// <param name="Path">The repository-relative file path.</param>
    /// <param name="Line">The 1-based line number of the declaration's identifier.</param>
    /// <param name="Project">The owning project name when known.</param>
    /// <param name="BaseTypes">The declared base type simple names.</param>
    internal sealed record MatchCandidate(string Symbol, string Kind, int Rank, RepoPath Path, int Line, string? Project, string[] BaseTypes);

    /// <summary>Collects the type, derived, and member matches declared in one parsed syntax root.</summary>
    /// <param name="root">The compilation unit root to walk.</param>
    /// <param name="path">The file the root parses.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null when only <paramref name="derived"/> narrows.</param>
    /// <param name="derived">The base type pattern to match, or null.</param>
    /// <param name="typesOnly">True to skip member matches.</param>
    /// <param name="into">The matches collected.</param>
    private static void CollectMatches(SyntaxNode root, RepoPath path, string? project, string? query, string? derived, bool typesOnly, List<MatchCandidate> into)
    {
        foreach (var child in root.ChildNodes())
        {
            switch (child)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    CollectMatches(ns, path, project, query, derived, typesOnly, into);
                    break;
                case BaseTypeDeclarationSyntax type:
                    CollectType(type, path, project, query, derived, typesOnly, into);
                    break;
                case DelegateDeclarationSyntax del:
                    AddTypeMatch(del.Identifier, [], path, project, query, derived, del.SyntaxTree, into);
                    break;
            }
        }
    }

    /// <summary>Collects the matches a declared type contributes: itself and, when members are searched, its members.</summary>
    /// <param name="type">The declared type.</param>
    /// <param name="path">The file the type is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null.</param>
    /// <param name="derived">The base type pattern to match, or null.</param>
    /// <param name="typesOnly">True to skip member matches.</param>
    /// <param name="into">The matches collected.</param>
    private static void CollectType(BaseTypeDeclarationSyntax type, RepoPath path, string? project, string? query, string? derived, bool typesOnly, List<MatchCandidate> into)
    {
        var bases = BaseTypeNames(type);
        AddTypeMatch(type.Identifier, bases, path, project, query, derived, type.SyntaxTree, into);
        if (type is TypeDeclarationSyntax typed)
        {
            foreach (var member in typed.Members)
            {
                switch (member)
                {
                    case BaseTypeDeclarationSyntax nested:
                        CollectType(nested, path, project, query, derived, typesOnly, into);
                        break;
                    case DelegateDeclarationSyntax nestedDelegate:
                        AddTypeMatch(nestedDelegate.Identifier, [], path, project, query, derived, nestedDelegate.SyntaxTree, into);
                        break;
                    default:
                        if (!typesOnly && derived is null)
                            AddMemberMatches(member, path, project, query, into);
                        break;
                }
            }
        }
        else if (type is EnumDeclarationSyntax enumType && !typesOnly && derived is null && query is not null)
        {
            foreach (var member in enumType.Members)
                AddMemberMatch(member.Identifier, path, project, query, type.SyntaxTree, into);
        }
    }

    /// <summary>Adds the type match for one declared type name when it matches the request.</summary>
    /// <param name="identifier">The declared type name token.</param>
    /// <param name="bases">The declared base type simple names.</param>
    /// <param name="path">The file the type is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null.</param>
    /// <param name="derived">The base type pattern to match, or null.</param>
    /// <param name="tree">The tree the identifier comes from.</param>
    /// <param name="into">The matches collected.</param>
    private static void AddTypeMatch(SyntaxToken identifier, string[] bases, RepoPath path, string? project, string? query, string? derived, SyntaxTree tree, List<MatchCandidate> into)
    {
        var name = identifier.ValueText;
        if (name.Length == 0)
            return;
        if (derived is not null)
        {
            if (!bases.Any(baseName => FindNameMatcher.BaseMatches(baseName, derived)))
                return;
            if (query is not null && !FindNameMatcher.NameMatches(name, query, out _))
                return;
            into.Add(new MatchCandidate(name, "derived", 3, path, FindNameMatcher.LineOf(tree, identifier), project, bases));
            return;
        }

        if (query is null || !FindNameMatcher.NameMatches(name, query, out var rank))
            return;
        into.Add(new MatchCandidate(name, "type", rank, path, FindNameMatcher.LineOf(tree, identifier), project, bases));
    }

    /// <summary>Adds a member match for each name the member declares that matches the query.</summary>
    /// <param name="member">The member declaration to read.</param>
    /// <param name="path">The file the member is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null.</param>
    /// <param name="into">The matches collected.</param>
    private static void AddMemberMatches(MemberDeclarationSyntax member, RepoPath path, string? project, string? query, List<MatchCandidate> into)
    {
        if (query is null)
            return;
        var tree = member.SyntaxTree;
        switch (member)
        {
            case MethodDeclarationSyntax method:
                AddMemberMatch(method.Identifier, path, project, query, tree, into);
                break;
            case PropertyDeclarationSyntax property:
                AddMemberMatch(property.Identifier, path, project, query, tree, into);
                break;
            case EventDeclarationSyntax @event:
                AddMemberMatch(@event.Identifier, path, project, query, tree, into);
                break;
            case EventFieldDeclarationSyntax eventField:
                foreach (var variable in eventField.Declaration.Variables)
                    AddMemberMatch(variable.Identifier, path, project, query, tree, into);
                break;
            case FieldDeclarationSyntax field:
                foreach (var variable in field.Declaration.Variables)
                    AddMemberMatch(variable.Identifier, path, project, query, tree, into);
                break;
        }
    }

    /// <summary>Adds a token match for one member name when it matches the query.</summary>
    /// <param name="identifier">The member name token.</param>
    /// <param name="path">The file the member is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match.</param>
    /// <param name="tree">The tree the identifier comes from.</param>
    /// <param name="into">The matches collected.</param>
    private static void AddMemberMatch(SyntaxToken identifier, RepoPath path, string? project, string query, SyntaxTree tree, List<MatchCandidate> into)
    {
        var name = identifier.ValueText;
        if (name.Length == 0 || !FindNameMatcher.NameMatches(name, query, out _))
            return;
        into.Add(new MatchCandidate(name, "token", 4, path, FindNameMatcher.LineOf(tree, identifier), project, []));
    }

    /// <summary>The simple names of the base types and interfaces a declared type lists.</summary>
    /// <param name="type">The declared type.</param>
    /// <returns>The base type simple names, in source order and without duplicates.</returns>
    private static string[] BaseTypeNames(BaseTypeDeclarationSyntax type)
    {
        if (type.BaseList is not { } baseList)
            return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        foreach (var baseType in baseList.Types)
        {
            if (RightmostTypeName(baseType.Type) is { Length: > 0 } name && seen.Add(name))
                names.Add(name);
        }

        return [.. names];
    }

    /// <summary>The rightmost simple name of a type syntax, which is the name a base list holds.</summary>
    /// <param name="type">The type syntax.</param>
    /// <returns>The simple name, or null when the syntax is a form that names no identifier.</returns>
    private static string? RightmostTypeName(TypeSyntax type) =>
        type switch
        {
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => null,
        };
}

