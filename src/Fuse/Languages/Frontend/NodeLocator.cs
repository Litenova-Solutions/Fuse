using System.Globalization;
using Fuse.Dotnet.Processes;
using Fuse.Paths;
namespace Fuse.Languages.Frontend;

/// <summary>
///     Discovers a usable Node.js 20+ executable across <c>PATH</c> and common Homebrew, nvm, fnm, volta, and
///     system installation directories, caching the probe result per process.
/// </summary>
internal static class NodeLocator
{
    /// <summary>Minimum Node.js major version required by Fuse's frontend workers.</summary>
    public const int MinimumMajorVersion = 20;

    private static readonly Lazy<ProbeResult> Cached = new(ProbeDefault);

    /// <summary>Returns the cached Node.js discovery outcome for this host.</summary>
    public static ProbeResult Locate() => Cached.Value;

    /// <summary>Parses a <c>node -v</c> output string (for example, <c>v22.14.0</c>) into a major version.</summary>
    internal static int? ParseMajorVersion(string? versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText))
            return null;
        var span = versionText.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
            span = span[1..];
        var dot = span.IndexOf('.');
        var majorSpan = dot >= 0 ? span[..dot] : span;
        return int.TryParse(majorSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) && major > 0
            ? major
            : null;
    }

    private static ProbeResult ProbeDefault()
    {
        var seen = new HashSet<string>(PathRules.FileSystemComparer);
        string? tooOldPath = null;
        int? tooOldMajor = null;

        foreach (var candidate in CandidatePaths())
        {
            if (string.IsNullOrWhiteSpace(candidate) || !seen.Add(candidate))
                continue;
            if (!TryProbeExecutable(candidate, out var version, out var major))
                continue;
            if (major >= MinimumMajorVersion)
                return new ProbeResult(candidate, major, version, null);
            tooOldPath ??= candidate;
            tooOldMajor ??= major;
        }

        if (tooOldPath is not null)
        {
            return new ProbeResult(
                null,
                tooOldMajor,
                null,
                $"Node.js {tooOldMajor} at '{tooOldPath}' is older than Node.js {MinimumMajorVersion}; install Node.js {MinimumMajorVersion}+ to enable frontend checks");
        }

        return new ProbeResult(
            null,
            null,
            null,
            $"Node.js {MinimumMajorVersion}+ was not found on PATH or in standard locations; install Node.js {MinimumMajorVersion}+ to enable frontend checks");
    }

    private static IEnumerable<string> CandidatePaths()
    {
        var exe = OperatingSystem.IsWindows() ? "node.exe" : "node";
        yield return exe;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var full = Path.Combine(dir, exe);
                if (File.Exists(full))
                    yield return full;
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(programFiles))
                yield return Path.Combine(programFiles, "nodejs", exe);
            if (!string.IsNullOrEmpty(home))
            {
                yield return Path.Combine(home, ".volta", "bin", exe);
                yield return Path.Combine(home, "AppData", "Roaming", "fnm", "current", exe);
            }
        }
        else
        {
            yield return "/opt/homebrew/bin/node";
            yield return "/usr/local/bin/node";
            yield return "/usr/bin/node";
            if (!string.IsNullOrEmpty(home))
            {
                yield return Path.Combine(home, ".volta", "bin", "node");
                yield return Path.Combine(home, ".local", "share", "fnm", "aliases", "default", "bin", "node");
                yield return Path.Combine(home, ".nvm", "current", "bin", "node");

                var nvmVersions = Path.Combine(home, ".nvm", "versions", "node");
                foreach (var nodePath in EnumerateNvmNodePaths(nvmVersions))
                    yield return nodePath;
            }
        }
    }

    private static IEnumerable<string> EnumerateNvmNodePaths(string nvmVersions)
    {
        if (!Directory.Exists(nvmVersions))
            yield break;
        foreach (var dir in Directory.EnumerateDirectories(nvmVersions).OrderByDescending(static d => d, StringComparer.Ordinal))
            yield return Path.Combine(dir, "bin", "node");
    }

    private static bool TryProbeExecutable(string executable, out string version, out int major)
    {
        version = "";
        major = 0;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var options = new ProcessLaunchOptions(ScrubNodeVariables: true, MaxCapturedOutputBytes: 4096);
            var result = ProcessRunner.RunAsync(executable, ["-v"], Environment.CurrentDirectory, TimeSpan.FromSeconds(5), options, cts.Token)
                .GetAwaiter().GetResult();
            if (result.ExitCode != 0)
                return false;
            var parsed = ParseMajorVersion(result.Output);
            if (parsed is null)
                return false;
            version = result.Output.Trim();
            major = parsed.Value;
            return true;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Outcome of locating a Node.js executable.</summary>
    internal sealed record ProbeResult(string? ExecutablePath, int? MajorVersion, string? RawVersion, string? Advisory)
    {
        /// <summary>True when a Node.js 20+ executable was located.</summary>
        public bool IsAvailable => !string.IsNullOrEmpty(ExecutablePath);
    }
}
