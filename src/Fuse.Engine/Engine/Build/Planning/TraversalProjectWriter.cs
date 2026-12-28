using System.Security;
using System.Text;
namespace Fuse.Engine.Build;

/// <summary>
///     Writes the SDK-free inline MSBuild traversal project of one coalesced build. The writing is pure.
/// </summary>
internal static class TraversalProjectWriter
{
    /// <summary>
    ///     Creates the SDK-free inline MSBuild traversal project referencing <paramref name="projects"/>, continuing
    ///     past a failing project so every target of the batch builds and its diagnostics can be demultiplexed. The
    ///     engine layer cannot reference the operations traversal of the same shape, so it is stated here.
    /// </summary>
    /// <param name="projects">The absolute normalized project paths of the batch.</param>
    internal static string TraversalProjectXml(IReadOnlyList<string> projects)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");
        sb.AppendLine("  <ItemGroup>");
        foreach (var project in projects)
            sb.Append("    <ProjectReference Include=\"").Append(SecurityElement.Escape(project)).AppendLine("\" />");
        sb.AppendLine("  </ItemGroup>");
        foreach (var target in new[] { "Build", "Rebuild", "Clean", "Restore" })
        {
            sb.AppendLine($"  <Target Name=\"{target}\">");
            sb.AppendLine($"    <MSBuild Projects=\"@(ProjectReference)\" BuildInParallel=\"true\" Targets=\"{target}\" ContinueOnError=\"ErrorAndContinue\" />");
            sb.AppendLine("  </Target>");
        }

        sb.AppendLine("</Project>");
        return sb.ToString();
    }
}
