using System.Collections.Concurrent;
using System.Text.Json;
using Fuse.Telemetry;
namespace Fuse.Languages.Frontend;

/// <summary>
///     Manages bounded pools of persistent frontend Node.js sidecar workers (TypeScript/Svelte, ESLint, and Vitest)
///     sized automatically from <see cref="MachineMemoryBudget"/> with shard affinity, request/heap recycle ceilings,
///     and a dedicated async admission semaphore separate from Roslyn CPU readers.
/// </summary>
internal sealed class FrontendWorkerPool : IDisposable
{
    private const int RecycleAfterRequests = 400;

    private readonly Action<string> _log;
    private readonly long _engineCeilingBytes;
    private readonly ConcurrentDictionary<string, SidecarProcess> _workers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _admission;
    private readonly int _maxTotalWorkers;
    private readonly long _perWorkerHeapBytes;
    private readonly string? _workersDirectoryOverride;
    private bool _disposed;

    public FrontendWorkerPool(long engineCeilingBytes = 0, Action<string>? log = null, string? workersDirectoryOverride = null)
    {
        _log = log ?? (_ => { });
        _workersDirectoryOverride = workersDirectoryOverride;
        var mem = OsMemoryReader.Read();
        _engineCeilingBytes = engineCeilingBytes > 0
            ? engineCeilingBytes
            : MachineMemoryBudget.ResolveEngineCeilingBytes(mem.TotalBytes);
        var combinedBudget = MachineMemoryBudget.CombinedSidecarBudgetBytes(_engineCeilingBytes, mem.AvailableBytes);
        // Scale worker pool from 2 (16 GB CI runner) up to 8 (4 TS/Svelte + 2 ESLint + 2 Vitest on workstations).
        _maxTotalWorkers = (int)Math.Clamp(combinedBudget / (512L * 1024 * 1024), 2, 8);
        _perWorkerHeapBytes = Math.Clamp(combinedBudget / _maxTotalWorkers, 256L * 1024 * 1024, 1536L * 1024 * 1024);
        _admission = new SemaphoreSlim(_maxTotalWorkers, _maxTotalWorkers);
    }

    /// <summary>Maximum concurrent frontend sidecars allowed by the resolved machine budget.</summary>
    public int MaxTotalWorkers => _maxTotalWorkers;

    /// <summary>Resolved per-worker V8 heap cap in bytes.</summary>
    public long PerWorkerHeapBytes => _perWorkerHeapBytes;

    /// <summary>Combined RSS across all active frontend sidecars in bytes.</summary>
    public long TotalMemoryUsageBytes()
    {
        long total = 0;
        foreach (var worker in _workers.Values)
            total += worker.LastRssBytes;
        return total;
    }

    /// <summary>
    ///     Sends one RPC to the affinity-matched worker for <paramref name="affinityKey"/> and
    ///     <paramref name="scriptFileName"/>, recycling automatically past the request or heap ceiling.
    /// </summary>
    public async Task<JsonDocument> CallAsync(
        string scriptFileName,
        string affinityKey,
        string workingDirectory,
        string method,
        Action<Utf8JsonWriter>? writeParams,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var node = NodeLocator.Locate();
        if (!node.IsAvailable)
            throw new InvalidOperationException(node.Advisory ?? "Node.js 20+ is unavailable");

        await _admission.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var scriptPath = WorkerExtractor.WorkerScriptPath(scriptFileName, _workersDirectoryOverride);
            var key = $"{scriptFileName}|{affinityKey}";
            var worker = GetOrCreateWorker(key, node.ExecutablePath!, scriptPath, workingDirectory);
            if (worker.RequestCount >= RecycleAfterRequests || worker.LastRssBytes > _perWorkerHeapBytes * 2)
                await worker.RecycleAsync(cancellationToken).ConfigureAwait(false);

            return await worker.CallAsync(method, writeParams, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _admission.Release();
        }
    }

    /// <summary>Recycles any worker whose affinity key starts with <paramref name="prefix"/>.</summary>
    public async Task InvalidatePrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        foreach (var (key, worker) in _workers)
        {
            if (key.Contains(prefix, StringComparison.Ordinal))
                await worker.RecycleAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sheds all resident sidecar workers to reclaim memory under host pressure.</summary>
    public async Task ShedAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _workers.ToArray();
        foreach (var (key, worker) in snapshot)
        {
            if (_workers.TryRemove(key, out _))
            {
                await worker.RecycleAsync(cancellationToken).ConfigureAwait(false);
                worker.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var (key, worker) in _workers.ToArray())
        {
            if (_workers.TryRemove(key, out _))
                worker.Dispose();
        }

        _admission.Dispose();
    }

    private SidecarProcess GetOrCreateWorker(string key, string nodePath, string scriptPath, string workingDirectory)
    {
        if (_workers.TryGetValue(key, out var existing))
            return existing;

        EvictLeastRecentlyUsedIfAtCap();
        return _workers.GetOrAdd(key, _ => new SidecarProcess(nodePath, scriptPath, workingDirectory, _perWorkerHeapBytes, _log));
    }

    private void EvictLeastRecentlyUsedIfAtCap()
    {
        if (_workers.Count < _maxTotalWorkers)
            return;
        var oldest = _workers.OrderBy(kv => kv.Value.LastUsedTicks).FirstOrDefault();
        if (oldest.Key is not null && _workers.TryRemove(oldest.Key, out var evicted))
            evicted.Dispose();
    }
}
