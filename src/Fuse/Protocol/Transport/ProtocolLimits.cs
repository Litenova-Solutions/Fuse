namespace Fuse.Protocol.Transport;

/// <summary>
///     Wire frame size limits and shared buffer sizes for the engine named-pipe protocol, enforced symmetrically by the
///     client and the engine.
/// </summary>
internal static class ProtocolLimits
{
    /// <summary>Maximum UTF-8 byte length of a standard request frame: 16 MB.</summary>
    public const int MaxRequestBytes = 16 * 1024 * 1024;

    /// <summary>Maximum UTF-8 byte length of a judge request carrying inline candidate diffs: 128 MB.</summary>
    public const int MaxJudgeRequestBytes = 128 * 1024 * 1024;

    /// <summary>Maximum UTF-8 byte length of one engine response frame: 64 MB.</summary>
    public const int MaxResponseBytes = 64 * 1024 * 1024;

    /// <summary>Maximum UTF-8 byte length of one pushed watch event frame: 16 MB.</summary>
    public const int MaxWatchEventBytes = 16 * 1024 * 1024;

    /// <summary>Pooled read/write buffer segment size for <c>System.IO.Pipelines.PipeReader</c>: 64 KB.</summary>
    public const int PipeBufferBytes = 64 * 1024;
}
