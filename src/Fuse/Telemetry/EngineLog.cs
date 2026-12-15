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
            else if (File.Exists(_path))
                _bytesWritten = new FileInfo(_path).Length;
            using (new FileStream(_path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The writer below still appends what it can; a log that cannot rotate at open is not rotated.
        }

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
        var batch = new List<string>(32);
        try
        {
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (_channel.Reader.TryRead(out var line))
                    batch.Add(line);
                if (batch.Count == 0)
                    continue;
                try
                {
                    WriteBatchCore(batch);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A batch that cannot be written is dropped; the next batch tries the file again.
                }

                lock (_ackLock)
                {
                    _written += batch.Count;
                    Monitor.PulseAll(_ackLock);
                }
            }
        }
        catch (Exception e) when (e is ChannelClosedException or OperationCanceledException)
        {
            // Disposal completed the channel; lines still queued were drained above.
        }
    }

    private void WriteBatchCore(List<string> batch)
    {
        if (_bytesWritten > MaxBytes)
            RotateCore();
        using (var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var writer = new StreamWriter(stream))
        {
            foreach (var line in batch)
            {
                writer.WriteLine(line);
                _bytesWritten += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
            }
        }

        if (_bytesWritten > MaxBytes)
            RotateCore();
    }

    private void RotateCore()
    {
        try
        {
            if (File.Exists(_path))
                File.Move(_path, _path + ".1", overwrite: true);
            _bytesWritten = 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next append continues into the unrotated file when the move failed.
        }
    }
}
