namespace Fuse.Tests.Fixtures;

/// <summary>
///     A clock the test moves by hand, for expiries and caches keyed on <see cref="TimeProvider.GetUtcNow"/>. Promoted
///     from the copy <c>ContainerGatingTests</c> kept for itself, so every fixture shares the one fake clock.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private DateTimeOffset _now;

    /// <summary>Starts the clock at the instant <c>ContainerGatingTests</c> started its copy at, so a test written against that copy reads the same dates.</summary>
    public FakeTimeProvider()
        : this(new DateTimeOffset(2026, 10, 29, 0, 0, 0, TimeSpan.Zero))
    {
    }

    /// <summary>Starts the clock at <paramref name="now"/>.</summary>
    /// <param name="now">The instant <see cref="GetUtcNow"/> returns until the clock is advanced.</param>
    public FakeTimeProvider(DateTimeOffset now)
    {
        _now = now;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    /// <summary>Moves the clock by <paramref name="amount"/>, forward for an expiry a test wants behind it.</summary>
    /// <param name="amount">How far to move the clock.</param>
    public void Advance(TimeSpan amount)
    {
        lock (_gate)
            _now = _now.Add(amount);
    }
}
