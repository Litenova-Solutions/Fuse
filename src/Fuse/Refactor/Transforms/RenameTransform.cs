using System.Diagnostics.CodeAnalysis;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Rename;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Renames one C# symbol with Roslyn <c>Renamer</c> over the unsummarized scope solution the planner built:
/// the symbol's owning projects (every multi-targeted variant) and their transitive dependents, so a same-named
/// property, local, comment, or string the symbol does not bind to stays untouched. A top-level type whose file
/// stem matches its old name also plans a file move to the new name unless told to keep the file name.
/// </summary>
/// <remarks>
/// The planner builds the scope solution from the owning and dependent project ids (owners through
/// <c>RepoWorkspace.ProjectsFor</c> plus <c>DependentsOf</c>) and verifies the returned solution with
/// <c>ForkChecker</c>, scanning the old name with <c>NonCSharpMentionScanner</c> from
/// <c>OldNamesForAdvisoryScan</c>; this step only renames and plans the move.
/// </remarks>
internal static class RenameTransform
{
    /// <summary>
    /// Renames the symbol <paramref name="command"/> addresses to its new name across the scope solution.
    /// </summary>
    /// <param name="solution">The unsummarized scope solution; the working tree is never written.</param>
    /// <param name="root">The repository, for canonical paths and the outside-root check.</param>
    /// <param name="graph">The evaluated project graph, for resolving the target.</param>
    /// <param name="scopeProjectIds">The owning and dependent project ids the solution was unsummarized for.</param>
    /// <param name="command">The rename with its target, new name, and rename flags.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The renamed solution with the planned file move, or the conflict that refused the rename.</returns>
    /// <exception cref="FuseException">The new name is not a valid identifier, matches the current name, or the target names no symbol or several.</exception>
    internal static async Task<TransformStepResult> ApplyAsync(
        Solution solution,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        RefactorCommand.Rename command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);
        ArgumentNullException.ThrowIfNull(command);

        if (string.IsNullOrWhiteSpace(command.NewName) || !SyntaxFacts.IsValidIdentifier(command.NewName))
        {
            throw new FuseException(ErrorCode.InvalidPath, "'" + command.NewName + "' is not a valid C# identifier: choose a valid identifier for --to.");
        }

        var resolved = await SymbolLocator.ResolveAsync(solution, root, graph, command.Target, cancellationToken).ConfigureAwait(false);
        var found = RequireSingle(command, resolved);

        if (string.Equals(found.Symbol.Name, command.NewName, StringComparison.Ordinal))
        {
            throw new FuseException(ErrorCode.InvalidPath, "The symbol is already named '" + command.NewName + "': choose a different name for --to.");
        }

        if (TryDeclaringConflict(root, found, out var declaringConflict))
        {
            return new TransformStepResult(solution, [], [], [declaringConflict], [found.Symbol.Name]);
        }

        var move = PlannedMove(root, found, command, cancellationToken, out var moveConflict);
        if (moveConflict is not null)
        {
            return new TransformStepResult(solution, [], [], [moveConflict], [found.Symbol.Name]);
        }

        var options = new SymbolRenameOptions(
            RenameOverloads: command.RenameOverloads,
            RenameInStrings: false,
            RenameInComments: command.RenameInComments,
            RenameFile: false);
        var renamed = await Renamer.RenameSymbolAsync(solution, found.Symbol, options, command.NewName, cancellationToken).ConfigureAwait(false);

        var moves = new List<(RepoPath Source, RepoPath Target)>();
        if (move is not null)
        {
            moves.Add(move.Value);
        }

