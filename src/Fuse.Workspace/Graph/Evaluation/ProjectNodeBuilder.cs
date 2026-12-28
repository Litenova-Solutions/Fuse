using Fuse.Paths;
using Microsoft.Build.Evaluation;
namespace Fuse.Graph;

/// <summary>
///     Builds one <see cref="ProjectNode"/> from a project's MSBuild evaluations: the outer evaluation, plus each
///     inner evaluation of a multi-targeted project, with their items unioned. The node is what the graph answers
///     from, so every item type read here is a file the project owns, references, or is configured by.
/// </summary>
internal sealed class ProjectNodeBuilder
{
    private static readonly string[] TestFrameworkPackages =
    ["xunit", "xunit.v3", "xunit.core", "NUnit", "MSTest", "MSTest.TestFramework", "Microsoft.Testing.Platform", "TUnit", "Microsoft.NET.Test.Sdk"];

    private readonly ProjectFileSets _fileSets;
    private readonly ProjectPackageFacts _packageFacts;

    public ProjectNodeBuilder()
    {
        _fileSets = new ProjectFileSets();
        _packageFacts = new ProjectPackageFacts();
    }

    internal ProjectNode Build(RepoRoot root, List<Project> evaluations, IReadOnlyList<RepoPath> listedSources)
    {
        var project = evaluations[0];
        var dir = project.DirectoryPath;
        RepoPath Full(string include) => root.PathOf(System.IO.Path.Combine(dir, include));

        var path = root.PathOf(project.FullPath);
        var sources = new HashSet<RepoPath>();
        var nonSources = new HashSet<RepoPath>();
        var additionalFiles = new HashSet<RepoPath>();
        var buildOnlyReferences = new HashSet<RepoPath>();
        var references = new HashSet<RepoPath>();
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputs = new HashSet<RepoPath> { path };
        var isTestProperty = false;
        var isTestingPlatformApplication = false;
        var enableDefaultCompileItems = true;
        var analyzerConfigItems = new HashSet<RepoPath>();
        var targetFrameworks = new List<string>();
        foreach (var evaluation in evaluations)
        {
            // The outer evaluation of a multi-targeted project names no single framework; each inner
            // evaluation names its own in TargetFramework, and a single-targeted outer evaluation names its one.
            var evaluatedFramework = evaluation.GetPropertyValue("TargetFramework").Trim();
            if (evaluatedFramework.Length > 0 && !targetFrameworks.Contains(evaluatedFramework, StringComparer.OrdinalIgnoreCase))
                targetFrameworks.Add(evaluatedFramework);
            foreach (var item in evaluation.GetItems("Compile"))
                sources.Add(Full(item.EvaluatedInclude));
            foreach (var itemType in new[] { "Content", "None", "RazorComponent", "AdditionalFiles" })
            {
                foreach (var item in evaluation.GetItems(itemType))
                {
                    if (PathRules.IsRazorSource(item.EvaluatedInclude))
                        sources.Add(Full(item.EvaluatedInclude));
                }
            }

            foreach (var item in evaluation.GetItems("EmbeddedResource"))
            {
                if (item.EvaluatedInclude.Length > 0 && !PathRules.IsRazorSource(item.EvaluatedInclude))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            foreach (var item in evaluation.GetItems("Content"))
            {
                if (item.EvaluatedInclude.Length > 0 && !PathRules.IsRazorSource(item.EvaluatedInclude))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            foreach (var item in evaluation.GetItems("AdditionalFiles"))
            {
                if (item.EvaluatedInclude.Length == 0)
                    continue;
                additionalFiles.Add(Full(item.EvaluatedInclude));
                if (!PathRules.IsRazorSource(item.EvaluatedInclude))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            foreach (var item in evaluation.GetItems("None"))
            {
                var copy = item.GetMetadataValue("CopyToOutputDirectory");
                // A None item that copies to the output is a file the project uses without compiling it. A source a
                // project names only as None, with no copy, is one it keeps without compiling: a non-source either way,
                // and the ExceptWith below keeps a file the project also compiles a source.
                if (item.EvaluatedInclude.Length > 0 && !PathRules.IsRazorSource(item.EvaluatedInclude)
                    && ((copy.Length > 0 && !copy.Equals("Never", StringComparison.OrdinalIgnoreCase)) || PathRules.IsSource(item.EvaluatedInclude)))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            // MSBuild passes EditorConfigFiles items to the compiler as analyzerconfig arguments; a
            // project names a custom one (such as StyleRules.editorconfig) with that item type.
            foreach (var itemType in new[] { "EditorConfigFiles", "AnalyzerConfigFiles" })
            {
                foreach (var item in evaluation.GetItems(itemType))
                {
                    if (item.EvaluatedInclude.Length > 0)
                        analyzerConfigItems.Add(Full(item.EvaluatedInclude));
                }
            }

            foreach (var item in evaluation.GetItems("ProjectReference"))
            {
                if (item.GetMetadataValue("ReferenceOutputAssembly").Equals("false", StringComparison.OrdinalIgnoreCase))
                    buildOnlyReferences.Add(Full(item.EvaluatedInclude));
            }

            references.UnionWith(evaluation.GetItems("ProjectReference").Select(i => Full(i.EvaluatedInclude)));
            packages.UnionWith(evaluation.GetItems("PackageReference").Select(i => i.EvaluatedInclude));
            if (evaluation.GetPropertyValue("EnableDefaultCompileItems").Equals("false", StringComparison.OrdinalIgnoreCase))
                enableDefaultCompileItems = false;
            isTestProperty |= evaluation.GetPropertyValue("IsTestProject").Equals("true", StringComparison.OrdinalIgnoreCase);
            isTestingPlatformApplication |= evaluation.GetPropertyValue("IsTestingPlatformApplication").Equals("true", StringComparison.OrdinalIgnoreCase)
                                            && !evaluation.GetPropertyValue("UseMicrosoftTestingPlatformRunner").Equals("false", StringComparison.OrdinalIgnoreCase);
            foreach (var import in evaluation.Imports)
            {
                // Most imports are the SDK's, outside the repository; testing the spelling first keeps them from
                // costing a file system call each.
                var importPath = import.ImportedProject.FullPath;
                if (root.Contains(importPath)
                    && !importPath.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    inputs.Add(root.PathOf(importPath));
            }
        }

        // A file the project compiles is a source even when another item also names it.
        nonSources.ExceptWith(sources);
        var excludedSources = _fileSets.ExcludedSourcesOf(root, dir, sources, additionalFiles, listedSources);
        var analyzerConfigFiles = _fileSets.AnalyzerConfigFilesOf(root, dir, sources, additionalFiles, analyzerConfigItems);
        var isTest = isTestProperty || packages.Any(p => TestFrameworkPackages.Contains(p, StringComparer.OrdinalIgnoreCase));
        // The project itself says whether it is a platform test application; global.json only decides how dotnet test
        // reaches it, which the client reads when it runs the plan.
        var isTestingPlatform = isTestingPlatformApplication;
        var framework = _packageFacts.FrameworkOf(packages);
        var requiresContainerRuntime = _packageFacts.InfraOf(packages);
        var targetPaths = evaluations.Select(e => e.GetPropertyValue("TargetPath").Trim())
            .Where(t => t.Length > 0)
            .Select(t => System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, t)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var outputType = evaluations.Select(e => e.GetPropertyValue("OutputType")).FirstOrDefault(o => o.Length > 0) ?? "";
        var isWeb = evaluations.Any(e => e.GetPropertyValue("UsingMicrosoftNETSdkWeb").Equals("true", StringComparison.OrdinalIgnoreCase));

        var assets = project.GetPropertyValue("ProjectAssetsFile");
        var runSettings = evaluations.Select(e => e.GetPropertyValue("RunSettingsFilePath").Trim()).FirstOrDefault(s => s.Length > 0);
        var projectName = System.IO.Path.GetFileNameWithoutExtension(project.FullPath);
        var rootNamespace = evaluations.Select(e => e.GetPropertyValue("RootNamespace").Trim()).FirstOrDefault(r => r.Length > 0);
        if (string.IsNullOrEmpty(rootNamespace))
            rootNamespace = _packageFacts.SanitizeNamespace(projectName);
        return new ProjectNode
        {
            Path = path,
            Name = projectName,
            RootNamespace = rootNamespace,
            Directory = root.PathOf(dir.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)),
            References = [.. references],
            Sources = sources,
            NonSources = nonSources,
            EnableDefaultCompileItems = enableDefaultCompileItems,
            ExcludedSources = excludedSources,
            AnalyzerConfigFiles = analyzerConfigFiles,
            TargetFrameworks = targetFrameworks,
            AdditionalFiles = additionalFiles,
            PackageReferences = packages,
            BuildOnlyReferences = [.. buildOnlyReferences],
            EvaluationInputs = inputs,
            AssetsFile = Full(string.IsNullOrEmpty(assets) ? System.IO.Path.Combine("obj", "project.assets.json") : assets),
            IsTest = isTest,
            UsesTestingPlatform = isTestingPlatform,
            Framework = framework,
            RequiresContainerRuntime = requiresContainerRuntime,
            TargetPaths = targetPaths,
            RunSettings = runSettings is null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, runSettings)),
            IsExecutable = !isTest && (outputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) || outputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase) || isWeb),
        };
    }
}
