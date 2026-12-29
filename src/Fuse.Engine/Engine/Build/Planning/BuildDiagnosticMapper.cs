using Fuse.Dotnet.Build;
using Fuse.Protocol.Swarm;
namespace Fuse.Engine.Build;

/// <summary>
///     Maps one parsed build diagnostic to its report item, naming its owning project or no project when
///     the diagnostic is shared. The mapping is pure.
/// </summary>
internal static class BuildDiagnosticMapper
{
    /// <summary>One parsed error as the report carries it, naming its owning project or no project when shared.</summary>
    /// <param name="error">The parsed build error.</param>
    /// <param name="owner">The project owning the error's file, or null when no batch project owns it.</param>
    internal static BuildVerifyReport.DiagnosticItem ToItem(BuildDiagnostic error, string? owner) =>
        new(error.File, error.Line ?? 0, error.Column ?? 0, error.Code, error.Message, ProjectName(owner));

    /// <summary>One parsed warning as the report carries it, naming its owning project or no project when shared.</summary>
    /// <param name="warning">The parsed build warning.</param>
    /// <param name="owner">The project owning the warning's file, or null when no batch project owns it.</param>
    internal static BuildVerifyReport.DiagnosticItem ToItem(BuildWarning warning, string? owner) =>
        new(warning.File, warning.Line, warning.Column, warning.Code, warning.Message, ProjectName(owner));

    /// <summary>A project's name without its folder or extension, or empty for a shared diagnostic.</summary>
    /// <param name="project">The owning project path, or null.</param>
    internal static string ProjectName(string? project) =>
        project is null ? "" : Path.GetFileNameWithoutExtension(project) ?? "";
}
