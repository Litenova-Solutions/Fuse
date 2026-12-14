using System.Diagnostics;
namespace Fuse.Dotnet.Processes;

/// <summary>
///     Optional environment overrides, command wrapper, and post-start attachment hook passed to
///     <see cref="ProcessRunner.RunAsync(string, IEnumerable{string}, string, TimeSpan?, ProcessLaunchOptions?, CancellationToken)"/>
///     so build and test operations can enforce child heap limits and OS-level memory containment without coupling
///     <see cref="ProcessRunner"/> to platform policy.
/// </summary>
/// <param name="EnvironmentOverrides">Extra environment variables to set on the child process.</param>
/// <param name="MemoryHighBytes">Optional soft memory throttle threshold in bytes.</param>
/// <param name="MemoryMaxBytes">Optional hard memory ceiling in bytes.</param>
/// <param name="WrapCommand">Optional wrapper transforming the executable and argument list before launch (for example, <c>systemd-run --user --scope</c>).</param>
/// <param name="AttachContainment">Optional callback invoked immediately after <see cref="Process.Start()"/> to attach OS containment (for example, a Windows Job Object), returning a handle disposed when the process exits.</param>
/// <param name="ScrubNodeVariables">When true, strips inherited <c>NODE_OPTIONS</c> and <c>NODE_PATH</c> before applying <paramref name="EnvironmentOverrides"/>.</param>
/// <param name="MaxCapturedOutputBytes">Optional captured output limit in UTF-8 bytes; defaults to 16 MB.</param>
internal sealed record ProcessLaunchOptions(
    IReadOnlyDictionary<string, string>? EnvironmentOverrides = null,
    long? MemoryHighBytes = null,
    long? MemoryMaxBytes = null,
    Func<string, IReadOnlyList<string>, (string FileName, IReadOnlyList<string> Arguments)>? WrapCommand = null,
    Func<Process, IDisposable?>? AttachContainment = null,
    bool ScrubNodeVariables = false,
    int? MaxCapturedOutputBytes = null);
