namespace Fuse.Graph;

/// <summary>
///     The facts a project's package references state about the project itself: whether its packages are a known
///     test framework, whether they include Testcontainers, and the namespace its name sanitizes to when MSBuild
///     reports no RootNamespace.
/// </summary>
internal sealed class ProjectPackageFacts
{
    /// <summary>True when <paramref name="packages"/> name a Testcontainers package, whose tests need a container runtime running.</summary>
    internal bool InfraOf(HashSet<string> packages) =>
        packages.Any(p => p.Equals("Testcontainers", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Testcontainers.", StringComparison.OrdinalIgnoreCase));

    /// <summary>The test framework <paramref name="packages"/> name, or <see cref="TestFramework.Unknown"/> when none of them is one Fuse knows.</summary>
    internal TestFramework FrameworkOf(HashSet<string> packages)
    {
        if (packages.Any(p => p.Equals("xunit.v3", StringComparison.OrdinalIgnoreCase) || p.StartsWith("xunit.v3.", StringComparison.OrdinalIgnoreCase)))
            return TestFramework.XUnit;
        if (packages.Any(p => p.Equals("TUnit", StringComparison.OrdinalIgnoreCase) || p.StartsWith("TUnit.", StringComparison.OrdinalIgnoreCase)))
            return TestFramework.TUnit;
        if (packages.Contains("MSTest") || packages.Contains("MSTest.Sdk") || packages.Contains("MSTest.TestFramework") || packages.Contains("MSTest.TestAdapter"))
            return TestFramework.MSTest;
        return packages.Contains("NUnit") || packages.Contains("NUnit3TestAdapter") ? TestFramework.NUnit : TestFramework.Unknown;
    }

    /// <summary>Sanitizes a fallback project name into a dotted C# namespace when MSBuild reports no <c>RootNamespace</c>.</summary>
    internal string SanitizeNamespace(string projectName)
    {
        var segments = projectName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var chars = segments[i].Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
            var segment = new string(chars);
            segments[i] = segment.Length > 0 && char.IsDigit(segment[0]) ? "_" + segment : segment;
        }

        return string.Join('.', segments);
    }
}
