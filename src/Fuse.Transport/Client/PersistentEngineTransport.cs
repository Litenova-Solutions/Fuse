using System.Collections.Concurrent;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
namespace Fuse.Client;

/// <summary>
///     Long-lived <see cref="IEngineTransport"/> for interactive clients (such as <c>fuse lsp</c>) that multiplexes
///     concurrent requests over one persistent <see cref="EngineClient.PipeSession"/> per repository worktree instead
///     of opening a fresh Unix socket or named pipe per request.
/// </summary>
internal sealed class PersistentEngineTransport : IEngineTransport, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, EngineClient.PipeSession> _sessions = new(StringComparer.Ordinal);
    private int _disposed;

    /// <inheritdoc />
    public Task<EngineResponse> SendAsync(
        RepoRoot root,
        EngineRequest request,
        TimeSpan timeout,
        Action<EngineResponse.Busy>? onBusy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var session = _sessions.GetOrAdd(root.StateDirectory, _ => new EngineClient.PipeSession(root));
        return session.SendAsync(request, timeout, cancellationToken, onBusy);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var sessions = _sessions.Values.ToArray();
        _sessions.Clear();
        foreach (var session in sessions)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort pipe session teardown on client exit.
            }
        }
    }
}
