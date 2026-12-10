using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Judge.Merge;

/// <summary>
///     Merges one C# file three ways from its syntax trees, so the judge can combine candidates whose text hunks
///     overlap without reporting a conflict. Added using directives merge as a deduplicated union in canonical
///     order, distinct members added to the same type merge, and statements appended to the same method body merge
///     in candidate order. Two candidates that change the same existing member in different ways conflict, and the
///     reason names that member and its line range in the base text. The merge is deterministic: the same three
///     texts always give the same result.
/// </summary>
internal static class AstThreeWayMerger
{
    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    /// <summary>
    ///     Attempts to merge <paramref name="incomingText"/> into <paramref name="currentText"/>, both read against
    ///     <paramref name="baseText"/>, so the result holds both candidates' changes where they touch different
    ///     usings, members or appended statements.
    /// </summary>
    /// <param name="baseText">The file both candidates started from.</param>
    /// <param name="currentText">The file with the candidates merged so far applied.</param>
    /// <param name="incomingText">The file with the next candidate applied to the base.</param>
    /// <param name="filePath">The file the texts hold, named in a conflict reason and required to end in <c>.cs</c>.</param>
    /// <returns>The merged text, or the conflict reason when the texts change the same member in different ways.</returns>
    public static SemanticMergeResult TryMerge(string baseText, string currentText, string incomingText, string filePath)
    {
        if (baseText is null || currentText is null || incomingText is null || filePath is null)
            return new SemanticMergeResult(false, null, "one of the texts to merge is missing");
        if (!filePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return new SemanticMergeResult(false, null, $"'{filePath}' is not a C# source file");
        var (baseRoot, baseParses) = Parse(baseText, filePath);
        var (currentRoot, currentParses) = Parse(currentText, filePath);
        var (incomingRoot, incomingParses) = Parse(incomingText, filePath);
        if (!baseParses || !currentParses || !incomingParses)
            return new SemanticMergeResult(false, null, $"one text of '{filePath}' does not parse");
        var session = new Session(filePath);
        var (merged, conflict) = session.MergeNodes(baseRoot, currentRoot, incomingRoot, null);
        if (conflict is not null || merged is null)
            return new SemanticMergeResult(false, null, conflict ?? $"both candidates change '{filePath}' in a way that cannot merge");
        var text = merged.ToFullString();
        var (_, mergedParses) = Parse(text, filePath);
        if (!mergedParses)
            return new SemanticMergeResult(false, null, $"the merge of '{filePath}' does not parse");
        return new SemanticMergeResult(true, text, null);
    }

    /// <summary>Parses one text, and whether it parses without a syntax error.</summary>
    /// <param name="text">The text to parse.</param>
    /// <param name="filePath">The path the text is read as, for line spans.</param>
    /// <returns>The compilation unit and whether it holds no syntax error.</returns>
    private static (CompilationUnitSyntax Root, bool Parses) Parse(string text, string filePath)
    {
        var tree = CSharpSyntaxTree.ParseText(text, ParseOptions, filePath);
        var parses = !tree.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return (tree.GetCompilationUnitRoot(), parses);
    }

    /// <summary>One merge, holding the file path its conflict reasons name.</summary>
    private sealed class Session
    {
        /// <summary>How many cells the longest common subsequence holds at most before it stops matching.</summary>
        private const int MaxLcsCells = 4_000_000;

        private readonly string _filePath;

        /// <param name="filePath">The file the texts hold, named in a conflict reason.</param>
        public Session(string filePath) => _filePath = filePath;

        /// <summary>
        ///     Merges one node three ways. A node only one side changed is that side's node, a node both sides
        ///     changed the same way is taken once, and a node both sides changed differently merges only where
        ///     its kind holds lists that merge: a type's members, a method's body statements, a property's
        ///     accessors, a namespace's members and usings.
        /// </summary>
        /// <param name="baseNode">The node in the base text.</param>
        /// <param name="currentNode">The node with the candidates merged so far.</param>
        /// <param name="incomingNode">The node with the next candidate applied.</param>
        /// <param name="contextName">The enclosing member of a statement, for a conflict inside it.</param>
        /// <returns>The merged node, or the conflict reason naming the base member that conflicted.</returns>
        public (SyntaxNode? Merged, string? Conflict) MergeNodes(SyntaxNode baseNode, SyntaxNode currentNode, SyntaxNode incomingNode, string? contextName)
        {
            if (Key(currentNode) == Key(incomingNode))
                return (currentNode, null);
            if (Key(currentNode) == Key(baseNode))
                return (incomingNode, null);
            if (Key(incomingNode) == Key(baseNode))
                return (currentNode, null);
            if (!currentNode.IsKind(baseNode.Kind()) || !incomingNode.IsKind(baseNode.Kind()))
                return (null, ConflictReason(DisplayName(baseNode, contextName), baseNode));
            switch ((baseNode, currentNode, incomingNode))
            {
                case (CompilationUnitSyntax b, CompilationUnitSyntax c, CompilationUnitSyntax i):
                    return MergeCompilationUnit(b, c, i);
                case (NamespaceDeclarationSyntax b, NamespaceDeclarationSyntax c, NamespaceDeclarationSyntax i):
                    return MergeNamespace(b, c, i);
                case (FileScopedNamespaceDeclarationSyntax b, FileScopedNamespaceDeclarationSyntax c, FileScopedNamespaceDeclarationSyntax i):
                    return MergeFileScopedNamespace(b, c, i);
                case (EnumDeclarationSyntax b, EnumDeclarationSyntax c, EnumDeclarationSyntax i):
                    return MergeEnum(b, c, i);
                case (ClassDeclarationSyntax b, ClassDeclarationSyntax c, ClassDeclarationSyntax i):
                    return MergeTypeMembers(b, c, i, static type => type.Members, static (type, members) => type.WithMembers(members));
                case (StructDeclarationSyntax b, StructDeclarationSyntax c, StructDeclarationSyntax i):
                    return MergeTypeMembers(b, c, i, static type => type.Members, static (type, members) => type.WithMembers(members));
                case (InterfaceDeclarationSyntax b, InterfaceDeclarationSyntax c, InterfaceDeclarationSyntax i):
                    return MergeTypeMembers(b, c, i, static type => type.Members, static (type, members) => type.WithMembers(members));
                case (RecordDeclarationSyntax b, RecordDeclarationSyntax c, RecordDeclarationSyntax i):
                    return MergeTypeMembers(b, c, i, static type => type.Members, static (type, members) => type.WithMembers(members));
                case (MethodDeclarationSyntax b, MethodDeclarationSyntax c, MethodDeclarationSyntax i):
                    return MergeBodyMember(b, c, i, DisplayName(b, null));
                case (ConstructorDeclarationSyntax b, ConstructorDeclarationSyntax c, ConstructorDeclarationSyntax i):
                    return MergeBodyMember(b, c, i, DisplayName(b, null));
                case (DestructorDeclarationSyntax b, DestructorDeclarationSyntax c, DestructorDeclarationSyntax i):
                    return MergeBodyMember(b, c, i, DisplayName(b, null));
                case (OperatorDeclarationSyntax b, OperatorDeclarationSyntax c, OperatorDeclarationSyntax i):
                    return MergeBodyMember(b, c, i, DisplayName(b, null));
                case (ConversionOperatorDeclarationSyntax b, ConversionOperatorDeclarationSyntax c, ConversionOperatorDeclarationSyntax i):
                    return MergeBodyMember(b, c, i, DisplayName(b, null));
                case (PropertyDeclarationSyntax b, PropertyDeclarationSyntax c, PropertyDeclarationSyntax i):
                    return MergeAccessorMember(b, c, i, static property => property.AccessorList, DisplayName(b, null));
                case (IndexerDeclarationSyntax b, IndexerDeclarationSyntax c, IndexerDeclarationSyntax i):
                    return MergeAccessorMember(b, c, i, static indexer => indexer.AccessorList, DisplayName(b, null));
                case (EventDeclarationSyntax b, EventDeclarationSyntax c, EventDeclarationSyntax i):
                    return MergeAccessorMember(b, c, i, static @event => @event.AccessorList, DisplayName(b, null));
                case (LocalFunctionStatementSyntax b, LocalFunctionStatementSyntax c, LocalFunctionStatementSyntax i):
                    return MergeBodyMember(b, c, i, DisplayName(b, null));
                case (BlockSyntax b, BlockSyntax c, BlockSyntax i):
                    var (statements, statementConflict) = MergeSequence<StatementSyntax>(
                        b.Statements.ToList(), c.Statements.ToList(), i.Statements.ToList(),
                        (baseStatement, currentStatement, incomingStatement) => MergeStatementPair(baseStatement, currentStatement, incomingStatement, contextName),
                        contextName);
                    if (statementConflict is not null)
                        return (null, statementConflict);
                    return (c.WithStatements(ToSyntaxList(statements!)), null);
                case (AttributeListSyntax b, AttributeListSyntax c, AttributeListSyntax i):
                    var (attributes, attributeConflict) = MergeSequence<AttributeSyntax>(
                        b.Attributes.ToList(), c.Attributes.ToList(), i.Attributes.ToList(),
                        (baseAttribute, currentAttribute, incomingAttribute) => ((AttributeSyntax?)null, ConflictReason(DisplayName(baseAttribute, null), baseAttribute)),
                        null);
                    if (attributeConflict is not null)
                        return (null, attributeConflict);
                    return (c.WithAttributes(SyntaxFactory.SeparatedList(attributes!)), null);
                case (AccessorListSyntax b, AccessorListSyntax c, AccessorListSyntax i):
                    var (accessors, accessorConflict) = MergeSequence<AccessorDeclarationSyntax>(
                        b.Accessors.ToList(), c.Accessors.ToList(), i.Accessors.ToList(),
                        (baseAccessor, currentAccessor, incomingAccessor) => MergeAccessorPair(baseAccessor, currentAccessor, incomingAccessor, DisplayName(baseAccessor, contextName)),
                        contextName);
                    if (accessorConflict is not null)
                        return (null, accessorConflict);
                    return (c.WithAccessors(ToSyntaxList(accessors!)), null);
                default:
                    return (null, ConflictReason(DisplayName(baseNode, contextName), baseNode));
            }
        }

        /// <summary>Merges a compilation unit: its usings as a sorted union, its attributes, and its members.</summary>
        /// <param name="baseUnit">The unit in the base text.</param>
        /// <param name="currentUnit">The unit with the candidates merged so far.</param>
        /// <param name="incomingUnit">The unit with the next candidate applied.</param>
        /// <returns>The merged unit, or the conflict reason.</returns>
        private (SyntaxNode? Merged, string? Conflict) MergeCompilationUnit(CompilationUnitSyntax baseUnit, CompilationUnitSyntax currentUnit, CompilationUnitSyntax incomingUnit)
        {
            var (usings, usingConflict) = MergeUsings(baseUnit.Usings.ToList(), currentUnit.Usings.ToList(), incomingUnit.Usings.ToList());
            if (usingConflict is not null)
                return (null, usingConflict);
            var (attributes, attributeConflict) = MergeSequence<AttributeListSyntax>(
                baseUnit.AttributeLists.ToList(), currentUnit.AttributeLists.ToList(), incomingUnit.AttributeLists.ToList(),
                (baseList, currentList, incomingList) => MergeAttributeListPair(baseList, currentList, incomingList),
                null);
            if (attributeConflict is not null)
                return (null, attributeConflict);
            var (members, memberConflict) = MergeSequence<MemberDeclarationSyntax>(
                baseUnit.Members.ToList(), currentUnit.Members.ToList(), incomingUnit.Members.ToList(),
                (baseMember, currentMember, incomingMember) => MergeMemberPair(baseMember, currentMember, incomingMember, null),
                null);
            if (memberConflict is not null)
                return (null, memberConflict);
            var merged = currentUnit
                .WithUsings(usings)
                .WithAttributeLists(ToSyntaxList(attributes!))
                .WithMembers(ToSyntaxList(members!));
            return (merged, null);
        }

        /// <summary>Merges a block-scoped namespace: its usings as a sorted union and its members.</summary>
        /// <param name="baseNamespace">The namespace in the base text.</param>
        /// <param name="currentNamespace">The namespace with the candidates merged so far.</param>
        /// <param name="incomingNamespace">The namespace with the next candidate applied.</param>
        /// <returns>The merged namespace, or the conflict reason.</returns>
        private (SyntaxNode? Merged, string? Conflict) MergeNamespace(NamespaceDeclarationSyntax baseNamespace, NamespaceDeclarationSyntax currentNamespace, NamespaceDeclarationSyntax incomingNamespace)
        {
            var shell = ChooseShell(Key(baseNamespace.Name), Key(currentNamespace.Name), Key(incomingNamespace.Name), currentNamespace, incomingNamespace);
            if (shell is null)
                return (null, ConflictReason(DisplayName(baseNamespace, null), baseNamespace));
            var (usings, usingConflict) = MergeUsings(baseNamespace.Usings.ToList(), currentNamespace.Usings.ToList(), incomingNamespace.Usings.ToList());
            if (usingConflict is not null)
                return (null, usingConflict);
            var namespaceName = DisplayName(baseNamespace, null);
            var (members, memberConflict) = MergeSequence<MemberDeclarationSyntax>(
                baseNamespace.Members.ToList(), currentNamespace.Members.ToList(), incomingNamespace.Members.ToList(),
                (baseMember, currentMember, incomingMember) => MergeMemberPair(baseMember, currentMember, incomingMember, namespaceName),
                namespaceName);
            if (memberConflict is not null)
                return (null, memberConflict);
            return (shell.WithUsings(usings).WithMembers(ToSyntaxList(members!)), null);
        }

        /// <summary>Merges a file-scoped namespace: its name, its usings as a sorted union, and its members.</summary>
        private (SyntaxNode? Merged, string? Conflict) MergeFileScopedNamespace(FileScopedNamespaceDeclarationSyntax baseNamespace, FileScopedNamespaceDeclarationSyntax currentNamespace, FileScopedNamespaceDeclarationSyntax incomingNamespace)
        {
            var shell = ChooseShell(Key(baseNamespace.Name), Key(currentNamespace.Name), Key(incomingNamespace.Name), currentNamespace, incomingNamespace);
            if (shell is null)
                return (null, ConflictReason(DisplayName(baseNamespace, null), baseNamespace));
            var (usings, usingConflict) = MergeUsings(baseNamespace.Usings.ToList(), currentNamespace.Usings.ToList(), incomingNamespace.Usings.ToList());
            if (usingConflict is not null)
                return (null, usingConflict);
            var namespaceName = DisplayName(baseNamespace, null);
            var (members, memberConflict) = MergeSequence<MemberDeclarationSyntax>(
                baseNamespace.Members.ToList(), currentNamespace.Members.ToList(), incomingNamespace.Members.ToList(),
                (baseMember, currentMember, incomingMember) => MergeMemberPair(baseMember, currentMember, incomingMember, namespaceName),
                namespaceName);
            if (memberConflict is not null)
                return (null, memberConflict);
            return (shell.WithUsings(usings).WithMembers(ToSyntaxList(members!)), null);
        }

        /// <summary>
        ///     Merges a type declaration's members. The header (the type keyword, name, parameter list and base
        ///     list) must be one side's header or a header both sides share; the members merge as a sequence.
        /// </summary>
        /// <typeparam name="T">The concrete type declaration kind.</typeparam>
        /// <param name="baseType">The type in the base text.</param>
        /// <param name="currentType">The type with the candidates merged so far.</param>
        /// <param name="incomingType">The type with the next candidate applied.</param>
        /// <param name="membersOf">Reads a type's members.</param>
        /// <param name="withMembers">Writes merged members back on a type.</param>
        /// <returns>The merged type, or the conflict reason.</returns>
        private (SyntaxNode? Merged, string? Conflict) MergeTypeMembers<T>(
            T baseType, T currentType, T incomingType,
            Func<T, SyntaxList<MemberDeclarationSyntax>> membersOf,
            Func<T, SyntaxList<MemberDeclarationSyntax>, T> withMembers)
            where T : BaseTypeDeclarationSyntax
        {
            var shell = ChooseShell(Key(withMembers(baseType, default)), Key(withMembers(currentType, default)), Key(withMembers(incomingType, default)), currentType, incomingType);
            if (shell is null)
                return (null, ConflictReason(DisplayName(baseType, null), baseType));
            var typeName = DisplayName(baseType, null);
            var (members, conflict) = MergeSequence<MemberDeclarationSyntax>(
                membersOf(baseType).ToList(), membersOf(currentType).ToList(), membersOf(incomingType).ToList(),
                (baseMember, currentMember, incomingMember) => MergeMemberPair(baseMember, currentMember, incomingMember, typeName),
                typeName);
            if (conflict is not null)
                return (null, conflict);
            return (withMembers(shell, ToSyntaxList(members!)), null);
        }

        /// <summary>Merges an enum declaration's members under one side's header or a shared header.</summary>
        /// <param name="baseEnum">The enum in the base text.</param>
        /// <param name="currentEnum">The enum with the candidates merged so far.</param>
        /// <param name="incomingEnum">The enum with the next candidate applied.</param>
        /// <returns>The merged enum, or the conflict reason.</returns>
        private (SyntaxNode? Merged, string? Conflict) MergeEnum(EnumDeclarationSyntax baseEnum, EnumDeclarationSyntax currentEnum, EnumDeclarationSyntax incomingEnum)
        {
            var shell = ChooseShell(
                Key(baseEnum.WithMembers(default)), Key(currentEnum.WithMembers(default)), Key(incomingEnum.WithMembers(default)),
                currentEnum, incomingEnum);
            if (shell is null)
                return (null, ConflictReason(DisplayName(baseEnum, null), baseEnum));
            var enumName = DisplayName(baseEnum, null);
            var (members, conflict) = MergeSequence<EnumMemberDeclarationSyntax>(
                baseEnum.Members.ToList(), currentEnum.Members.ToList(), incomingEnum.Members.ToList(),
                (baseMember, currentMember, incomingMember) => ((EnumMemberDeclarationSyntax?)null, ConflictReason(DisplayName(baseMember, null), baseMember)),
                enumName);
            if (conflict is not null)
                return (null, conflict);
            return (shell.WithMembers(SyntaxFactory.SeparatedList(members!)), null);
        }

        /// <summary>
        ///     Chooses the shell node whose header the merged node carries: the current node when its header
        ///     matches the incoming header or the base header, otherwise the incoming node when only it changed
        ///     the header. Null when both sides changed the header in different ways.
        /// </summary>
        /// <typeparam name="T">The node kind.</typeparam>
        /// <param name="baseHeader">The base header key.</param>
        /// <param name="currentHeader">The current header key.</param>
        /// <param name="incomingHeader">The incoming header key.</param>
        /// <param name="currentNode">The node with the candidates merged so far.</param>
        /// <param name="incomingNode">The node with the next candidate applied.</param>
        /// <returns>The node that carries the merged header, or null.</returns>
        private static T? ChooseShell<T>(string baseHeader, string currentHeader, string incomingHeader, T currentNode, T incomingNode)
            where T : SyntaxNode
        {
            if (currentHeader == incomingHeader || incomingHeader == baseHeader)
                return currentNode;
            if (currentHeader == baseHeader)
                return incomingNode;
            return null;
        }

        /// <summary>
        ///     Merges a member that holds a block body: the header must be one side's header or a shared header,
        ///     and the bodies merge as a statement sequence, so statements appended on both sides are both kept.
        /// </summary>
        /// <param name="baseMember">The member in the base text.</param>
        /// <param name="currentMember">The member with the candidates merged so far.</param>
        /// <param name="incomingMember">The member with the next candidate applied.</param>
        /// <param name="memberName">The member's name, for a conflict reason.</param>
        /// <returns>The merged member, or the conflict reason.</returns>
        private (SyntaxNode? Merged, string? Conflict) MergeBodyMember(SyntaxNode baseMember, SyntaxNode currentMember, SyntaxNode incomingMember, string memberName)
        {
            var (baseBody, baseHasExpressionBody) = BodyParts(baseMember);
            var (currentBody, currentHasExpressionBody) = BodyParts(currentMember);
            var (incomingBody, incomingHasExpressionBody) = BodyParts(incomingMember);
            if (baseHasExpressionBody || currentHasExpressionBody || incomingHasExpressionBody)
                return (null, ConflictReason(memberName, baseMember));
            var shell = ChooseShell(HeaderKey(baseMember, baseBody), HeaderKey(currentMember, currentBody), HeaderKey(incomingMember, incomingBody), currentMember, incomingMember);
            if (shell is null)
                return (null, ConflictReason(memberName, baseMember));
            var (mergedBody, conflict) = MergeBlock(baseBody, currentBody, incomingBody, memberName, baseMember);
            if (conflict is not null)
                return (null, conflict);
            var (shellBody, _) = BodyParts(shell);
            if (ReferenceEquals(mergedBody, shellBody))
                return (shell, null);
            if (mergedBody is null || shellBody is null)
                return (null, ConflictReason(memberName, baseMember));
            return (shell.ReplaceNode(shellBody, mergedBody), null);
        }

        /// <summary>
        ///     Merges three block bodies. A body only one side changed is that side's body; two bodies changed
        ///     differently merge as a statement sequence.
        /// </summary>
        /// <param name="baseBody">The body in the base text, or null when the member has none.</param>
        /// <param name="currentBody">The body with the candidates merged so far.</param>
        /// <param name="incomingBody">The body with the next candidate applied.</param>
        /// <param name="memberName">The enclosing member's name, for a conflict reason.</param>
        /// <param name="rangeNode">The base member, whose line range a body conflict names.</param>
        /// <returns>The merged body, or the conflict reason.</returns>
        private (BlockSyntax? Merged, string? Conflict) MergeBlock(BlockSyntax? baseBody, BlockSyntax? currentBody, BlockSyntax? incomingBody, string memberName, SyntaxNode rangeNode)
        {
            if (KeyOrEmpty(currentBody) == KeyOrEmpty(incomingBody))
                return (currentBody, null);
            if (KeyOrEmpty(currentBody) == KeyOrEmpty(baseBody))
                return (incomingBody, null);
            if (KeyOrEmpty(incomingBody) == KeyOrEmpty(baseBody))
                return (currentBody, null);
            if (baseBody is null || currentBody is null || incomingBody is null)
                return (null, ConflictReason(memberName, rangeNode));
            var (statements, conflict) = MergeSequence<StatementSyntax>(
                baseBody.Statements.ToList(), currentBody.Statements.ToList(), incomingBody.Statements.ToList(),
                (baseStatement, currentStatement, incomingStatement) => MergeStatementPair(baseStatement, currentStatement, incomingStatement, memberName),
                memberName);
            if (conflict is not null)
                return (null, conflict);
            return (currentBody.WithStatements(ToSyntaxList(statements!)), null);
        }

        /// <summary>
        ///     Merges a member that holds an accessor list: the header must be one side's header or a shared
        ///     header, and the accessors merge as a sequence, each accessor's body merging as statements.
        /// </summary>
        /// <typeparam name="T">The concrete member kind.</typeparam>
        /// <param name="baseMember">The member in the base text.</param>
        /// <param name="currentMember">The member with the candidates merged so far.</param>
        /// <param name="incomingMember">The member with the next candidate applied.</param>
        /// <param name="accessorListOf">Reads a member's accessor list, or null when it holds none.</param>
        /// <param name="memberName">The member's name, for a conflict reason.</param>
        /// <returns>The merged member, or the conflict reason.</returns>
        private (SyntaxNode? Merged, string? Conflict) MergeAccessorMember<T>(
            T baseMember, T currentMember, T incomingMember,
            Func<T, AccessorListSyntax?> accessorListOf,
            string memberName)
            where T : SyntaxNode
        {
            var baseList = accessorListOf(baseMember);
            var currentList = accessorListOf(currentMember);
            var incomingList = accessorListOf(incomingMember);
            if (baseList is null || currentList is null || incomingList is null)
                return (null, ConflictReason(memberName, baseMember));
            var shell = ChooseShell(AccessorHeaderKey(baseMember, baseList), AccessorHeaderKey(currentMember, currentList), AccessorHeaderKey(incomingMember, incomingList), currentMember, incomingMember);
            if (shell is null)
                return (null, ConflictReason(memberName, baseMember));
            var (accessors, conflict) = MergeSequence<AccessorDeclarationSyntax>(
                baseList.Accessors.ToList(), currentList.Accessors.ToList(), incomingList.Accessors.ToList(),
                (baseAccessor, currentAccessor, incomingAccessor) => MergeAccessorPair(baseAccessor, currentAccessor, incomingAccessor, memberName),
                memberName);
            if (conflict is not null)
                return (null, conflict);
            var shellList = accessorListOf(shell)!;
            var mergedList = SyntaxFactory.AccessorList(ToSyntaxList(accessors!));
            return (shell.ReplaceNode(shellList, mergedList), null);
        }

        /// <summary>The key of a member without its block body, so two headers compare apart from their bodies.</summary>
        /// <param name="member">The member to key.</param>
        /// <param name="body">The member's body, or null when it has none.</param>
        /// <returns>The header key.</returns>
        private static string HeaderKey(SyntaxNode member, BlockSyntax? body) =>
            body is null ? Key(member) : Key(member.ReplaceNode(body, EmptyBlock()));

        /// <summary>An empty block with no trivia, standing in for a body in a header key.</summary>
        /// <returns>The empty block.</returns>
        private static BlockSyntax EmptyBlock() =>
            SyntaxFactory.Block(
                SyntaxFactory.Token(SyntaxKind.OpenBraceToken),
                default(SyntaxList<StatementSyntax>),
                SyntaxFactory.Token(SyntaxKind.CloseBraceToken));

        /// <summary>The key of a member without its accessor list.</summary>
        /// <param name="member">The member to key.</param>
        /// <param name="accessorList">The member's accessor list.</param>
        /// <returns>The header key.</returns>
        private static string AccessorHeaderKey(SyntaxNode member, AccessorListSyntax accessorList) =>
            Key(member.ReplaceNode(accessorList, SyntaxFactory.AccessorList(default(SyntaxList<AccessorDeclarationSyntax>))));

        /// <summary>
        ///     Merges one using list as a deduplicated union in canonical order: global usings first, then plain,
        ///     static and alias usings, each group sorted by the name it imports.
        /// </summary>
        /// <param name="baseUsings">The usings in the base text.</param>
        /// <param name="currentUsings">The usings with the candidates merged so far.</param>
        /// <param name="incomingUsings">The usings with the next candidate applied.</param>
        /// <returns>The merged using list, or the conflict reason.</returns>
        private (SyntaxList<UsingDirectiveSyntax> Usings, string? Conflict) MergeUsings(
            List<UsingDirectiveSyntax> baseUsings, List<UsingDirectiveSyntax> currentUsings, List<UsingDirectiveSyntax> incomingUsings)
        {
            var baseKeys = new HashSet<string>(baseUsings.Select(Key), StringComparer.Ordinal);
            var currentKeys = new HashSet<string>(currentUsings.Select(Key), StringComparer.Ordinal);
            var incomingKeys = new HashSet<string>(incomingUsings.Select(Key), StringComparer.Ordinal);
            var currentAdded = currentKeys.Where(k => !baseKeys.Contains(k)).ToHashSet(StringComparer.Ordinal);
            var incomingAdded = incomingKeys.Where(k => !baseKeys.Contains(k)).ToHashSet(StringComparer.Ordinal);
            if (!currentAdded.SetEquals(incomingAdded) && currentAdded.Count > 0 && incomingAdded.Count > 0)
            {
                foreach (var baseUsing in baseUsings)
                {
                    var key = Key(baseUsing);
                    if (!currentKeys.Contains(key) && !incomingKeys.Contains(key))
                        return (default, ConflictReason(DisplayName(baseUsing, null), baseUsing));
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var deduped = new List<UsingDirectiveSyntax>();
            foreach (var directive in currentUsings)
            {
                var key = Key(directive);
                // A base using deleted by incoming (and kept untouched by current) stays deleted.
                if (baseKeys.Contains(key) && !incomingKeys.Contains(key))
                    continue;
                if (seen.Add(key))
                    deduped.Add(directive);
            }

            foreach (var directive in incomingUsings)
            {
                var key = Key(directive);
                // A base using deleted by current stays deleted; only usings added by incoming join.
                if (baseKeys.Contains(key))
                    continue;
                if (seen.Add(key))
                    deduped.Add(directive);
            }

            var sorted = deduped
                .OrderBy(UsingRank)
                .ThenBy(UsingSortName, StringComparer.Ordinal)
                .ThenBy(directive => Key(directive), StringComparer.Ordinal)
                .ToList();
            return (ToSyntaxList(sorted), null);
        }

        /// <summary>The canonical group of one using directive: global, plain, static or alias.</summary>
        /// <param name="directive">The directive to rank.</param>
        /// <returns>0 for a global using, 1 for a plain using, 2 for a static using and 3 for an alias using.</returns>
        private static int UsingRank(UsingDirectiveSyntax directive) =>
            directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) ? 0
            : directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) ? 2
            : directive.Alias is not null ? 3
            : 1;

        /// <summary>The name one using directive sorts by: its alias, or the namespace or type it imports.</summary>
        /// <param name="directive">The directive to name.</param>
        /// <returns>The sort name.</returns>
        private static string UsingSortName(UsingDirectiveSyntax directive) =>
            directive.Alias?.Name.Identifier.ValueText ?? directive.Name?.ToString() ?? string.Empty;

        /// <summary>The directive as one line of source, for a conflict reason.</summary>
        /// <param name="directive">The directive to write.</param>
        /// <returns>The directive's text without its trivia.</returns>
        private static string UsingText(UsingDirectiveSyntax directive)
        {
            var text = directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) ? "global using " : "using ";
            if (directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
                text += "static ";
            if (directive.Alias is not null)
                text += directive.Alias.Name.Identifier.ValueText + " = ";
            return text + (directive.Name?.ToString() ?? string.Empty) + ";";
        }

        /// <summary>
        ///     Merges three versions of one node sequence. Nodes matched in both versions stay in place; the
        ///     stretches between matched nodes merge as chunks, and a chunk both sides changed differently over
        ///     a non-empty base stretch goes to <paramref name="combineSingle"/> or conflicts.
        /// </summary>
        /// <typeparam name="T">The node kind in the sequence.</typeparam>
        /// <param name="baseList">The sequence in the base text.</param>
        /// <param name="currentList">The sequence with the candidates merged so far.</param>
        /// <param name="incomingList">The sequence with the next candidate applied.</param>
        /// <param name="combineSingle">Merges one base node both sides changed, or conflicts naming it.</param>
        /// <param name="contextName">The enclosing member's name, for a conflict over a whole chunk.</param>
        /// <returns>The merged sequence, or the conflict reason.</returns>
        private (List<T>? Merged, string? Conflict) MergeSequence<T>(
            List<T> baseList, List<T> currentList, List<T> incomingList,
            Func<T, T, T, (T? Merged, string? Conflict)> combineSingle,
            string? contextName)
            where T : SyntaxNode
        {
            var baseKeys = baseList.Select(Key).ToList();
            var currentKeys = currentList.Select(Key).ToList();
            var incomingKeys = incomingList.Select(Key).ToList();
            var matchCurrent = Match(baseKeys, currentKeys);
            var matchIncoming = Match(baseKeys, incomingKeys);
            var merged = new List<T>();
            var baseIndex = 0;
            var currentIndex = 0;
            var incomingIndex = 0;
            while (true)
            {
                var sync = baseIndex;
                while (sync < baseList.Count && (matchCurrent[sync] < 0 || matchIncoming[sync] < 0))
                    sync++;
                var currentEnd = sync < baseList.Count ? matchCurrent[sync] : currentList.Count;
                var incomingEnd = sync < baseList.Count ? matchIncoming[sync] : incomingList.Count;
                var (nodes, conflict) = ResolveChunk(
                    baseList.GetRange(baseIndex, sync - baseIndex), baseKeys.GetRange(baseIndex, sync - baseIndex),
                    currentList.GetRange(currentIndex, currentEnd - currentIndex), currentKeys.GetRange(currentIndex, currentEnd - currentIndex),
                    incomingList.GetRange(incomingIndex, incomingEnd - incomingIndex), incomingKeys.GetRange(incomingIndex, incomingEnd - incomingIndex),
                    combineSingle, contextName);
                if (conflict is not null)
                    return (null, conflict);
                merged.AddRange(nodes!);
                if (sync >= baseList.Count)
                    break;
                merged.Add(currentList[matchCurrent[sync]]);
                baseIndex = sync + 1;
                currentIndex = matchCurrent[sync] + 1;
                incomingIndex = matchIncoming[sync] + 1;
            }

            return (merged, null);
        }

        /// <summary>
        ///     Resolves one stretch between matched nodes. A stretch only one side changed is that side's stretch,
        ///     a stretch over an empty base stretch holds both sides' additions in candidate order, and a stretch
        ///     both sides changed differently over a base stretch merges node by node when holding one node per
        ///     side at each position, and otherwise conflicts.
        /// </summary>
        /// <typeparam name="T">The node kind in the chunk.</typeparam>
        /// <param name="baseChunk">The base nodes of the stretch.</param>
        /// <param name="baseChunkKeys">The base nodes' keys.</param>
        /// <param name="currentChunk">The current nodes of the stretch.</param>
        /// <param name="currentChunkKeys">The current nodes' keys.</param>
        /// <param name="incomingChunk">The incoming nodes of the stretch.</param>
        /// <param name="incomingChunkKeys">The incoming nodes' keys.</param>
        /// <param name="combineSingle">Merges one base node both sides changed, or conflicts naming it.</param>
        /// <param name="contextName">The enclosing member's name, for a conflict over the chunk.</param>
        /// <returns>The chunk's merged nodes, or the conflict reason.</returns>
        private (List<T>? Nodes, string? Conflict) ResolveChunk<T>(
            List<T> baseChunk, List<string> baseChunkKeys,
            List<T> currentChunk, List<string> currentChunkKeys,
            List<T> incomingChunk, List<string> incomingChunkKeys,
            Func<T, T, T, (T? Merged, string? Conflict)> combineSingle,
            string? contextName)
            where T : SyntaxNode
        {
            if (KeysEqual(currentChunkKeys, incomingChunkKeys))
                return (currentChunk, null);
            if (KeysEqual(currentChunkKeys, baseChunkKeys))
                return (incomingChunk, null);
            if (KeysEqual(incomingChunkKeys, baseChunkKeys))
                return (currentChunk, null);
            if (baseChunk.Count == 0)
            {
                var added = new List<T>(currentChunk);
                var currentKeySet = new HashSet<string>(currentChunkKeys, StringComparer.Ordinal);
                for (var index = 0; index < incomingChunk.Count; index++)
                {
                    if (!currentKeySet.Contains(incomingChunkKeys[index]))
                        added.Add(incomingChunk[index]);
                }

                return (added, null);
            }

            if (baseChunk.Count == 1 && currentChunk.Count == 1 && incomingChunk.Count == 1)
            {
                var (mergedSingle, conflict) = combineSingle(baseChunk[0], currentChunk[0], incomingChunk[0]);
                if (conflict is not null)
                    return (null, conflict);
                if (mergedSingle is null)
                    return (null, ConflictReason(DisplayName(baseChunk[0], contextName), baseChunk[0]));
                return ([mergedSingle], null);
            }

            if (currentChunk.Count >= baseChunk.Count && incomingChunk.Count >= baseChunk.Count)
            {
                // Each side holds at least the base nodes in order, then its appended nodes: merge the base
                // nodes position by position and keep both sides' appended nodes in candidate order.
                var aligned = new List<T>(baseChunk.Count);
                for (var index = 0; index < baseChunk.Count; index++)
                {
                    var (mergedNode, singleConflict) = combineSingle(baseChunk[index], currentChunk[index], incomingChunk[index]);
                    if (singleConflict is not null)
                        return (null, singleConflict);
                    if (mergedNode is null)
                        return (null, ConflictReason(DisplayName(baseChunk[index], contextName), baseChunk[index]));
                    aligned.Add(mergedNode);
                }

                var appendedKeys = new HashSet<string>(StringComparer.Ordinal);
                for (var index = baseChunk.Count; index < currentChunk.Count; index++)
                {
                    aligned.Add(currentChunk[index]);
                    appendedKeys.Add(currentChunkKeys[index]);
                }

                for (var index = baseChunk.Count; index < incomingChunk.Count; index++)
                {
                    if (!appendedKeys.Contains(incomingChunkKeys[index]))
                        aligned.Add(incomingChunk[index]);
                }

                return (aligned, null);
            }

            return (null, ConflictReason(DisplayName(baseChunk[0], contextName), baseChunk[0], baseChunk[^1]));
        }

        /// <summary>
        ///     Matches each base key to the index of the same key in the other sequence, or -1. A common prefix
        ///     and suffix match in place; the middle matches by longest common subsequence, deterministically.
        /// </summary>
        /// <param name="baseKeys">The base sequence's keys.</param>
        /// <param name="otherKeys">The other sequence's keys.</param>
        /// <returns>For each base index, the matched other index, or -1 when it matches nothing.</returns>
        private static int[] Match(List<string> baseKeys, List<string> otherKeys)
        {
            var matches = new int[baseKeys.Count];
            Array.Fill(matches, -1);
            var prefix = 0;
            while (prefix < baseKeys.Count && prefix < otherKeys.Count && baseKeys[prefix] == otherKeys[prefix])
                prefix++;
            var suffix = 0;
            while (suffix < baseKeys.Count - prefix && suffix < otherKeys.Count - prefix
                && baseKeys[baseKeys.Count - 1 - suffix] == otherKeys[otherKeys.Count - 1 - suffix])
                suffix++;
            for (var index = 0; index < prefix; index++)
                matches[index] = index;
            for (var index = 0; index < suffix; index++)
                matches[baseKeys.Count - suffix + index] = otherKeys.Count - suffix + index;
            var baseMiddle = baseKeys.Count - prefix - suffix;
            var otherMiddle = otherKeys.Count - prefix - suffix;
            if (baseMiddle <= 0 || otherMiddle <= 0 || (long)baseMiddle * otherMiddle > MaxLcsCells)
                return matches;
            var lengths = new int[baseMiddle + 1][];
            for (var row = 0; row <= baseMiddle; row++)
                lengths[row] = new int[otherMiddle + 1];
            for (var row = 1; row <= baseMiddle; row++)
            {
                for (var column = 1; column <= otherMiddle; column++)
                {
                    lengths[row][column] = baseKeys[prefix + row - 1] == otherKeys[prefix + column - 1]
                        ? lengths[row - 1][column - 1] + 1
                        : Math.Max(lengths[row - 1][column], lengths[row][column - 1]);
                }
            }

            var rowIndex = baseMiddle;
            var columnIndex = otherMiddle;
            while (rowIndex > 0 && columnIndex > 0)
            {
                if (baseKeys[prefix + rowIndex - 1] == otherKeys[prefix + columnIndex - 1])
                {
                    matches[prefix + rowIndex - 1] = prefix + columnIndex - 1;
                    rowIndex--;
                    columnIndex--;
                }
                else if (lengths[rowIndex - 1][columnIndex] >= lengths[rowIndex][columnIndex - 1])
                    rowIndex--;
                else
                    columnIndex--;
            }

            return matches;
        }

        /// <summary>True when two key sequences hold the same keys in the same order.</summary>
        /// <param name="left">One key sequence.</param>
        /// <param name="right">The other key sequence.</param>
        /// <returns>True when the sequences are equal.</returns>
        private static bool KeysEqual(List<string> left, List<string> right) =>
            left.Count == right.Count && left.SequenceEqual(right, StringComparer.Ordinal);

        /// <summary>Merges one member both sides changed, keeping the member kind.</summary>
        /// <param name="baseMember">The member in the base text.</param>
        /// <param name="currentMember">The member with the candidates merged so far.</param>
        /// <param name="incomingMember">The member with the next candidate applied.</param>
        /// <param name="contextName">The enclosing member's name, for a conflict inside the member.</param>
        /// <returns>The merged member, or the conflict reason.</returns>
        private (MemberDeclarationSyntax? Merged, string? Conflict) MergeMemberPair(
            MemberDeclarationSyntax baseMember, MemberDeclarationSyntax currentMember, MemberDeclarationSyntax incomingMember, string? contextName)
        {
            var (merged, conflict) = MergeNodes(baseMember, currentMember, incomingMember, contextName);
            if (conflict is not null)
                return (null, conflict);
            return merged is MemberDeclarationSyntax member
                ? (member, null)
                : (null, ConflictReason(DisplayName(baseMember, contextName), baseMember));
        }

        /// <summary>Merges one statement both sides changed, keeping the statement kind.</summary>
        /// <param name="baseStatement">The statement in the base text.</param>
        /// <param name="currentStatement">The statement with the candidates merged so far.</param>
        /// <param name="incomingStatement">The statement with the next candidate applied.</param>
        /// <param name="contextName">The enclosing member's name, for a conflict reason.</param>
        /// <returns>The merged statement, or the conflict reason.</returns>
        private (StatementSyntax? Merged, string? Conflict) MergeStatementPair(
            StatementSyntax baseStatement, StatementSyntax currentStatement, StatementSyntax incomingStatement, string? contextName)
        {
            var (merged, conflict) = MergeNodes(baseStatement, currentStatement, incomingStatement, contextName);
            if (conflict is not null)
                return (null, conflict);
            return merged is StatementSyntax statement
                ? (statement, null)
                : (null, ConflictReason(DisplayName(baseStatement, contextName), baseStatement));
        }

        /// <summary>Merges one attribute list both sides changed, keeping the list kind.</summary>
        /// <param name="baseList">The list in the base text.</param>
        /// <param name="currentList">The list with the candidates merged so far.</param>
        /// <param name="incomingList">The list with the next candidate applied.</param>
        /// <returns>The merged list, or the conflict reason.</returns>
        private (AttributeListSyntax? Merged, string? Conflict) MergeAttributeListPair(
            AttributeListSyntax baseList, AttributeListSyntax currentList, AttributeListSyntax incomingList)
        {
            var (merged, conflict) = MergeNodes(baseList, currentList, incomingList, null);
            if (conflict is not null)
                return (null, conflict);
            return merged is AttributeListSyntax list
                ? (list, null)
                : (null, ConflictReason(DisplayName(baseList, null), baseList));
        }

        /// <summary>Merges one accessor both sides changed, keeping the accessor kind.</summary>
        /// <param name="baseAccessor">The accessor in the base text.</param>
        /// <param name="currentAccessor">The accessor with the candidates merged so far.</param>
        /// <param name="incomingAccessor">The accessor with the next candidate applied.</param>
        /// <param name="memberName">The enclosing member's name, for a conflict reason.</param>
        /// <returns>The merged accessor, or the conflict reason.</returns>
        private (AccessorDeclarationSyntax? Merged, string? Conflict) MergeAccessorPair(
            AccessorDeclarationSyntax baseAccessor, AccessorDeclarationSyntax currentAccessor, AccessorDeclarationSyntax incomingAccessor, string memberName)
        {
            var (merged, conflict) = MergeBodyMember(baseAccessor, currentAccessor, incomingAccessor, memberName);
            if (conflict is not null)
                return (null, conflict);
            return merged is AccessorDeclarationSyntax accessor
                ? (accessor, null)
                : (null, ConflictReason(memberName, baseAccessor));
        }

        /// <summary>The block body and expression-body flag of a member or local function, where it holds either.</summary>
        /// <param name="node">The node to read.</param>
        /// <returns>Its block body or null, and whether it holds an expression body.</returns>
        private static (BlockSyntax? Body, bool HasExpressionBody) BodyParts(SyntaxNode node) => node switch
        {
            MethodDeclarationSyntax method => (method.Body, method.ExpressionBody is not null),
            ConstructorDeclarationSyntax constructor => (constructor.Body, constructor.ExpressionBody is not null),
            AccessorDeclarationSyntax accessor => (accessor.Body, accessor.ExpressionBody is not null),
            DestructorDeclarationSyntax destructor => (destructor.Body, destructor.ExpressionBody is not null),
            OperatorDeclarationSyntax @operator => (@operator.Body, @operator.ExpressionBody is not null),
            ConversionOperatorDeclarationSyntax conversion => (conversion.Body, conversion.ExpressionBody is not null),
            LocalFunctionStatementSyntax localFunction => (localFunction.Body, localFunction.ExpressionBody is not null),
            _ => (null, false),
        };

        /// <summary>
        ///     The name a conflict reason gives a base node: the declared name for a member, type, namespace or
        ///     using, the enclosing member's name for a statement inside it, and otherwise its first line.
        /// </summary>
        /// <param name="node">The base node the conflict is over.</param>
        /// <param name="contextName">The enclosing member's name, where the node names none itself.</param>
        /// <returns>The node's display name.</returns>
        private static string DisplayName(SyntaxNode node, string? contextName) => node switch
        {
            MethodDeclarationSyntax method => method.Identifier.ValueText,
            ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
            DestructorDeclarationSyntax destructor => destructor.Identifier.ValueText,
            AccessorDeclarationSyntax accessor => accessor.Keyword.ValueText,
            PropertyDeclarationSyntax property => property.Identifier.ValueText,
            IndexerDeclarationSyntax => "this",
            EventDeclarationSyntax @event => @event.Identifier.ValueText,
            FieldDeclarationSyntax field => FirstVariableName(field.Declaration),
            EventFieldDeclarationSyntax eventField => FirstVariableName(eventField.Declaration),
            OperatorDeclarationSyntax @operator => "operator " + @operator.OperatorToken.ValueText,
            ConversionOperatorDeclarationSyntax conversion => conversion.ImplicitOrExplicitKeyword.ValueText + " operator " + conversion.Type,
            DelegateDeclarationSyntax @delegate => @delegate.Identifier.ValueText,
            EnumMemberDeclarationSyntax member => member.Identifier.ValueText,
            BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
            LocalFunctionStatementSyntax localFunction => localFunction.Identifier.ValueText,
            NamespaceDeclarationSyntax namespaceDeclaration => namespaceDeclaration.Name.ToString(),
            FileScopedNamespaceDeclarationSyntax namespaceDeclaration => namespaceDeclaration.Name.ToString(),
            UsingDirectiveSyntax usingDirective => UsingText(usingDirective),
            AttributeSyntax attribute => attribute.Name.ToString(),
            _ => contextName ?? FallbackName(node),
        };

        /// <summary>The first variable name of a field or event declaration.</summary>
        /// <param name="declaration">The declaration to read.</param>
        /// <returns>The first variable's name, or <c>field</c> when it declares none.</returns>
        private static string FirstVariableName(VariableDeclarationSyntax declaration) =>
            declaration.Variables.Count > 0 ? declaration.Variables[0].Identifier.ValueText : "field";

        /// <summary>The first line of a node's text, trimmed and cut short, for a conflict reason.</summary>
        /// <param name="node">The node to write.</param>
        /// <returns>Its first line, or <c>the text</c> when it holds none.</returns>
        private static string FallbackName(SyntaxNode node)
        {
            var text = node.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
            var firstLine = text.Split('\n')[0].Trim();
            if (firstLine.Length == 0)
                return "the text";
            return firstLine.Length <= 48 ? firstLine : firstLine[..48].TrimEnd();
        }

        /// <summary>The conflict reason over one base node: its name, the file, and its line range in the base text.</summary>
        /// <param name="memberName">The name of the member both candidates change.</param>
        /// <param name="first">The first base node of the conflict.</param>
        /// <param name="last">The last base node of the conflict, for a range over several nodes.</param>
        /// <returns>The conflict reason.</returns>
        private string ConflictReason(string memberName, SyntaxNode first, SyntaxNode? last = null)
        {
            var startLine = first.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var endLine = (last ?? first).GetLocation().GetLineSpan().EndLinePosition.Line + 1;
            if (endLine < startLine)
                endLine = startLine;
            var range = startLine == endLine ? $"line {startLine}" : $"lines {startLine}-{endLine}";
            return $"both candidates change '{memberName}' in {_filePath} {range}";
        }

        /// <summary>
        ///     The key two nodes compare by: their tokens' text joined, so trivia alone never counts as a change
        ///     and a change inside a string literal still counts.
        /// </summary>
        /// <param name="node">The node to key.</param>
        /// <returns>The node's token text joined.</returns>
        private static string Key(SyntaxNode node) => string.Concat(node.DescendantTokens().Select(token => token.Text));

        /// <summary>The key of a block body, or an empty key when the member holds no body.</summary>
        /// <param name="body">The body to key, or null.</param>
        /// <returns>The body's key, or an empty string.</returns>
        private static string KeyOrEmpty(BlockSyntax? body) => body is null ? string.Empty : Key(body);

        /// <summary>Builds a syntax list from merged nodes.</summary>
        /// <typeparam name="T">The node kind in the list.</typeparam>
        /// <param name="nodes">The nodes to hold.</param>
        /// <returns>The syntax list holding them in order.</returns>
        private static SyntaxList<T> ToSyntaxList<T>(IEnumerable<T> nodes)
            where T : SyntaxNode => new(nodes.ToList());
    }
}

