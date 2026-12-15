using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Fuse.Failures;
using Fuse.Languages;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation;

/// <summary>
/// Reads the syntax-only C# surface of the files an outline scope covers: namespaces, types with their modifiers,
/// generic parameters, base lists and attributes, and member signatures with bodies stripped and XML doc summaries
/// condensed. It binds nothing: types come from the parsed syntax trees of the pinned generation, falling back to
/// parsing the files on disk when their projects are not loaded. Every declaration carries its 1-based line number.
/// Frontend files the scope names (TypeScript, JavaScript, Svelte, and Svelte rune modules) are outlined through
/// the optional <see cref="IFrontendBackend"/> instead, one flat declaration per line the worker reports.
/// </summary>
internal static class SyntaxOutliner
{
    private const int MaxCacheEntries = 4000;

    private static readonly ConcurrentDictionary<(DocumentId Id, VersionStamp Version, bool TypesOnly), OutlinedFileResult> LoadedCache = new();
    private static readonly ConcurrentDictionary<(string Path, long WriteTicksUtc, long Length, bool TypesOnly), OutlinedFileResult> DiskCache = new();

    /// <summary>Drops all cached per-file outlines, called when the engine sheds caches.</summary>
    internal static void ClearCache()
    {
        LoadedCache.Clear();
        DiskCache.Clear();
    }

