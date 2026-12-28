using System.IO.Pipelines;
namespace Fuse.Protocol.Transport;

/// <summary>
///     How a message travels on an engine pipe: one line of UTF-8 JSON, ended by a newline. The client and the engine
///     read with the same code, so neither depends on the other to know where a message ends. Both directions run on
///     pooled <see cref="PipeReader"/> and <see cref="PipeWriter"/> buffers of
///     <see cref="ProtocolLimits.PipeBufferBytes"/>, and JSON is serialized straight into the writer's buffers as UTF-8
///     through <see cref="ProtocolJson"/>, with no string in between. A connection that carries messages back to back is read with one
///     <see cref="PipeLineReader"/>, which keeps the bytes past each newline for the next line; the one-shot reader here
///     is for a connection with at most one message in flight in its direction, a request, its answer, or the next
///     request of a batch sent one at a time.
/// </summary>
internal static class PipeFraming
{
    /// <summary>
    ///     The pooled reader over <paramref name="stream"/> that every pipe read goes through: 64 KB buffers, so a
    ///     common answer is read without growing the pipe, and a large one grows it to its limit only. The reader
    ///     leaves the stream open when it completes; the stream's owner disposes it.
    /// </summary>
    /// <param name="stream">The stream to read frames from.</param>
    public static PipeReader CreateReader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return PipeReader.Create(stream, new StreamPipeReaderOptions(
            bufferSize: ProtocolLimits.PipeBufferBytes,
            minimumReadSize: ProtocolLimits.PipeBufferBytes,
            leaveOpen: true));
    }

    /// <summary>
    ///     The pooled writer over <paramref name="stream"/> that every pipe write goes through, with the same 64 KB
    ///     buffers as the reader. Completing the writer closes the stream, as the connection's owner expects when it
    ///     abandons the connection.
    /// </summary>
    /// <param name="stream">The stream to write frames to.</param>
    public static PipeWriter CreateWriter(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return PipeWriter.Create(stream, new StreamPipeWriterOptions(minimumBufferSize: ProtocolLimits.PipeBufferBytes, leaveOpen: false));
    }

    /// <summary>
    ///     Reads one newline-terminated UTF-8 line, for a connection with at most one message in flight in its
    ///     direction. Nothing may follow the newline in the same read: bytes past it are left unread, so a stream of
    ///     messages written back to back is read with <see cref="PipeLineReader"/> instead. The line is bounded by the
    ///     largest wire kind (<see cref="ProtocolLimits.MaxJudgeRequestBytes"/>); readers that know their kind pass
    ///     that kind's limit to <see cref="PipeLineReader"/> instead.
    /// </summary>
    /// <returns>The line without its newline; the partial line when the stream ended inside it; or null when the stream ended before anything was read.</returns>
    /// <exception cref="InvalidDataException">The line exceeds the largest wire kind's byte limit.</exception>
    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var reader = new PipeLineReader(stream, ProtocolLimits.MaxJudgeRequestBytes);
        try
        {
            return await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            reader.Complete();
        }
    }
}
