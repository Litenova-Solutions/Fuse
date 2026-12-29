using Fuse.Paths;
namespace Fuse.Workspace.Indexing;

/// <summary>One document's extracted nodes and edges, stamped with the file state it was scanned from.</summary>
/// <param name="Path">The document, by its repository path.</param>
/// <param name="ProjectName">Owning project name.</param>
/// <param name="Length">The file length the entry was scanned from.</param>
/// <param name="WrittenTicks">The file write time the entry was scanned from.</param>
/// <param name="Checksum">The text checksum the entry was scanned from.</param>
/// <param name="IsSemantic">True when extracted with a Roslyn semantic model; false for a syntax-only entry.</param>
/// <param name="Nodes">Symbols declared in the document.</param>
/// <param name="Edges">Directed relationships recorded from the document.</param>
internal sealed record SymbolEdgeDocumentEntry(
    RepoPath Path,
    string ProjectName,
    long Length,
    long WrittenTicks,
    string Checksum,
    bool IsSemantic,
    IndexedNode[] Nodes,
    IndexedEdge[] Edges);
