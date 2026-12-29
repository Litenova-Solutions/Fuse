namespace Fuse.Protocol.Requests;

/// <summary>One writer registration in an atomic <see cref="EngineRequest.BeginSessions"/> batch.</summary>
/// <param name="Name">The session name the launcher gives the writer.</param>
/// <param name="Paths">Repository-relative path patterns owned by the writer.</param>
/// <param name="Pid">Optional OS process id tied to the registration.</param>
/// <param name="ProcessStartTicks">Optional process start-time stamp matching <paramref name="Pid"/> to guard against PID reuse.</param>
internal sealed record SessionRegistrationSpec(
    string Name,
    string[] Paths,
    int? Pid = null,
    long? ProcessStartTicks = null)
{
    private readonly int? _pid = Pid is > 0 ? Pid : null;
    private readonly long? _processStartTicks = ProcessStartTicks is > 0 ? ProcessStartTicks : null;

    /// <summary>The name. A line without it reads as empty.</summary>
    public string Name { get; init; } = Name ?? "";

    /// <summary>The patterns. A line without them reads as empty.</summary>
    public string[] Paths { get; init; } = Paths ?? [];

    /// <summary>Positive OS process id tied to the registration, or null.</summary>
    public int? Pid
    {
        get => _pid;
        init => _pid = value is > 0 ? value : null;
    }

    /// <summary>Positive OS process start stamp tied to <see cref="Pid"/>, or null.</summary>
    public long? ProcessStartTicks
    {
        get => _processStartTicks;
        init => _processStartTicks = value is > 0 ? value : null;
    }
}
