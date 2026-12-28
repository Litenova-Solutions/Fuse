namespace Fuse.Protocol.Lsp;

/// <summary>One target file location returned by definition, declaration, typeDefinition, implementation, or references.</summary>
public sealed class LspLocation
{
    /// <summary>Absolute file system path (project source or cached decompiled metadata file).</summary>
    public required string FilePath { get; init; }

    /// <summary>0-based range inside <see cref="FilePath"/>.</summary>
    public required LspRange Range { get; init; }
}