        var advisory = IsExternalMentionCandidate(found.Symbol) ? new[] { found.Symbol.Name } : Array.Empty<string>();
        return new TransformStepResult(renamed, moves, [], [], advisory);
    }

    /// <summary>False for private members, locals, parameters, and type parameters that non-C# files do not reference.</summary>
    private static bool IsExternalMentionCandidate(ISymbol symbol) =>
        symbol.DeclaredAccessibility != Accessibility.Private
        && symbol.Kind is not (SymbolKind.Local or SymbolKind.Parameter or SymbolKind.RangeVariable or SymbolKind.TypeParameter);

    /// <summary>The single resolved symbol, or the refusal as a thrown failure.</summary>
    /// <param name="command">The rename naming the target, for the error kind.</param>
    /// <param name="resolved">The resolution to require single.</param>
    /// <exception cref="FuseException">The target names no symbol or names several.</exception>
    private static ResolvedSymbol.Found RequireSingle(RefactorCommand.Rename command, ResolvedSymbol resolved)
    {
        if (resolved is ResolvedSymbol.Found found)
        {
            return found;
        }

        if (resolved is ResolvedSymbol.Ambiguous ambiguous)
        {
            var lines = ambiguous.Candidates.Select(c => c.Path.Relative + ":" + c.Line + ":" + c.Column + " " + c.DisplayName + " in " + c.Project);
            throw new FuseException(ErrorCode.AmbiguousSymbol, ambiguous.Message + " " + string.Join("; ", lines) + ".");
        }

        var missing = resolved as ResolvedSymbol.NotFound;
        var message = missing is null ? "The target names no symbol." : missing.Message;
        var code = command.Target is NavigationTarget.AtLocation ? ErrorCode.InvalidPath : ErrorCode.SymbolNotFound;
        throw new FuseException(code, message);
    }

    /// <summary>True with the conflict refusing the rename when a declaring file is generated or outside the repository.</summary>
    /// <param name="root">The repository that owns every declaring file.</param>
    /// <param name="found">The resolved symbol with its declaring files.</param>
    /// <param name="conflict">The refusal naming the generated or outside file, or null when every declaring file is a repository source.</param>
    /// <exception cref="FuseException">The symbol has no source declaration to rename, such as a metadata symbol.</exception>
    private static bool TryDeclaringConflict(RepoRoot root, ResolvedSymbol.Found found, [NotNullWhen(true)] out RefactorConflict? conflict)
    {
        conflict = null;
        if (found.Symbol.DeclaringSyntaxReferences.Length == 0)
        {
            throw new FuseException(ErrorCode.SymbolNotFound, "The resolved symbol '" + found.Symbol.Name + "' has no source declaration to rename.");
        }

        foreach (var reference in found.Symbol.DeclaringSyntaxReferences)
        {
            var filePath = reference.SyntaxTree.FilePath;
            if (string.IsNullOrEmpty(filePath))
            {
                throw new FuseException(ErrorCode.SymbolNotFound, "The resolved symbol '" + found.Symbol.Name + "' has no source declaration to rename.");
            }

            if (!root.Contains(filePath))
            {
                var outside = root.PathOf(filePath);
                conflict = new RefactorConflict(
                    RefactorConflictKind.OutOfRepository,
                    outside,
                    "The declaration in '" + outside.Relative + "' lies outside the repository root, so the rename was refused.");
                return true;
            }

            if (PathRules.IsBuildOutput(root.Path, filePath))
            {
                var generated = root.PathOf(filePath);
                conflict = new RefactorConflict(
                    RefactorConflictKind.OutOfRepository,
                    generated,
                    "The declaration in '" + generated.Relative + "' is in a generated bin or obj folder, so the rename was refused.");
                return true;
            }
        }

        return false;
    }

    /// <summary>The file move the rename plans, or null with the conflict refusing it; null move and null conflict mean no file moves.</summary>
    /// <param name="root">The repository, for the canonical destination path.</param>
    /// <param name="found">The resolved symbol with its declaring files.</param>
    /// <param name="command">The rename with the keep-file-name flag and the new name.</param>
    /// <param name="cancellationToken">Stops reading declaration syntax.</param>
    /// <param name="conflict">The refusal when the destination file already exists, or null when the move is planned or unneeded.</param>
    private static (RepoPath Source, RepoPath Target)? PlannedMove(
        RepoRoot root,
        ResolvedSymbol.Found found,
        RefactorCommand.Rename command,
        CancellationToken cancellationToken,
        out RefactorConflict? conflict)
    {
        conflict = null;
        if (command.KeepFileName || found.Symbol is not INamedTypeSymbol named || named.ContainingType is not null)
        {
            return null;
        }

        if (found.DeclaringFiles.Count != 1 || !IsTopLevelDeclaration(found.Symbol, cancellationToken))
        {
            return null;
        }

        var source = found.DeclaringFiles[0];
        var directory = Path.GetDirectoryName(source.Absolute);
        if (directory is null)
        {
            return null;
        }

        if (source != root.PathOf(Path.Combine(directory, found.Symbol.Name + ".cs")))
        {
            return null;
        }

        var destination = root.PathOf(Path.Combine(directory, command.NewName + ".cs"));
        if (string.Equals(source.Absolute, destination.Absolute, StringComparison.Ordinal))
        {
            return null;
        }

        if (DestinationExistsOnDisk(source, destination))
        {
            conflict = new RefactorConflict(
                RefactorConflictKind.DestinationExists,
                destination,
                "The rename plans '" + destination.Relative + "' but that file already exists: choose another name or remove the file.");
            return null;
        }

        return (source, destination);
    }

    /// <summary>
    /// True when a file or directory other than <paramref name="source"/> already occupies <paramref name="destination"/>
    /// on disk. A case-only rename checks the directory entries ordinally so case-insensitive file systems (Windows NTFS
    /// and macOS APFS) do not treat <paramref name="source"/> itself as an existing destination.
    /// </summary>
    internal static bool DestinationExistsOnDisk(RepoPath source, RepoPath destination)
    {
        if (!File.Exists(destination.Absolute) && !Directory.Exists(destination.Absolute))
        {
            return false;
        }

        if (!string.Equals(source.Absolute, destination.Absolute, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var directory = Path.GetDirectoryName(destination.Absolute);
        var expectedName = Path.GetFileName(destination.Absolute);
        if (directory is null || !Directory.Exists(directory))
        {
            return false;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (string.Equals(Path.GetFileName(entry), expectedName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when every declaration of <paramref name="symbol"/> is a top-level type declaration, so renaming it can move its file.</summary>
    /// <param name="symbol">The resolved symbol.</param>
    /// <param name="cancellationToken">Stops reading declaration syntax.</param>
    private static bool IsTopLevelDeclaration(ISymbol symbol, CancellationToken cancellationToken)
    {
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            var node = reference.GetSyntax(cancellationToken);
            if (node is not BaseTypeDeclarationSyntax declaration)
            {
                return false;
            }

            if (declaration.Parent is not BaseNamespaceDeclarationSyntax && declaration.Parent is not CompilationUnitSyntax)
            {
                return false;
            }
        }

        return true;
    }
}
