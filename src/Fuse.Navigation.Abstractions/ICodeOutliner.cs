using Fuse.Navigation.Abstractions.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Abstractions;

/// <summary>
///     Outlines the declared surface of C# files from their parsed syntax trees: namespaces, types with modifiers,
///     generic parameters, base lists and attributes, and member signatures with bodies stripped. Files loaded in
///     the given <see cref="Solution"/> outline from their documents; other files are parsed from disk.
/// </summary>
public interface ICodeOutliner
{
    /// <summary>Outlines each file in <paramref name="files"/>.</summary>
    /// <param name="solution">The solution whose loaded documents are preferred over disk parsing.</param>
    /// <param name="root">The repository owning the files.</param>
    /// <param name="files">The C# files to outline, in the order they should be read.</param>
    /// <param name="typesOnly">True for one compact line per declared type with members and doc comments omitted.</param>
    /// <param name="cancellationToken">Cancels the outline.</param>
    /// <returns>The outlined files with their type and member counts.</returns>
    Task<CodeOutlineResult> OutlineAsync(
        Solution solution,
        RepoRoot root,
        IReadOnlyList<RepoPath> files,
        bool typesOnly,
        CancellationToken cancellationToken);
}
