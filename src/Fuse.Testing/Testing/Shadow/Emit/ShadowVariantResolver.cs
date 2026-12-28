using Fuse.Testing.Model;
using Microsoft.CodeAnalysis;
namespace Fuse.Testing.Shadow;

/// <summary>Resolves which built variant of a project a shadow folder holds, and names its output files.</summary>
internal sealed class ShadowVariantResolver
{
    /// <summary>
    ///     The variant of a referenced project a build for <paramref name="folder"/> loads: the one built for the
    ///     nearest framework it accepts, preferring its own family, or null when no single variant can be named. A
    ///     lone candidate stands whatever the folders say: it is the only build the test project can load.
    /// </summary>
    internal static Project? NearestVariant(string? folder, IReadOnlyList<Project> candidates)
    {
        if (candidates.Count == 1)
            return candidates[0];
        if (folder is null || TargetFramework.ParseFolder(folder) is not { } requester)
            return null;
        var accepted = new List<(Project Candidate, TargetFramework Framework)>();
        foreach (var candidate in candidates)
        {
            if (FrameworkFolder(candidate) is { } candidateFolder
                && TargetFramework.ParseFolder(candidateFolder) is { } candidateFramework
                && requester.Accepts(candidateFramework))
                accepted.Add((candidate, candidateFramework));
        }

        return accepted
            .OrderByDescending(x => x.Framework.Family == requester.Family)
            .ThenByDescending(x => x.Framework.Version)
            .Select(x => x.Candidate)
            .FirstOrDefault();
    }

    /// <summary>The framework folder of <paramref name="project"/>'s build output, which names its target framework, or null when it has no build output.</summary>
    internal static string? FrameworkFolder(Project project) =>
        project.OutputFilePath is { } output ? Path.GetFileName(Path.GetDirectoryName(output)) : null;

    /// <summary>The project <paramref name="id"/> names in <paramref name="solution"/>, which the closure the plan pinned was built from.</summary>
    internal static Project ProjectFor(Solution solution, ProjectId id) =>
        solution.GetProject(id) ?? throw new InvalidOperationException("solution has no project for an emitted id.");

    /// <summary>The file name of <paramref name="project"/>'s build output, which the shadow names its copy after.</summary>
    internal static string OutputFileName(Project project) =>
        Path.GetFileName(project.OutputFilePath ?? throw new InvalidOperationException("project has no build output path."));
}