    /// <summary>The syntax-only outline of the files <paramref name="scope"/> covers, sorted by repository-relative path.</summary>
    /// <param name="generation">The pinned generation whose documents are outlined.</param>
    /// <param name="root">The repository owning the files.</param>
    /// <param name="scope">The files and mode to outline.</param>
    /// <param name="cancellationToken">Cancels the outline.</param>
    /// <param name="innerParallelism">The degree of parallelism the multi-file outline runs at, or null for one loop per logical core. The engine passes its scheduler's inner parallelism here.</param>
    /// <param name="frontend">The frontend backend outlining the frontend files the scope names, or null for C# only.</param>
    /// <exception cref="FuseException">The scope names nothing, matches no C# or frontend file, or matches more than its mode covers.</exception>
    public static async Task<OutlineResult> OutlineAsync(Generation generation, RepoRoot root, OutlineScope scope, CancellationToken cancellationToken, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(scope);
        var timer = Stopwatch.StartNew();
        var typesOnly = scope.Mode == OutlineMode.TypesOnly;
        var frontendFiles = frontend is null
            ? []
            : CollectFrontendFiles(root, scope, cancellationToken);
        var files = ResolveCSharpFiles(generation, root, scope, frontendFiles, cancellationToken);
        var total = files.Count + frontendFiles.Count;
        var limit = typesOnly ? OutlineTargetResolver.MaxFilesTypesOnly : OutlineTargetResolver.MaxFiles;
        if (total > limit)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                typesOnly
                    ? $"outline matches {total} files, more than the {limit} a --types outline covers; name a narrower path"
                    : $"outline matches {total} files, more than the {limit} one outline covers; name a narrower path or pass --types");
        }
        var documentsByPath = BuildDocumentMap(generation.Current, root, files.Count);
        var outlinedSlots = new OutlinedFileResult?[files.Count];
        if (files.Count <= 2)
        {
            for (var i = 0; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                outlinedSlots[i] = await OutlineOneAsync(generation, documentsByPath, files[i], typesOnly, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, files.Count),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount)), CancellationToken = cancellationToken },
                async (i, ct) =>
                {
                    outlinedSlots[i] = await OutlineOneAsync(generation, documentsByPath, files[i], typesOnly, ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }

        var outlined = new List<OutlinedFileResult>(files.Count);
        var types = 0;
        for (var i = 0; i < outlinedSlots.Length; i++)
        {
            if (outlinedSlots[i] is not { } outlinedFile)
                continue;
            outlined.Add(outlinedFile);
            types += CountTypes(outlinedFile.Declarations);
        }

        if (frontend is not null && frontendFiles.Count > 0)
        {
            var text = await frontend.OutlineAsync(root, generation.Graph, frontendFiles, typesOnly, cancellationToken).ConfigureAwait(false);
            var (frontendOutlined, frontendTypes) = ParseFrontendOutline(root, text);
            outlined.AddRange(frontendOutlined);
            types += frontendTypes;
            outlined.Sort((left, right) => string.Compare(left.Path.Relative, right.Path.Relative, StringComparison.Ordinal));
        }

        return new OutlineResult(scope.Mode, outlined.Count, types, timer.ElapsedMilliseconds, outlined);
    }

    /// <summary>The C# files <paramref name="scope"/> covers beside its frontend files, refusing as the resolver refuses.</summary>
    /// <param name="generation">The pinned generation whose graph the resolver reads.</param>
    /// <param name="root">The repository owning the files.</param>
    /// <param name="scope">The files and mode to outline.</param>
    /// <param name="frontendFiles">The frontend files the scope names, which satisfy a scope with no C# match.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <returns>The C# files, sorted by repository-relative path.</returns>
    /// <exception cref="FuseException">The C# part of the scope names nothing suitable and no frontend file satisfied it.</exception>
    private static IReadOnlyList<RepoPath> ResolveCSharpFiles(
        Generation generation,
        RepoRoot root,
        OutlineScope scope,
        IReadOnlyList<RepoPath> frontendFiles,
        CancellationToken cancellationToken)
    {
        var frontendAbsolute = frontendFiles.Select(file => file.Absolute).ToHashSet(StringComparer.Ordinal);
        var csharpPaths = new List<string>();
        foreach (var spec in scope.Paths)
        {
            if (!string.IsNullOrWhiteSpace(spec)
                && !spec.Contains('*') && !spec.Contains('?')
                && AbsoluteOf(root, spec) is { } absolute
                && frontendAbsolute.Contains(absolute))
            {
                continue;
            }

            csharpPaths.Add(spec);
        }

        if (csharpPaths.Count == 0 && string.IsNullOrWhiteSpace(scope.Project) && frontendFiles.Count > 0)
            return [];

        try
        {
            return new OutlineTargetResolver(root, generation.Graph)
                .Resolve(new OutlineScope(csharpPaths, scope.Project, scope.Mode), cancellationToken);
        }
        catch (FuseException e) when (frontendFiles.Count > 0 && IsNoCSharpMatch(e))
        {
            return [];
        }
    }

    /// <summary>True when <paramref name="error"/> refuses a scope for holding no C# file, which frontend files can satisfy.</summary>
    /// <param name="error">The resolver refusal.</param>
    /// <returns>True for the no-C#-file refusals.</returns>
    private static bool IsNoCSharpMatch(FuseException error) =>
        error.Message.Contains("matches no C# file", StringComparison.Ordinal)
        || error.Message.Contains("is a C# file", StringComparison.Ordinal)
        || error.Message.Contains("has no C# file", StringComparison.Ordinal);

    /// <summary>The frontend files <paramref name="scope"/> names: explicit files, directories, and globs, ignoring ignore rules and build output.</summary>
    /// <param name="root">The repository owning the files.</param>
    /// <param name="scope">The files and mode to outline.</param>
    /// <param name="cancellationToken">Cancels the walks.</param>
    /// <returns>The frontend files, de-duplicated and sorted by repository-relative path.</returns>
    private static IReadOnlyList<RepoPath> CollectFrontendFiles(RepoRoot root, OutlineScope scope, CancellationToken cancellationToken)
    {
        var ignore = FuseIgnore.Read(root);
        var collected = new HashSet<RepoPath>();
        List<string>? rootFiles = null;
        foreach (var spec in scope.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(spec))
                continue;
            if (spec.Contains('*') || spec.Contains('?'))
            {
                var relative = Path.IsPathRooted(spec)
                    ? PathRules.UnderRoot(root.Path, spec) ?? spec.Replace('\\', '/')
                    : spec.Replace('\\', '/');
                if (!PathPattern.Normalize(relative, out var pattern))
                    continue;
                rootFiles ??= EnumerateFrontendFiles(root.Path, root);
                foreach (var candidate in rootFiles)
                {
                    var path = root.PathOf(candidate);
                    if (!ignore.Ignores(path) && PathPattern.Matches(pattern, path.Relative))
                        collected.Add(path);
                }

                continue;
            }

            if (AbsoluteOf(root, spec) is not { } absolute || !root.Contains(absolute))
                continue;
            if (Directory.Exists(absolute))
            {
                foreach (var file in EnumerateFrontendFiles(absolute, root))
                {
                    var path = root.PathOf(file);
                    if (!ignore.Ignores(path))
                        collected.Add(path);
                }
            }
            else if (File.Exists(absolute) && PathRules.IsFrontendSource(absolute))
            {
                var path = root.PathOf(absolute);
                if (!ignore.Ignores(path))
                    collected.Add(path);
            }
        }

        return [.. collected.OrderBy(path => path.Relative, StringComparer.Ordinal)];
    }

    /// <summary>Directory names pruned during recursive frontend file walks.</summary>
    private static readonly string[] FrontendSkippedDirectories = [".git", "bin", "obj", "node_modules", ".vs", ".svelte-kit", ".next", "dist"];

    /// <summary>The frontend files under <paramref name="start"/>, pruning build output and dependency directories before descending.</summary>
    /// <param name="start">The absolute directory to walk.</param>
    /// <param name="root">The repository owning the files.</param>
    /// <returns>The absolute frontend file paths found.</returns>
    private static List<string> EnumerateFrontendFiles(string start, RepoRoot root)
    {
        var files = new List<string>();
        if (!Directory.Exists(start))
            return files;
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var directory = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    if (PathRules.IsFrontendSource(file) && !PathRules.IsBuildOutput(root.Path, file))
                        files.Add(file);
                }

                foreach (var sub in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(sub);
                    if (FrontendSkippedDirectories.Any(skip => string.Equals(skip, name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (!PathRules.IsBuildOutput(root.Path, sub))
                        stack.Push(sub);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return files;
    }

    /// <summary><paramref name="spec"/> as an absolute path, reading a relative one from <paramref name="root"/>, or null when it is not a valid path.</summary>
    /// <param name="root">The repository the relative path is read from.</param>
    /// <param name="spec">The path as named.</param>
    /// <returns>The absolute path, or null.</returns>
    private static string? AbsoluteOf(RepoRoot root, string spec)
    {
        try
        {
            return Path.GetFullPath(spec, root.Path);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The declaration kinds a frontend outline line can open with.</summary>
    private static readonly string[] FrontendDeclarationKinds =
        ["class", "interface", "enum", "type", "struct", "record", "function", "const", "let", "var", "namespace", "method", "property", "field", "export"];

    /// <summary>The frontend declaration kinds counted as types in an outline's type count.</summary>
    private static readonly string[] FrontendTypeKinds = ["class", "interface", "enum", "type", "struct", "record"];

    /// <summary>
    ///     Parses the backend outline text: one declaration per line as <c>path:line signature</c>, with the path
    ///     repository-relative or absolute. Lines without that prefix name no file this outliner can place and are
    ///     skipped. Declarations are flat, in the order the worker reports them, grouped by file.
    /// </summary>
    /// <param name="root">The repository owning the files.</param>
    /// <param name="text">The outline text, or null when the backend outlined nothing.</param>
    /// <returns>The outlined frontend files sorted by path, and how many type declarations they hold.</returns>
    private static (List<OutlinedFileResult> Files, int TypeCount) ParseFrontendOutline(RepoRoot root, string? text)
    {
        var byPath = new Dictionary<RepoPath, List<OutlinedDeclarationResult>>();
        var types = 0;
        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(line) || !TryParseFrontendLine(line, out var pathText, out var lineNumber, out var signature))
                    continue;
                RepoPath path;
                try
                {
                    path = root.PathOf(pathText);
                }
                catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
                {
                    continue;
                }

                var kind = DeclarationKindOf(signature);
                if (FrontendTypeKinds.Any(t => string.Equals(t, kind, StringComparison.OrdinalIgnoreCase)))
                    types++;
                if (!byPath.TryGetValue(path, out var declarations))
                    byPath[path] = declarations = [];
                declarations.Add(new OutlinedDeclarationResult(kind, signature, lineNumber, null, [], []));
            }
        }

        var files = byPath
            .OrderBy(pair => pair.Key.Relative, StringComparer.Ordinal)
            .Select(pair => new OutlinedFileResult(pair.Key, null, pair.Value))
            .ToList();
        return (files, types);
    }

    /// <summary>Splits one frontend outline line into its path, 1-based line number, and signature.</summary>
    /// <param name="line">The outline line to read.</param>
    /// <param name="pathText">The path before the line number.</param>
    /// <param name="lineNumber">The 1-based line number.</param>
    /// <param name="signature">The declaration signature after the line number.</param>
    /// <returns>True when the line holds a path, a line number, and a signature.</returns>
    private static bool TryParseFrontendLine(string line, out string pathText, out int lineNumber, out string signature)
    {
        pathText = "";
        lineNumber = 0;
        signature = "";
        var colon = line.LastIndexOf(':');
        while (colon > 0)
        {
            var tail = line[(colon + 1)..].Trim();
            var digits = 0;
            while (digits < tail.Length && char.IsDigit(tail[digits]))
                digits++;
            if (digits > 0
                && digits < tail.Length
                && tail[digits] == ' '
                && int.TryParse(tail[..digits], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out lineNumber)
                && lineNumber >= 1)
            {
                pathText = line[..colon].Trim();
                signature = tail[(digits + 1)..].Trim();
                return pathText.Length > 0 && signature.Length > 0;
            }

            colon = colon > 0 ? line.LastIndexOf(':', colon - 1) : -1;
        }

        return false;
    }

    /// <summary>The declaration kind a frontend signature opens with, or <c>declaration</c> when it opens with another word.</summary>
    /// <param name="signature">The declaration signature to read.</param>
    /// <returns>The first word when it names a declaration kind, else <c>declaration</c>.</returns>
    private static string DeclarationKindOf(string signature)
    {
        var separator = signature.IndexOfAny([' ', '\t', '(']);
        var first = separator > 0 ? signature[..separator] : signature;
        return FrontendDeclarationKinds.Any(k => string.Equals(k, first, StringComparison.OrdinalIgnoreCase))
            ? first.ToLowerInvariant()
            : "declaration";
    }

    /// <summary>Outlines one file using its loaded document or disk file, reusing the bounded cache when unchanged.</summary>
    private static async Task<OutlinedFileResult?> OutlineOneAsync(
        Generation generation,
        Dictionary<RepoPath, Document>? documentsByPath,
        RepoPath file,
        bool typesOnly,
        CancellationToken cancellationToken)
    {
        Document? document = null;
        if (documentsByPath is not null)
            documentsByPath.TryGetValue(file, out document);
        if (document is null)
        {
            foreach (var id in generation.Current.GetDocumentIdsWithFilePath(file.Absolute))
            {
                document = generation.Current.GetDocument(id);
                if (document is not null)
                    break;
            }
        }

        if (document is not null)
        {
            var version = await document.GetTextVersionAsync(cancellationToken).ConfigureAwait(false);
            var key = (document.Id, version, typesOnly);
            if (LoadedCache.TryGetValue(key, out var cachedLoaded))
                return cachedLoaded;
            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null)
                return null;
            var outlined = OutlineTree(file, tree, typesOnly, cancellationToken);
            if (LoadedCache.Count >= MaxCacheEntries)
                LoadedCache.Clear();
            LoadedCache[key] = outlined;
            return outlined;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(file.Absolute);
            if (!info.Exists)
                return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var writeTicks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        var cacheable = (DateTime.UtcNow - info.LastWriteTimeUtc) >= TimeSpan.FromSeconds(2);
        var diskKey = (file.Absolute, writeTicks, length, typesOnly);
        if (cacheable && DiskCache.TryGetValue(diskKey, out var cachedDisk))
            return cachedDisk;

        string text;
        try
        {
            text = await File.ReadAllTextAsync(file.Absolute, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var parsed = CSharpSyntaxTree.ParseText(text, path: file.Absolute, cancellationToken: cancellationToken);
        var result = OutlineTree(file, parsed, typesOnly, cancellationToken);
        if (cacheable)
        {
            if (DiskCache.Count >= MaxCacheEntries)
                DiskCache.Clear();
            DiskCache[diskKey] = result;
        }

        return result;
    }

    /// <summary>O(1) lookup from repository path to loaded Roslyn document when outlining multiple files.</summary>
    private static Dictionary<RepoPath, Document>? BuildDocumentMap(Solution solution, RepoRoot root, int fileCount)
    {
        if (fileCount <= 4)
            return null;
        var map = new Dictionary<RepoPath, Document>();
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not null)
                    map.TryAdd(root.PathOf(document.FilePath), document);
            }
        }

        return map.Count == 0 ? null : map;
    }

    /// <summary>The outline of the one file <paramref name="tree"/> parses.</summary>
    private static OutlinedFileResult OutlineTree(RepoPath file, SyntaxTree tree, bool typesOnly, CancellationToken cancellationToken)
    {
        var compilationRoot = tree.GetCompilationUnitRoot(cancellationToken);
        string? primary = null;
        var declarations = new List<OutlinedDeclarationResult>();
        foreach (var member in compilationRoot.Members)
        {
            if (member is BaseNamespaceDeclarationSyntax ns)
            {
                primary ??= Dotted(ns.Name);
                foreach (var nested in ns.Members)
                    AddDeclaration(nested, tree, typesOnly, declarations);
                continue;
            }

            AddDeclaration(member, tree, typesOnly, declarations);
        }

        return new OutlinedFileResult(file, primary, declarations);
    }

    /// <summary>Adds the outline of a top-level declaration; anything that declares no surface is skipped.</summary>
    private static void AddDeclaration(MemberDeclarationSyntax member, SyntaxTree tree, bool typesOnly, List<OutlinedDeclarationResult> into)
    {
        var outlined = member switch
        {
            BaseTypeDeclarationSyntax type => OutlineType(type, tree, typesOnly),
            DelegateDeclarationSyntax delegateDeclaration => new OutlinedDeclarationResult(
                "delegate",
                Signature(Flat(delegateDeclaration.Modifiers), "delegate", SingleLine(delegateDeclaration.ReturnType.ToString()), delegateDeclaration.Identifier.Text, delegateDeclaration.TypeParameterList, delegateDeclaration.ParameterList, null, delegateDeclaration.ConstraintClauses),
                LineOf(tree, delegateDeclaration),
                typesOnly ? null : DocSummaryOf(delegateDeclaration),
                typesOnly ? [] : AttributesOf(delegateDeclaration),
                []),
            _ => null,
        };
        if (outlined is not null)
            into.Add(outlined);
    }

    /// <summary>The outline of a type and, except in types-only mode, the members declared in its body.</summary>
    private static OutlinedDeclarationResult OutlineType(BaseTypeDeclarationSyntax type, SyntaxTree tree, bool typesOnly)
    {
        var members = new List<OutlinedDeclarationResult>();
        if (typesOnly)
        {
            if (type is TypeDeclarationSyntax nestedOwner)
            {
                foreach (var member in nestedOwner.Members)
                {
                    if (member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
                        AddDeclaration(member, tree, typesOnly: true, members);
                }
            }
        }
        else if (type is EnumDeclarationSyntax enumDeclaration)
        {
            foreach (var member in enumDeclaration.Members)
                AddMember(member, tree, members);
        }
        else if (type is TypeDeclarationSyntax typeDeclaration)
        {
            foreach (var member in typeDeclaration.Members)
                AddMember(member, tree, members);
        }

        string signature;
        if (type is ExtensionBlockDeclarationSyntax extension)
        {
            signature = Signature(Flat(extension.Modifiers), "extension", "", "", null, extension.ParameterList, null, []);
        }
        else if (type is TypeDeclarationSyntax typeDeclaration)
        {
            signature = Signature(Flat(type.Modifiers), TypeKeyword(type), "", type.Identifier.Text, typeDeclaration.TypeParameterList, typeDeclaration.ParameterList, type.BaseList, typeDeclaration.ConstraintClauses);
        }
        else
        {
            signature = Signature(Flat(type.Modifiers), TypeKeyword(type), "", type.Identifier.Text, null, null, type.BaseList, []);
        }

        return new OutlinedDeclarationResult(
            KindOf(type),
            signature,
            LineOf(tree, type),
            typesOnly ? null : DocSummaryOf(type),
            typesOnly ? [] : AttributesOf(type),
            members);
    }

    /// <summary>Adds the outline of one member; destructors and anything without a signature are skipped.</summary>
    private static void AddMember(MemberDeclarationSyntax member, SyntaxTree tree, List<OutlinedDeclarationResult> into)
    {
        switch (member)
        {
            case BaseTypeDeclarationSyntax nested:
                into.Add(OutlineType(nested, tree, typesOnly: false));
                break;
            case DelegateDeclarationSyntax delegateDeclaration:
                into.Add(new OutlinedDeclarationResult(
                    "delegate",
                    Signature(Flat(delegateDeclaration.Modifiers), "delegate", SingleLine(delegateDeclaration.ReturnType.ToString()), delegateDeclaration.Identifier.Text, delegateDeclaration.TypeParameterList, delegateDeclaration.ParameterList, null, delegateDeclaration.ConstraintClauses),
                    LineOf(tree, delegateDeclaration),
                    DocSummaryOf(delegateDeclaration),
                    AttributesOf(delegateDeclaration),
                    []));
                break;
            case MethodDeclarationSyntax method:
                into.Add(new OutlinedDeclarationResult(
                    "method",
                    Signature(Flat(method.Modifiers), "", SingleLine(method.ReturnType.ToString()), Explicit(method.ExplicitInterfaceSpecifier) + method.Identifier.Text, method.TypeParameterList, method.ParameterList, null, method.ConstraintClauses),
                    LineOf(tree, method),
                    DocSummaryOf(method),
                    AttributesOf(method),
                    []));
                break;
            case ConstructorDeclarationSyntax constructor:
                into.Add(new OutlinedDeclarationResult(
                    "constructor",
                    Signature(Flat(constructor.Modifiers), "", "", constructor.Identifier.Text, null, constructor.ParameterList, null, []),
                    LineOf(tree, constructor),
                    DocSummaryOf(constructor),
                    AttributesOf(constructor),
                    []));
                break;
            case PropertyDeclarationSyntax property:
                into.Add(new OutlinedDeclarationResult(
                    "property",
                    Signature(Flat(property.Modifiers), "", SingleLine(property.Type.ToString()), Explicit(property.ExplicitInterfaceSpecifier) + property.Identifier.Text, null, null, null, []) + " " + AccessorShape(property.AccessorList),
                    LineOf(tree, property),
                    DocSummaryOf(property),
                    AttributesOf(property),
                    []));
                break;
            case IndexerDeclarationSyntax indexer:
                into.Add(new OutlinedDeclarationResult(
                    "indexer",
                    Signature(Flat(indexer.Modifiers), "", SingleLine(indexer.Type.ToString()), "this", null, indexer.ParameterList, null, []) + " " + AccessorShape(indexer.AccessorList),
                    LineOf(tree, indexer),
                    DocSummaryOf(indexer),
                    AttributesOf(indexer),
                    []));
                break;
            case EventDeclarationSyntax evt:
                into.Add(new OutlinedDeclarationResult(
                    "event",
                    Signature(Flat(evt.Modifiers), "event", SingleLine(evt.Type.ToString()), Explicit(evt.ExplicitInterfaceSpecifier) + evt.Identifier.Text, null, null, null, []) + (evt.AccessorList is null ? "" : " " + AccessorShape(evt.AccessorList)),
                    LineOf(tree, evt),
                    DocSummaryOf(evt),
                    AttributesOf(evt),
                    []));
                break;
            case EventFieldDeclarationSyntax eventField:
                foreach (var variable in eventField.Declaration.Variables)
                {
                    into.Add(new OutlinedDeclarationResult(
                        "event",
                        Signature(Flat(eventField.Modifiers), "event", SingleLine(eventField.Declaration.Type.ToString()), variable.Identifier.Text, null, null, null, []),
                        LineOf(tree, variable),
                        DocSummaryOf(eventField),
                        AttributesOf(eventField),
                        []));
                }

                break;
            case FieldDeclarationSyntax field:
                AddField(field, tree, into);
                break;
            case OperatorDeclarationSyntax op:
                into.Add(new OutlinedDeclarationResult(
                    "operator",
                    Signature(Flat(op.Modifiers), "", SingleLine(op.ReturnType.ToString()) + " operator", Checked(op.CheckedKeyword) + op.OperatorToken.Text, null, op.ParameterList, null, []),
                    LineOf(tree, op),
                    DocSummaryOf(op),
                    AttributesOf(op),
                    []));
                break;
            case ConversionOperatorDeclarationSyntax conversion:
                into.Add(new OutlinedDeclarationResult(
                    "operator",
                    Signature(Flat(conversion.Modifiers), "operator", (conversion.ImplicitOrExplicitKeyword.Text + " " + Checked(conversion.CheckedKeyword)).Trim(), SingleLine(conversion.Type.ToString()), null, conversion.ParameterList, null, []),
                    LineOf(tree, conversion),
                    DocSummaryOf(conversion),
                    AttributesOf(conversion),
                    []));
                break;
            case EnumMemberDeclarationSyntax enumMember:
                into.Add(new OutlinedDeclarationResult(
                    "enummember",
                    enumMember.Identifier.Text + (enumMember.EqualsValue is null ? "" : " " + SingleLine(enumMember.EqualsValue.ToString())),
                    LineOf(tree, enumMember),
                    DocSummaryOf(enumMember),
                    AttributesOf(enumMember),
                    []));
                break;
            default:
                break;
        }
    }

    /// <summary>Adds one outline per variable of a field: constants always, other fields unless private and undocumented.</summary>
    private static void AddField(FieldDeclarationSyntax field, SyntaxTree tree, List<OutlinedDeclarationResult> into)
    {
        var isConst = field.Modifiers.Any(SyntaxKind.ConstKeyword);
        var isPrivate = field.Modifiers.Any(SyntaxKind.PrivateKeyword);
        if (!isConst && isPrivate && field.AttributeLists.Count == 0 && DocSummaryOf(field) is null)
            return;
        foreach (var variable in field.Declaration.Variables)
        {
            into.Add(new OutlinedDeclarationResult(
                isConst ? "const" : "field",
                Signature(Flat(field.Modifiers), "", SingleLine(field.Declaration.Type.ToString()), variable.Identifier.Text, null, null, null, []) + (isConst && variable.Initializer is not null ? " " + SingleLine(variable.Initializer.ToString()) : ""),
                LineOf(tree, variable),
                DocSummaryOf(field),
                AttributesOf(field),
                []));
        }
    }

    /// <summary>The declaration kind word: class, record, struct, interface, enum, delegate, or extension.</summary>
    private static string KindOf(BaseTypeDeclarationSyntax type) => type switch
    {
        RecordDeclarationSyntax => "record",
        ClassDeclarationSyntax => "class",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        ExtensionBlockDeclarationSyntax => "extension",
        _ => "type",
    };

    /// <summary>The type keyword as written: class, record, record class, record struct, struct, interface, enum, or extension.</summary>
    private static string TypeKeyword(BaseTypeDeclarationSyntax type) => type switch
    {
        RecordDeclarationSyntax record => record.ClassOrStructKeyword.Text.Length == 0 ? "record" : "record " + record.ClassOrStructKeyword.Text,
        ClassDeclarationSyntax => "class",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        ExtensionBlockDeclarationSyntax => "extension",
        _ => "type",
    };

    /// <summary>The signature words joined with single spaces: modifiers, keyword, return type, name, generics, parameters, base list, and constraints.</summary>
    private static string Signature(string modifiers, string keyword, string returns, string name, TypeParameterListSyntax? typeParameters, BaseParameterListSyntax? parameters, BaseListSyntax? bases, IEnumerable<TypeParameterConstraintClauseSyntax> constraints)
    {
        var parts = new List<string>();
        if (modifiers.Length > 0)
            parts.Add(modifiers);
        if (keyword.Length > 0)
            parts.Add(keyword);
        if (returns.Length > 0)
            parts.Add(returns);
        var target = name;
        if (typeParameters is not null)
            target += SingleLine(typeParameters.ToString());
        if (parameters is not null)
            target += SingleLine(parameters.ToString());
        if (target.Length > 0)
            parts.Add(target);
        if (bases is not null)
            parts.Add(SingleLine(bases.ToString()));
        foreach (var constraint in constraints)
            parts.Add(SingleLine(constraint.ToString()));
        return string.Join(" ", parts);
    }

    /// <summary>The accessor shape of a property, indexer, or custom event: <c>{ get; }</c>, <c>{ get; private set; }</c>, or <c>{ get; init; }</c>.</summary>
    private static string AccessorShape(AccessorListSyntax? accessors)
    {
        if (accessors is null)
            return "{ get; }";
        var shapes = new List<string>();
        foreach (var accessor in accessors.Accessors)
        {
            var head = Flat(accessor.Modifiers);
            shapes.Add((head.Length == 0 ? "" : head + " ") + accessor.Keyword.Text + ";");
        }

        return "{ " + string.Join(" ", shapes) + " }";
    }

    /// <summary>The attributes on a declaration, one <c>[Name(args)]</c> string per attribute.</summary>
    private static List<string> AttributesOf(MemberDeclarationSyntax member)
    {
        var attributes = new List<string>();
        foreach (var list in member.AttributeLists)
        {
            foreach (var attribute in list.Attributes)
                attributes.Add("[" + SingleLine(attribute.ToString()) + "]");
        }

        return attributes;
    }

    /// <summary>The condensed XML doc summary and specification tags of a declaration, or null when it has none.</summary>
    private static string? DocSummaryOf(SyntaxNode node)
    {
        foreach (var trivia in node.GetLeadingTrivia())
        {
            if (trivia.GetStructure() is not DocumentationCommentTriviaSyntax comment)
                continue;
            var parts = new List<string>();
            foreach (var content in comment.Content)
            {
                if (content is not XmlElementSyntax element || element.StartTag is null)
                    continue;
                var tag = SingleLine(element.StartTag.Name.ToString());
                if (tag is not ("summary" or "implements" or "follows"))
                    continue;
                var text = SingleLine(string.Concat(element.Content.OfType<XmlTextSyntax>().SelectMany(t => t.TextTokens).Select(t => t.Text)));
                if (text.Length == 0)
                    continue;
                parts.Add(tag == "summary" ? text : "<" + tag + "> " + text);
            }

            return parts.Count == 0 ? null : string.Join(" ", parts);
        }

        return null;
    }

    /// <summary>How many declared types the outline holds, counting nested types but not extension blocks.</summary>
    private static int CountTypes(IReadOnlyList<OutlinedDeclarationResult> declarations)
    {
        var count = 0;
        foreach (var declaration in declarations)
        {
            if (declaration.Kind is "class" or "record" or "struct" or "interface" or "enum" or "delegate")
                count++;
            count += CountTypes(declaration.Members);
        }

        return count;
    }

    /// <summary>The 1-based line number of <paramref name="node"/>'s declaration header (past any attribute lists) in <paramref name="tree"/>.</summary>
    private static int LineOf(SyntaxTree tree, SyntaxNode node)
    {
        var span = node is MemberDeclarationSyntax { AttributeLists.Count: > 0 } member
            ? member.AttributeLists[^1].GetLastToken().GetNextToken().Span
            : node.Span;
        return tree.GetLineSpan(span).StartLinePosition.Line + 1;
    }

    /// <summary>An explicit interface qualifier as written, with a trailing dot, or empty.</summary>
    private static string Explicit(ExplicitInterfaceSpecifierSyntax? specifier) =>
        specifier is null ? "" : SingleLine(specifier.ToString());

    /// <summary>A checked operator marker, or empty.</summary>
    private static string Checked(SyntaxToken keyword) =>
        keyword.IsKind(SyntaxKind.CheckedKeyword) ? "checked " : "";

    /// <summary>A namespace name with its trivia removed, <c>A.B</c> however it is spaced.</summary>
    private static string Dotted(NameSyntax name) =>
        string.Concat(name.DescendantTokens().Select(t => t.Text));

    /// <summary>The node's tokens separated by single spaces.</summary>
    private static string Flat(SyntaxNode? node)
    {
        if (node is null)
            return "";
        var builder = new StringBuilder();
        foreach (var token in node.DescendantTokens())
        {
            if (builder.Length > 0)
                builder.Append(' ');
            builder.Append(token.Text);
        }

        return builder.ToString();
    }

    /// <summary>Modifiers separated by single spaces.</summary>
    private static string Flat(SyntaxTokenList tokens) =>
        string.Join(" ", tokens.Select(t => t.Text));

    /// <summary><paramref name="text"/> on one line: every whitespace run reads as one space, with no leading or trailing space.</summary>
    private static string SingleLine(string text)
    {
        if (text.Length == 0)
            return text;
        var clean = text[0] != ' ' && text[^1] != ' ';
        if (clean)
        {
            var prevSpace = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c is '\t' or '\r' or '\n')
                {
                    clean = false;
                    break;
                }

                if (c == ' ')
                {
                    if (prevSpace)
                    {
                        clean = false;
                        break;
                    }

                    prevSpace = true;
                }
                else
                {
                    prevSpace = false;
                }
            }
        }

        if (clean)
            return text;
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
            {
                pendingSpace = true;
            }
            else
            {
                if (pendingSpace && builder.Length > 0)
                    builder.Append(' ');
                pendingSpace = false;
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
