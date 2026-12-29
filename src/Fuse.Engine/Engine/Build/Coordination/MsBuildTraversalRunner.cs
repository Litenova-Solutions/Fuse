using Fuse.Dotnet.Build;
using Fuse.Dotnet.Processes;
using Fuse.Paths;
using Fuse.Telemetry;
namespace Fuse.Engine.Build;

/// <summary>
///     Runs the one real build of a batch: the ephemeral traversal project under the build slot and lock,
///     one <c>dotnet build</c> with the planned node arguments, and the file log the warnings are read
///     from. The traversal project and log are deleted afterward; nothing is written to the working tree
///     besides the build's own outputs.
/// </summary>
internal sealed class MsBuildTraversalRunner
{
    private static readonly string[] QuietArguments = ["-nologo", "-tl:off", "-v:q", "-clp:ErrorsOnly;NoSummary"];

    private readonly RepoRoot _root;
    private readonly BuildSlotManager _slots;

    /// <summary>Creates the runner for one repository.</summary>
    /// <param name="root">The repository whose state directory holds the traversal project and log.</param>
    /// <param name="slots">The build slot and lock manager.</param>
    public MsBuildTraversalRunner(RepoRoot root, BuildSlotManager slots)
    {
        _root = root;
        _slots = slots;
    }

    /// <summary>
    ///     Runs the one real build of a batch: the ephemeral traversal project under the build lock, one
    ///     <c>dotnet build</c> with the graph and node arguments of the SDK, and the file log the warnings are read
    ///     from. The traversal project and log are deleted afterward; nothing is written to the working tree besides
    ///     the build's own outputs.
    /// </summary>
    /// <param name="projects">The batch's distinct absolute project paths.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    internal async Task<CoalescedBuildCoordinator.BuildOutcome> RunAsync(IReadOnlyList<string> projects, CancellationToken cancellationToken)
    {
        // The machine-wide build slot comes before the per-repository lock, as on every client build path: the
        // wait for a slot can take the whole refusal deadline, and holding this repository's lock through it
        // would block client builds behind an engine that has not built anything yet.
        using var buildSlot = await _slots.AcquireBuildSlotAsync(cancellationToken).ConfigureAwait(false);
        using var buildLock = await _slots.AcquireBuildLockAsync(_root, cancellationToken).ConfigureAwait(false);
        var logDirectory = _root.StateDirectory;
        Directory.CreateDirectory(logDirectory);
        var traversalPath = Path.Combine(logDirectory, $"coalesced-{Guid.NewGuid():N}.proj");
        var logPath = Path.Combine(logDirectory, $"coalesced-{Guid.NewGuid():N}.log");
        try
        {
            await File.WriteAllTextAsync(traversalPath, TraversalProjectWriter.TraversalProjectXml(projects), cancellationToken).ConfigureAwait(false);
            var capabilities = await SdkCapabilities.DetectAsync(_root.Path, cancellationToken).ConfigureAwait(false);
            var mem = OsMemoryReader.Read();
            var arguments = new List<string> { "build", traversalPath };
            arguments.AddRange(BuildNodePlanner.NodeArguments(capabilities.SupportsMultithreadedBuild, BuildNodePlanner.NodeBudget(mem)));
            arguments.AddRange(QuietArguments);
            arguments.AddRange(BuildLog.Arguments(logPath));
            var result = await ProcessRunner.RunAsync("dotnet", arguments, _root.Path, null, BuildNodePlanner.LaunchOptions(mem), cancellationToken).ConfigureAwait(false);
            return new CoalescedBuildCoordinator.BuildOutcome(result.ExitCode, result.Output, ReadLog(logPath));
        }
        finally
        {
            DeleteQuietly(traversalPath);
            DeleteQuietly(logPath);
        }
    }

    /// <summary>The file log text at <paramref name="path"/>, or empty when the build wrote none.</summary>
    /// <param name="path">The build log path.</param>
    private static string ReadLog(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>Deletes <paramref name="path"/> when it can be deleted; cleanup never fails a finished build.</summary>
    /// <param name="path">The ephemeral file to delete.</param>
    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
