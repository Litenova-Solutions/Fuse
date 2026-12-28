namespace Fuse.Engine.Scheduling;

/// <summary>
///     A scheduler lane: the priority class a request waits in. Interactive IDE and language-server reads and
///     inline post-edit checks go first, then agent commands and MCP calls, then background work, and within
///     one lane requests run in arrival order.
/// </summary>
internal enum SchedulerLane
{
    /// <summary>IDE and language-server reads on a pinned generation, plus the inline post-edit and stopping checks an agent waits on while it works.</summary>
    Interactive = 0,

    /// <summary>Agent commands and MCP calls: checks, scoped checks and test plans a person or a host asked for.</summary>
    Agent = 1,

    /// <summary>The command lane under its earlier name; the same lane value as <see cref="Agent"/>.</summary>
    Command = Agent,

    /// <summary>Background checking and warming, which yields to every request a caller waits on.</summary>
    Background = 2,
}
