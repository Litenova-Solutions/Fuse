using Fuse.Graph;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Refactor.Transforms;

/// <summary>Relocates one document to its target file and project in the working solution.</summary>
internal sealed class DocumentRelocator
{
    /// <summary>The relocated solution with the document moved to its target file and project.</summary>
    /// <param name="working">The solution being transformed.</param>
    /// <param name="document">The document before relocation, for its folders.</param>
    /// <param name="id">The id of the document to relocate.</param>
    /// <param name="renamed">The rewritten syntax root to store under the target path.</param>
    /// <param name="target">The repository path the file moves to.</param>
    /// <param name="root">The repository owning the paths.</param>
    /// <param name="targetNode">The project compiling the destination, or null when unknown.</param>
    /// <param name="siblingIndex">The position of the document among its same-file siblings.</param>
    /// <returns>The updated solution and the relocated document id.</returns>
    internal (Solution Solution, DocumentId RelocatedId) Relocate(
        Solution working,
        Document document,
        DocumentId id,
        CompilationUnitSyntax renamed,
        RepoPath target,
        RepoRoot root,
        ProjectNode? targetNode,
        int siblingIndex)
    {
        var removed = working.RemoveDocument(id);
        var candidates = new List<Project>();
        if (targetNode is not null)
        {
            foreach (var candidate in removed.Projects)
            {
                if (candidate.FilePath is not null && root.PathOf(candidate.FilePath).Equals(targetNode.Path))
                    candidates.Add(candidate);
            }
        }

        var destination = candidates.Count == 0
            ? removed.GetProject(document.Project.Id) ?? document.Project
            : candidates[Math.Min(siblingIndex, candidates.Count - 1)];
        var added = destination.AddDocument(target.FileName, renamed.ToFullString(), folders: document.Folders, filePath: target.Absolute);
        return (added.Project.Solution, added.Id);
    }
}
