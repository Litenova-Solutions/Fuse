using System.Globalization;
using System.Text;
namespace Fuse.Lsp;

/// <summary>
///     Reads and writes Content-Length framed JSON-RPC 2.0 / LSP 3.17 messages over binary streams
///     without reflection or buffering surprises.
/// </summary>
internal sealed class LspFrameTransport : IDisposable
{
    private static readonly Encoding HeaderEncoding = Encoding.ASCII;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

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
        var headerBytes = new List<byte>(128);
        var single = new byte[1];

        while (true)
        {
            var read = await _input.ReadAsync(single.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return null;

            var b = single[0];
            if (b == '\n')
            {
                var count = headerBytes.Count;
                if (count > 0 && headerBytes[count - 1] == '\r')
                    count--;

                if (count == 0)
                {
                    if (contentLength >= 0)
                        break;
                    headerBytes.Clear();
                    continue;
                }

                var line = HeaderEncoding.GetString(headerBytes.ToArray(), 0, count);
                headerBytes.Clear();
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    var rawLen = line["Content-Length:".Length..].Trim();
                    if (int.TryParse(rawLen, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                        contentLength = parsed;
                }
            }
            else
            {
                headerBytes.Add(b);
            }
        }

        if (contentLength == 0)
            return [];

        var payload = new byte[contentLength];
        var offset = 0;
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
        var header = HeaderEncoding.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"Content-Length: {payload.Length}\r\n\r\n"));

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await _output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose() => _writeLock.Dispose();
}
