namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Classifies an extraction workspace message as a transient host failure rather than a project failure: the
///     BuildHost did not respond, exited, disconnected or timed out. Each marker needs a non-letter-or-digit on
///     both sides, so a project or directory named like one does not read as a host failure.
/// </summary>
internal sealed class TransientFailureClassifier
{
    /// <summary>
    ///     True when <paramref name="message"/> reports the extraction host rather than the project: the BuildHost
    ///     did not respond, exited, disconnected or timed out. Such a failure is never recorded as the project's
    ///     load failure, and the extraction is tried once more. Each marker needs a non-letter-or-digit on both
    ///     sides, so a project or directory named like one (a timeout policy test) does not read as a host failure.
    /// </summary>
    internal bool IsTransient(string message) =>
        ContainsBounded(message, "buildhost pid")
        || ContainsBounded(message, "buildhost process")
        || ContainsBounded(message, "build host")
        || ContainsBounded(message, "not responding")
        || ContainsBounded(message, "timed out")
        || ContainsBounded(message, "timeout")
        || ContainsBounded(message, "disconnected")
        || ContainsBounded(message, "disconnect");

    private bool ContainsBounded(string message, string marker)
    {
        var index = 0;
        while ((index = message.IndexOf(marker, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(message[index - 1]);
            var end = index + marker.Length;
            var after = end == message.Length || !char.IsLetterOrDigit(message[end]);
            if (before && after)
                return true;
            index++;
        }

        return false;
    }
}
