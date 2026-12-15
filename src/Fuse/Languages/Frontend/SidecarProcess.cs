using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Fuse.Dotnet.Processes;
namespace Fuse.Languages.Frontend;

/// <summary>
///     Hosts one persistent Node.js sidecar worker speaking line-delimited JSON RPC over stdin/stdout, contained via
///     <see cref="BuildContainment"/> and scrubbing inherited <c>NODE_OPTIONS</c>/<c>NODE_PATH</c>.
/// </summary>
internal sealed class SidecarProcess : IDisposable
{
    private readonly string _nodePath;
    private readonly string _scriptPath;
    private readonly string _workingDirectory;
    private readonly long _heapCapBytes;
    private readonly SemaphoreSlim _rpcGate = new(1, 1);
    private readonly Action<string> _log;
    private Process? _process;
    private IDisposable? _containment;
    private int _nextId;
    private int _requestCount;
    private long _lastRssBytes;
    private long _lastUsedTicks;
    private bool _disposed;

    public SidecarProcess(string nodePath, string scriptPath, string workingDirectory, long heapCapBytes, Action<string>? log = null)
    {
        _nodePath = nodePath;
        _scriptPath = scriptPath;
        _workingDirectory = workingDirectory;
        _heapCapBytes = Math.Max(256L * 1024 * 1024, heapCapBytes);
        _log = log ?? (_ => { });
        _lastUsedTicks = Environment.TickCount64;
    }

    /// <summary>Total RPC requests served by the current process instance.</summary>
    public int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary>Last reported resident memory of the sidecar process in bytes.</summary>
    public long LastRssBytes => Volatile.Read(ref _lastRssBytes);

    /// <summary>Monotonic tick count of the most recent request completion.</summary>
    public long LastUsedTicks => Volatile.Read(ref _lastUsedTicks);

    /// <summary>True when the underlying OS process is running.</summary>
    public bool IsRunning => _process is { HasExited: false };

    /// <summary>
    ///     Sends one NDJSON RPC request and returns the parsed response <see cref="JsonDocument"/>. Caller owns and
    ///     disposes the returned document. Starts the sidecar lazily on first request.
    /// </summary>
    public async Task<JsonDocument> CallAsync(string method, Action<Utf8JsonWriter>? writeParams, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureStartedLocked();
            var id = Interlocked.Increment(ref _nextId);
            var payload = BuildRequestLine(id, method, writeParams);
            var process = _process!;
            await process.StandardInput.BaseStream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                KillLocked();
                throw new IOException($"frontend sidecar exited while handling '{method}'");
            }

            Interlocked.Increment(ref _requestCount);
            Volatile.Write(ref _lastUsedTicks, Environment.TickCount64);
            var doc = JsonDocument.Parse(line);
            UpdateRssFromProcessLocked();
            return doc;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            KillLocked();
            throw;
        }
        finally
        {
            _rpcGate.Release();
        }
    }

    /// <summary>Stops and resets the underlying worker process so the next call launches a fresh instance.</summary>
    public async Task RecycleAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return;
        await _rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            KillLocked();
        }
        finally
        {
            _rpcGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _rpcGate.Wait();
        try
        {
            KillLocked();
        }
        finally
        {
            _rpcGate.Release();
            _rpcGate.Dispose();
        }
    }

    private void EnsureStartedLocked()
    {
        if (_process is { HasExited: false })
            return;
        KillLocked();

        var heapMb = Math.Clamp(_heapCapBytes / (1024 * 1024), 256, 4096);
        var hardBytes = Math.Min(6L * 1024 * 1024 * 1024, _heapCapBytes * 2);
        var softBytes = (long)(hardBytes * 0.85);
        var launch = BuildContainment.CreateLaunchOptions(softBytes, hardBytes);

        string fileName = _nodePath;
        IReadOnlyList<string> args = [$"--max-old-space-size={heapMb}", _scriptPath];
        if (launch.WrapCommand is { } wrap)
            (fileName, args) = wrap(fileName, args);

        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = Directory.Exists(_workingDirectory) ? _workingDirectory : Environment.CurrentDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        // Scrub inherited Node environment variables that could break ESM resolution or override heap bounds.
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (key.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase)
                || key.Equals("NODE_PATH", StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment.Remove(key);
            }
        }

        if (launch.EnvironmentOverrides is { } overrides)
        {
            foreach (var (key, value) in overrides)
                psi.Environment[key] = value;
        }

        var process = new Process { StartInfo = psi };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                _log($"frontend sidecar stderr ({Path.GetFileName(_scriptPath)}): {e.Data}");
        };
        if (!process.Start())
            throw new IOException($"could not start frontend sidecar '{_nodePath}'");
        _containment = launch.AttachContainment?.Invoke(process);
        process.BeginErrorReadLine();
        _process = process;
        Interlocked.Exchange(ref _requestCount, 0);
        UpdateRssFromProcessLocked();
    }

    private void UpdateRssFromProcessLocked()
    {
        try
        {
            if (_process is { HasExited: false } p)
            {
                p.Refresh();
                Volatile.Write(ref _lastRssBytes, Math.Max(0, p.WorkingSet64));
            }
            else
            {
                Volatile.Write(ref _lastRssBytes, 0);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Volatile.Write(ref _lastRssBytes, 0);
        }
    }

    private void KillLocked()
    {
        if (_process is { } process)
        {
            _process = null;
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
            {
            }

            ProcessRunner.KillProcessTree(process);
            process.Dispose();
        }

        _containment?.Dispose();
        _containment = null;
        Volatile.Write(ref _lastRssBytes, 0);
        Interlocked.Exchange(ref _requestCount, 0);
    }

    private static byte[] BuildRequestLine(int id, string method, Action<Utf8JsonWriter>? writeParams)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            if (writeParams is not null)
                writeParams(writer);
            else
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        var span = buffer.GetSpan(1);
        span[0] = (byte)'\n';
        buffer.Advance(1);
        return buffer.WrittenSpan.ToArray();
    }
}
