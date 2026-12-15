using System.Text;
using System.Threading.Channels;
namespace Fuse.Telemetry;

/// <summary>
///     Append-only log file for the engine, which has no console. One writer task drains a bounded channel into an
///     open writer and rotates the file at 4 MB while the engine runs, so callers never open, append and close the
///     file per line. A write waits until the writer has taken its line, which keeps the line in the file when the
///     call returns, as the per-line append before it did; a line the writer cannot take in time, and every line
///     after disposal, is dropped rather than thrown, because logging must never fail a request.
/// </summary>
internal sealed class EngineLog : IDisposable
{
    private const long MaxBytes = 4 * 1024 * 1024;
    private const int ChannelCapacity = 1024;
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(5);

    private readonly string _path;
    private readonly Channel<string> _channel;
    private readonly Lock _enqueueLock = new();
    private readonly object _ackLock = new();
    private readonly Task _writerTask;
    private StreamWriter? _writer;
    private long _bytesWritten;
    private long _enqueued;
    private long _written;
    private int _disposed;

    /// <summary>Opens <c>engine.log</c> in <paramref name="directory"/>, moving a log past 4 MB aside to <c>engine.log.1</c> first.</summary>
    public EngineLog(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "engine.log");
        try
        {
            if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                File.Move(_path, _path + ".1", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The writer below still opens what it can; a log that cannot rotate at open is not rotated.
        }

        (_writer, _bytesWritten) = OpenWriter();
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
        _writerTask = Task.Run(WriterLoopAsync);
    }

    /// <summary>The log file's absolute path, which an internal error names so the user can find the details.</summary>
    public string FilePath => _path;

    /// <summary>Appends one timestamped line. A write that fails is dropped rather than thrown.</summary>
    public void Write(string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}";
        long sequence;
        lock (_enqueueLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            sequence = ++_enqueued;
            try
            {
                // The writer drains independently, so a full channel frees a slot without this lock's holder stalling it.
                _channel.Writer.WriteAsync(line, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is ChannelClosedException or InvalidOperationException)
            {
                return;
            }
        }

        WaitWritten(sequence);
    }

    /// <summary>Waits until every line written so far is in the file, or the wait times out.</summary>
    internal void Flush()
    {
        long target;
        lock (_enqueueLock)
            target = _enqueued;
        WaitWritten(target);
    }

    /// <summary>
    ///     Completes the channel and waits, at most 5 seconds, for the writer to drain it and close the file. Lines
    ///     written after disposal are dropped.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        lock (_ackLock)
            Monitor.PulseAll(_ackLock);
        _channel.Writer.TryComplete();
        try
        {
            _writerTask.Wait(AckTimeout);
        }
        catch (Exception e) when (e is AggregateException or OperationCanceledException)
        {
            // The writer drops lines it cannot write; disposal proceeds to close whatever it holds.
        }
    }

    private void WaitWritten(long sequence)
    {
        var deadline = Environment.TickCount64 + (long)AckTimeout.TotalMilliseconds;
        lock (_ackLock)
        {
            while (_written < sequence && Volatile.Read(ref _disposed) == 0 && Environment.TickCount64 < deadline)
                Monitor.Wait(_ackLock, TimeSpan.FromMilliseconds(50));
        }
    }

    private async Task WriterLoopAsync()
    {
        try
        {
            await foreach (var line in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    WriteLineCore(line);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A line that cannot be written is dropped; the next line tries the writer again.
                }

                lock (_ackLock)
                {
                    _written++;
                    Monitor.PulseAll(_ackLock);
                }
            }
        }
        catch (Exception e) when (e is ChannelClosedException or OperationCanceledException)
        {
            // Disposal completed the channel; lines still queued were drained above.
        }
        finally
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private void WriteLineCore(string line)
    {
        if (_writer is null)
            (_writer, _bytesWritten) = OpenWriter();
        if (_writer is null)
            return;
        _writer.WriteLine(line);
        _bytesWritten += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
        if (_bytesWritten > MaxBytes)
            RotateCore();
    }

    private void RotateCore()
    {
        _writer?.Dispose();
        _writer = null;
        try
        {
            if (File.Exists(_path))
                File.Move(_path, _path + ".1", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The reopen below appends to the unrotated file when the move failed.
        }

        (_writer, _bytesWritten) = OpenWriter();
    }

    private (StreamWriter? Writer, long BytesWritten) OpenWriter()
    {
        try
        {
            var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var existing = 0L;
            try
            {
                existing = new FileInfo(_path).Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                existing = 0;
            }

            return (new StreamWriter(stream) { AutoFlush = true }, existing);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, 0);
        }
    }
}
