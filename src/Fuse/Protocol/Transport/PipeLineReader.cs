using System.Buffers;
using System.IO.Pipelines;
namespace Fuse.Protocol.Transport;

/// <summary>
///     Reads newline-terminated UTF-8 frames from a stream that carries several messages back to back, such as a watch
///     stream or a batch connection, over one pooled <see cref="PipeReader"/> with 64 KB buffers. Bytes are read as
///     UTF-8 straight from the pipe buffers and copied out of each frame, so a frame's bytes stay valid after the next
///     read. One line longer than the limit this reader was made with is refused while it grows, before its newline
///     arrives. A stream that ends between frames is a clean end; a stream that ends inside a frame reports that frame
///     as truncated, so the caller can tell a closed connection from a cut-off answer. The reader owns no stream:
///     completing it releases its buffers and leaves the stream open for its owner to dispose.
/// </summary>
internal sealed class PipeLineReader
{
    /// <summary>Maximum UTF-8 byte length accepted for a single pipe line (64 MB), the response limit.</summary>
    public const int MaxLineBytes = 64 * 1024 * 1024;

    private readonly PipeReader _reader;
    private readonly int _maxLineBytes;

    /// <param name="stream">The stream to read lines from.</param>
    /// <param name="maxLineBytes">Maximum byte length accepted for one line before refusing.</param>
    public PipeLineReader(Stream stream, int maxLineBytes = MaxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineBytes);
        _reader = PipeFraming.CreateReader(stream);
        _maxLineBytes = maxLineBytes;
    }

    /// <summary>Completes the pipe reader, releasing its pooled buffers, without closing the stream, which stays its owner's to dispose.</summary>
    public void Complete() => _reader.Complete();

    /// <summary>
    ///     Reads the next line.
    /// </summary>
    /// <returns>
    ///     The line without its newline; the partial line when the stream ended inside it, as a reader of a single
    ///     message has always returned it; or null when the stream ended between lines, before anything of a line was
    ///     read.
    /// </returns>
    /// <exception cref="InvalidDataException">The line exceeds this reader's byte limit.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        if (frame.IsCleanEof)
            return null;
        return System.Text.Encoding.UTF8.GetString(frame.Bytes.Span);
    }

    /// <summary>
    ///     Reads the next frame and says how the stream stood when it ended. A frame cut off by the stream's end comes
    ///     back with <see cref="Frame.IsTruncatedEof"/> set and the bytes that did arrive, so the caller can refuse it
    ///     as incomplete instead of reading it as a whole answer. Callers that hold a frame across the next read must
    ///     copy it first; the frame returned here is already a private copy, valid until the caller drops it.
    /// </summary>
    /// <returns>The frame without its newline, or an empty frame at a clean end.</returns>
    /// <exception cref="InvalidDataException">The line exceeds this reader's byte limit.</exception>
    public async Task<Frame> ReadFrameAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;
            long scanned = 0;
            long lineLength = -1;
            foreach (var segment in buffer)
            {
                var at = segment.Span.IndexOf((byte)'\n');
                if (at >= 0)
                {
                    lineLength = scanned + at;
                    break;
                }

                scanned += segment.Length;
            }

            if (lineLength >= 0)
            {
                if (lineLength > _maxLineBytes)
                {
                    _reader.AdvanceTo(buffer.End);
                    throw new InvalidDataException($"pipe message exceeds the {_maxLineBytes} byte limit");
                }

                var bytes = CopySequence(buffer.Slice(0, (int)lineLength));
                // Examined stops at the consumed position: examining the buffered remainder would make the next
                // read wait for new data even though a whole next frame is already buffered, and a peer waiting
                // for its answer sends no new data, so the connection would deadlock.
                _reader.AdvanceTo(buffer.GetPosition(lineLength + 1));
                return new Frame(bytes, IsTruncatedEof: false);
            }

            if (buffer.Length > _maxLineBytes)
            {
                _reader.AdvanceTo(buffer.End);
                throw new InvalidDataException($"pipe message exceeds the {_maxLineBytes} byte limit");
            }

            if (result.IsCompleted)
            {
                // The frame is read and copied before advancing: advancing returns the pooled buffers, after which
                // the sequence no longer reads its length or its bytes.
                var frame = buffer.IsEmpty
                    ? new Frame(ReadOnlyMemory<byte>.Empty, IsTruncatedEof: false)
                    : new Frame(CopySequence(buffer), IsTruncatedEof: true);
                _reader.AdvanceTo(buffer.End);
                return frame;
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    /// <summary>Copies one sequence into a private array, segment by segment, so the copy outlives the pipe buffer it came from. Callers have already refused a sequence past this reader's byte limit, so its length fits an <see cref="int"/>.</summary>
    private static byte[] CopySequence(ReadOnlySequence<byte> sequence)
    {
        if (sequence.Length > int.MaxValue)
            throw new InvalidDataException("pipe message exceeds the maximum frame length");
        var bytes = new byte[(int)sequence.Length];
        var offset = 0;
        foreach (var segment in sequence)
        {
            segment.Span.CopyTo(bytes.AsSpan(offset));
            offset += segment.Length;
        }

        return bytes;
    }

    /// <summary>
    ///     One frame read from the pipe: its bytes without the newline that ended it, and whether the stream ended
    ///     inside it. An empty frame that is not truncated is the clean end of the stream. A frame that is truncated
    ///     holds the bytes that arrived before the end and is never a whole message.
    /// </summary>
    /// <param name="Bytes">The frame's bytes without its newline; empty at a clean end.</param>
    /// <param name="IsTruncatedEof">True when the stream ended inside this frame, before its newline.</param>
    public readonly record struct Frame(ReadOnlyMemory<byte> Bytes, bool IsTruncatedEof)
    {
        /// <summary>True when the stream ended between frames and nothing of a frame was read.</summary>
        public bool IsCleanEof => Bytes.IsEmpty && !IsTruncatedEof;
    }
}
