namespace Fuse.Protocol.Lsp;

/// <summary>One diagnostic item published to an LSP client for an open document.</summary>
public sealed class LspDiagnosticItem
{
    /// <summary>Compiler or analyzer code (for example, CS0103 or IDE0005).</summary>
    public required string Code { get; init; }

    /// <summary>Diagnostic message, prefixed with <c>[introduced]</c> when introduced since HEAD.</summary>
    public required string Message { get; init; }

    /// <summary>LSP severity: 1 = Error, 2 = Warning, 3 = Information, 4 = Hint.</summary>
    public required int Severity { get; init; }

    /// <summary>Source label such as <c>fuse-roslyn</c> or <c>fuse-analyzer</c>.</summary>
    public required string Source { get; init; }

    /// <summary>True when this diagnostic was introduced relative to HEAD.</summary>
    public bool IsIntroducedSinceHead { get; init; }

    /// <summary>0-based range of the diagnostic.</summary>
    public required LspRange Range { get; init; }
}
