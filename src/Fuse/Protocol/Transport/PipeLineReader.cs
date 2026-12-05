using System.Text;
namespace Fuse.Protocol.Transport;

/// <summary>
///     Reads newline-terminated UTF-8 lines from a stream that carries several messages back to back, such as a watch
///     stream. Bytes read past a newline are kept for the next line, so two lines that arrive in one read are both
///     returned.
/// </summary>
internal sealed class PipeLineReader
{
    /// <summary>Maximum UTF-8 byte length accepted for a single pipe line (64 MB).</summary>
    public const int MaxLineBytes = 64 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[4096];
    private readonly int _maxLineBytes;
    private int _start;
    private int _end;

    /// <param name="stream">The stream to read lines from.</param>
    /// <param name="maxLineBytes">Maximum byte length accepted for one line before refusing.</param>
    public PipeLineReader(Stream stream, int maxLineBytes = MaxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineBytes);
        _stream = stream;
        _maxLineBytes = maxLineBytes;
    }

    /// <summary>Reads the next line.</summary>
    /// <returns>The line without its newline, or null when the stream ended before anything of a line was read.</returns>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_start < _end)
            {
                var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (newline >= 0)
                {
                    var chunkLength = newline - _start;
                    EnsureWithinLimit(line.Length, chunkLength);
                    line.Write(_buffer, _start, chunkLength);
                    _start = newline + 1;
                    return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                }

                var remaining = _end - _start;
                EnsureWithinLimit(line.Length, remaining);
                line.Write(_buffer, _start, remaining);
            }

            _start = 0;
            _end = await _stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
            if (_end == 0)
                return line.Length == 0 ? null : Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
        }
    }

    private void EnsureWithinLimit(long currentLength, int addedBytes)
    {
        if (currentLength + addedBytes > _maxLineBytes)
            throw new InvalidDataException($"pipe message exceeds the {_maxLineBytes} byte limit");
    }
}
