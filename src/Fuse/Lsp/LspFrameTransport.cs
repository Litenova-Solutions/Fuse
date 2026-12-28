using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
namespace Fuse.Lsp;

/// <summary>
///     Reads and writes Content-Length framed JSON-RPC 2.0 / LSP 3.17 messages over binary streams
///     using a reusable read buffer and pooled write headers without reflection.
/// </summary>
internal sealed class LspFrameTransport : IDisposable
{
    private const int ReadBufferSize = 8192;

    private static ReadOnlySpan<byte> ContentLengthHeaderPrefix => "Content-Length: "u8;
    private static ReadOnlySpan<byte> HeaderTerminator => "\r\n\r\n"u8;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _readBuffer = new byte[ReadBufferSize];
    private readonly List<byte> _headerLine = new(128);
    private int _readOffset;
    private int _readCount;

    public LspFrameTransport(Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        _input = input;
        _output = output;
    }

    internal async Task<byte[]?> ReadMessageAsync(CancellationToken cancellationToken)
    {
        var contentLength = -1;
        _headerLine.Clear();

        while (true)
        {
            if (_readOffset >= _readCount)
            {
                _readCount = await _input.ReadAsync(_readBuffer.AsMemory(0, _readBuffer.Length), cancellationToken).ConfigureAwait(false);
                _readOffset = 0;
                if (_readCount == 0)
                    return null;
            }

            var span = _readBuffer.AsSpan(_readOffset, _readCount - _readOffset);
            var newlineIndex = span.IndexOf((byte)'\n');
            if (newlineIndex < 0)
            {
                for (var i = 0; i < span.Length; i++)
                    _headerLine.Add(span[i]);
                _readOffset = _readCount;
                continue;
            }

            for (var i = 0; i < newlineIndex; i++)
                _headerLine.Add(span[i]);
            _readOffset += newlineIndex + 1;

            var count = _headerLine.Count;
            if (count > 0 && _headerLine[count - 1] == '\r')
                count--;

            if (count == 0)
            {
                if (contentLength >= 0)
                    break;
                _headerLine.Clear();
                continue;
            }

            var line = Encoding.ASCII.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_headerLine)[..count]);
            _headerLine.Clear();
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                var rawLen = line["Content-Length:".Length..].Trim();
                if (int.TryParse(rawLen, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                    contentLength = parsed;
            }
        }

        if (contentLength == 0)
            return [];

        var payload = new byte[contentLength];
        var offset = 0;

        var buffered = _readCount - _readOffset;
        if (buffered > 0)
        {
            var copy = Math.Min(buffered, contentLength);
            Buffer.BlockCopy(_readBuffer, _readOffset, payload, 0, copy);
            _readOffset += copy;
            offset += copy;
        }

        while (offset < contentLength)
        {
            var read = await _input.ReadAsync(payload.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return null;
            offset += read;
        }

        return payload;
    }

    internal async Task WriteMessageAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var headerBuf = ArrayPool<byte>.Shared.Rent(48);
        try
        {
            var pos = 0;
            ContentLengthHeaderPrefix.CopyTo(headerBuf.AsSpan(pos));
            pos += ContentLengthHeaderPrefix.Length;
            Utf8Formatter.TryFormat(payload.Length, headerBuf.AsSpan(pos), out var digits);
            pos += digits;
            HeaderTerminator.CopyTo(headerBuf.AsSpan(pos));
            pos += HeaderTerminator.Length;

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _output.WriteAsync(headerBuf.AsMemory(0, pos), cancellationToken).ConfigureAwait(false);
                await _output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuf);
        }
    }

    public void Dispose() => _writeLock.Dispose();
}
