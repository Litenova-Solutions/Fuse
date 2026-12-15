using System.Diagnostics;
namespace Fuse.Tests.Fixtures;

/// <summary>
///     Polls a condition until it holds, instead of a test guessing how long a watcher, a background re-check or a
///     child process needs. The condition is checked once at once, then every <see cref="PollInterval"/> until the
///     timeout passes, when the wait throws <see cref="TimeoutException"/> naming the timeout, so a condition that
///     never holds fails the test where it waited rather than downstream of a fixed sleep.
/// </summary>
internal static class WaitFor
{
    /// <summary>How long a wait with no stated timeout waits for its condition.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long a wait sleeps between two checks of its condition.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Waits until <paramref name="condition"/> holds, or <paramref name="timeout"/> passes.</summary>
    /// <param name="condition">The condition to poll; an exception it throws ends the wait the same way.</param>
    /// <param name="timeout">How long to poll before giving up. Zero checks the condition once.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="TimeoutException">The condition did not hold within <paramref name="timeout"/>.</exception>
    public static Task WaitForAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        WaitForAsync(() => Task.FromResult(condition()), timeout, cancellationToken);

    /// <summary>Waits until <paramref name="condition"/> holds, or <see cref="DefaultTimeout"/> passes.</summary>
    /// <param name="condition">The condition to poll; an exception it throws ends the wait the same way.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="TimeoutException">The condition did not hold within <see cref="DefaultTimeout"/>.</exception>
    public static Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken = default) =>
        WaitForAsync(condition, DefaultTimeout, cancellationToken);

    /// <summary>Waits until the awaited <paramref name="condition"/> holds, or <paramref name="timeout"/> passes, for a condition that must itself wait on work, such as a workspace sync.</summary>
    /// <param name="condition">The condition to poll; an exception it throws ends the wait the same way.</param>
    /// <param name="timeout">How long to poll before giving up. Zero checks the condition once.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="TimeoutException">The condition did not hold within <paramref name="timeout"/>.</exception>
    public static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must not be negative.");

        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await condition().ConfigureAwait(false))
                return;
            if (elapsed.Elapsed >= timeout)
                throw new TimeoutException($"The condition was not met within {timeout}.");
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until the awaited <paramref name="condition"/> holds, or <see cref="DefaultTimeout"/> passes.</summary>
    /// <param name="condition">The condition to poll; an exception it throws ends the wait the same way.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="TimeoutException">The condition did not hold within <see cref="DefaultTimeout"/>.</exception>
    public static Task WaitForAsync(Func<Task<bool>> condition, CancellationToken cancellationToken = default) =>
        WaitForAsync(condition, DefaultTimeout, cancellationToken);
}
