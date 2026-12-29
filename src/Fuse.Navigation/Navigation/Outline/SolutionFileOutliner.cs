using Fuse.Navigation.Abstractions;
using Fuse.Navigation.Abstractions.Model;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Outline;

/// <summary>Outlines an explicit file set from one loaded <see cref="Solution"/>, preferring loaded documents and parsing other files from disk.</summary>
internal sealed class SolutionFileOutliner : ICodeOutliner
{
    private readonly SyntaxOutliner _outliner;

    /// <summary>Creates a file set outliner over the standard syntax outliner.</summary>
    public SolutionFileOutliner()
        : this(new SyntaxOutliner())
    {
    }

    /// <summary>Creates a file set outliner over <paramref name="outliner"/>.</summary>
    public SolutionFileOutliner(SyntaxOutliner outliner)
    {
        ArgumentNullException.ThrowIfNull(outliner);
        _outliner = outliner;
    }

    /// <summary>Outlines each file in <paramref name="files"/>.</summary>
    public async Task<CodeOutlineResult> OutlineAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> files, bool typesOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(files);
        var outlined = await _outliner.OutlineSolutionFilesAsync(solution, root, files, typesOnly, cancellationToken).ConfigureAwait(false);
        var resultFiles = new List<CodeOutlineFile>(outlined.Count);
        var typeCount = 0;
        foreach (var file in outlined)
        {
            var declarations = new List<CodeOutlineDeclaration>(file.Declarations.Count);
            foreach (var declaration in file.Declarations)
                declarations.Add(ToDeclaration(declaration));
            typeCount += CSharpTypeOutliner.CountTypes(file.Declarations);
            resultFiles.Add(new CodeOutlineFile
            {
                FilePath = file.Path.Absolute,
                Namespace = file.Namespace,
                Declarations = declarations,
            });
        }

        return new CodeOutlineResult
        {
            TypesOnly = typesOnly,
            FileCount = resultFiles.Count,
            TypeCount = typeCount,
            Files = resultFiles,
        };
    }

    /// <summary>One internal outlined declaration as a public outline declaration.</summary>
    private static CodeOutlineDeclaration ToDeclaration(OutlinedDeclarationResult declaration)
    {
        var members = new List<CodeOutlineDeclaration>(declaration.Members.Count);
        foreach (var member in declaration.Members)
            members.Add(ToDeclaration(member));
        return new CodeOutlineDeclaration
        {
            Kind = declaration.Kind,
            Signature = declaration.Signature,
            Line = declaration.Line,
            DocSummary = declaration.DocSummary,
            Attributes = declaration.Attributes,
            Members = members,
        };
    }
}
